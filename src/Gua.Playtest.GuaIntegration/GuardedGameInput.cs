using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Core;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public enum GameInputVerb { Press, Hold, Release, PhysicalKey }

public sealed record GuardedInputReceipt(string RunId, string ActionExecutionId, string ActionId, string Target,
    [property: JsonConverter(typeof(JsonStringEnumConverter<GameInputVerb>))] GameInputVerb Operation,
    GuaDispatchGuard Guard, GuaRemoteDispatchState State,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ActionAttemptStatus>))] ActionAttemptStatus Status,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ConfirmedActionStage>))] ConfirmedActionStage Stage,
    string Reason, ulong? RequestId = null, bool? Succeeded = null,
    int? GuaErrorCode = null, string? DispatchError = null) : IGuardedReceipt<GuardedInputReceipt>
{
    public bool DispatchBegan => Stage != ConfirmedActionStage.NotSent;
    public JsonElement? Completion { get; init; }
    public GuardedInputReceipt AwaitConfirmation() => Status is ActionAttemptStatus.Succeeded or ActionAttemptStatus.Failed ||
        DispatchBegan && Status == ActionAttemptStatus.Rejected
        ? this with { Status = ActionAttemptStatus.Pending } : this;
    public GuardedInputReceipt EndWait(bool cancelled) => Status == ActionAttemptStatus.Pending
        ? this with { Status = cancelled ? ActionAttemptStatus.Aborted : ActionAttemptStatus.TimedOut,
            Reason = State == GuaRemoteDispatchState.Rejected ? Reason : "completion-unconfirmed" }
        : this;
}

/// <summary>One Run, one dedicated Gua owner, one outstanding operation. The caller owns
/// the deadline and authorization. No general commands, self-confirmation or automatic retries.</summary>
public sealed class GuardedGameInput : IDisposable
{
    public const string PhysicalKeyAction = "press_physical_key";
    private readonly BridgeObservations observations;
    private readonly GuaRemoteGuardedSession? owner;
    private readonly GuaDispatchGuard initial;
    private readonly string runId;
    private readonly int maximumAttempts, maxNodes, maxBytes;
    private readonly HashSet<string> actions, keys;
    private readonly HashSet<string> held = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GuardedInputReceipt> history = new(StringComparer.Ordinal);
    private readonly object gate = new();
    private GuaRemoteDispatchAttempt? pending;
    private readonly GuaGameTime? time;
    private CancellationToken? pendingPress;
    private string? active;
    private bool stopped, disposed;
    private volatile bool buildMismatch;
    public bool BuildMismatchObserved => buildMismatch;

    internal GuardedGameInput(BridgeObservations observations, GuaWebSocketContext context, GuaObservationProfile profile,
        BridgeSessionIdentity identity, string runId, int maximumAttempts, IReadOnlyCollection<string> actions,
        IReadOnlyCollection<string> keys, int maxNodes, int maxBytes, GuaGameTime? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        if (maximumAttempts <= 0) throw new ArgumentOutOfRangeException(nameof(maximumAttempts));
        this.time = time is { Controlled: true } ? time : null;
        this.runId = runId;
        this.maximumAttempts = maximumAttempts;
        this.actions = new(actions, StringComparer.Ordinal);
        this.keys = new(keys, StringComparer.Ordinal);
        this.maxNodes = maxNodes;
        this.maxBytes = maxBytes;
        this.observations = observations;
        initial = new(identity.SessionEpoch, profile, 0, identity.SourceId);
        if (observations.PairedNetwork)
        {
            if (this.time is null) throw new InvalidOperationException("NetworkControlRequired");
        }
        else owner = context.CreateGuardedDispatchSession(identity.SourceId);
    }

    public string SourceId => initial.SourceId;
    public ulong SessionEpoch => initial.SessionEpoch;
    public IReadOnlyList<GuardedInputReceipt> Attempts { get { lock (gate) return history.Values.ToArray(); } }
    /// <summary>Includes uncertain holds. Neither lease expiry nor disconnect certifies a release.</summary>
    public IReadOnlyList<string> UnconfirmedReleases { get { lock (gate) return held.ToArray(); } }

    public GuardedInputReceipt Send(string executionId, GameInputVerb verb, string target,
        Action beforeDispatch, CancellationToken token = default, GuardedDispatchProgress<GuardedInputReceipt>? progress = null)
        => SendCore(executionId, verb, target, beforeDispatch, token, progress, null);

    /// <summary>Planner presses additionally require the same context and relevant original
    /// definition on this dedicated owner. Unrelated catalog revision changes are allowed.</summary>
    public GuardedInputReceipt SendProjected(string executionId, GameInputVerb verb, string target,
        JsonElement projectedMap, Action beforeDispatch, CancellationToken token, GuardedDispatchProgress<GuardedInputReceipt> progress)
    {
        if (verb is not (GameInputVerb.Press or GameInputVerb.PhysicalKey) || initial.Profile != GuaObservationProfile.Player)
            throw new ArgumentException("PlayerPressRequired");
        return SendCore(executionId, verb, target, beforeDispatch, token, progress, projectedMap);
    }

    private GuardedInputReceipt SendCore(string executionId, GameInputVerb verb, string target, Action beforeDispatch,
        CancellationToken token, GuardedDispatchProgress<GuardedInputReceipt>? progress, JsonElement? projectedMap)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(beforeDispatch);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (history.TryGetValue(executionId, out var existing)) return existing;
            if (history.Count >= maximumAttempts) throw new InvalidOperationException("InputAttemptLimit");
            var raw = verb == GameInputVerb.PhysicalKey;
            var receipt = new GuardedInputReceipt(runId, executionId, raw ? PhysicalKeyAction : target, target, verb,
                initial, GuaRemoteDispatchState.Rejected, ActionAttemptStatus.Rejected, ConfirmedActionStage.NotSent, "input-unavailable");
            history.Add(executionId, receipt);
            if (stopped || active is not null || !Enum.IsDefined(verb) || target.Length is < 1 or > 127 ||
                !(raw ? keys : actions).Contains(target) || !raw && (verb == GameInputVerb.Release) != held.Contains(target))
                return receipt;

            active = executionId;
            try
            {
                token.ThrowIfCancellationRequested();
                var identity = observations.Identify();
                if (identity.SourceId != SourceId || identity.SessionEpoch != SessionEpoch)
                {
                    stopped = true;
                    return history[executionId] = receipt with { Reason = "identity-mismatch" };
                }
                JsonElement? verifiedMap = null;
                if (!raw || projectedMap.HasValue)
                {
                    if (Resolve(verb, target, projectedMap, token, out verifiedMap) is not { } guard) return receipt;
                    history[executionId] = receipt = receipt with { Guard = guard };
                }
                var request = verb switch
                {
                    GameInputVerb.Press => new GuaRemoteGameInputRequest("press_game_input_action", target),
                    GameInputVerb.Hold => new GuaRemoteGameInputRequest("set_game_input_action", target, Value: true, LeaseMs: 5000),
                    GameInputVerb.Release => new GuaRemoteGameInputRequest("release_game_input_action", target),
                    GameInputVerb.PhysicalKey => new GuaRemoteGameInputRequest(PhysicalKeyAction, target),
                    _ => throw new ArgumentOutOfRangeException(nameof(verb))
                };
                void Begin(GuardedInputReceipt guarded)
                {
                    token.ThrowIfCancellationRequested();
                    ObjectDisposedException.ThrowIf(disposed, this);
                    // The Runner's reservation is the final authorization. A
                    // cancellation after it cannot turn the attempt back into NotSent.
                    beforeDispatch();
                    history[executionId] = receipt = guarded with
                    {
                        State = GuaRemoteDispatchState.Uncertain, Status = ActionAttemptStatus.Pending,
                        Stage = ConfirmedActionStage.DispatchAttempted, Reason = "unconfirmed"
                    };
                    progress?.Publish(receipt);
                }
                if (time is not null)
                {
                    var reply = time.Press(receipt, verifiedMap, maxNodes, Begin, token);
                    if (reply.State == GuaRemoteDispatchState.Enqueued) pendingPress = token;
                    return history[executionId] = reply;
                }
                var attempt = owner!.SendGameInput(receipt.Guard, request, () => Begin(receipt));
                if (attempt.State == GuaRemoteDispatchState.Enqueued) pending = attempt;
                return Retain(receipt, attempt);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return history[executionId] = receipt with { Status = ActionAttemptStatus.Aborted, Reason = "cancelled" };
            }
            catch (InvalidDataException error) when (error.Message == "RuntimeBuildMismatch")
            {
                stopped = buildMismatch = true;
                history[executionId] = receipt with { Reason = "build-mismatch" };
                throw;
            }
            finally { if (pending is null && pendingPress is null) active = null; }
        }
    }

    // Resolve on this owner's current profile-projected Action Map. The host checks
    // the same epoch/profile/revision atomically. A missing future action is legal at startup.
    private GuaDispatchGuard? Resolve(GameInputVerb verb, string target, JsonElement? projectedMap, CancellationToken token, out JsonElement? verifiedMap)
    {
        verifiedMap = null;
        var json = owner?.GetGameInputActionsJson() ?? observations.NetworkActions(token);
        if (Encoding.UTF8.GetByteCount(json) > maxBytes ||
            !(GuaDistribution.ValidateJson("game-input-actions-v2.schema.json", json) ||
              GuaDistribution.ValidateJson("game-input-actions.schema.json", json))) return null;
        using var map = JsonDocument.Parse(json);
        if (time is not null) verifiedMap = map.RootElement.Clone();
        return ResolveRevision(map.RootElement, verb, target, projectedMap, SessionEpoch, maxNodes) is { } revision
            ? initial with { Revision = verb == GameInputVerb.PhysicalKey ? initial.Revision : revision } : null;
    }

    internal static ulong? ResolveRevision(JsonElement root, GameInputVerb verb, string target,
        JsonElement? projectedMap, ulong epoch, int maxNodes)
    {
        var definitions = root.GetProperty("actions");
        if (root.GetProperty("sessionEpoch").GetUInt64() != epoch || epoch is 0 or > 9007199254740991UL ||
            root.GetProperty("revision").GetUInt64() > 9007199254740991UL || definitions.GetArrayLength() > maxNodes) return null;
        if (projectedMap is { } projection &&
            (projection.GetProperty("sessionEpoch").GetUInt64() != epoch ||
             projection.GetProperty("context").GetString() != root.GetProperty("context").GetString() ||
             projection.GetProperty("revision").GetUInt64() > root.GetProperty("revision").GetUInt64())) return null;
        if (verb == GameInputVerb.PhysicalKey) return root.GetProperty("revision").GetUInt64();
        var matches = definitions.EnumerateArray().Where(a => a.GetProperty("id").GetString() == target).Take(2).ToArray();
        if (matches is not [var action] || !action.GetProperty("active").GetBoolean() ||
            action.GetProperty("valueType").GetString() != "button" || action.GetProperty("requiresConfirmation").GetBoolean() ||
            action.TryGetProperty("agentExposure", out var exposure) && exposure.GetString() == "private" ||
            verb != GameInputVerb.Press && !action.GetProperty("holdable").GetBoolean()) return null;
        if (projectedMap is { } basis)
        {
            var approved = basis.GetProperty("actions").EnumerateArray().Where(a => a.GetProperty("id").GetString() == target).Take(2).ToArray();
            if (approved is not [var original] || !JsonElement.DeepEquals(action, original)) return null;
        }
        return root.GetProperty("revision").GetUInt64();
    }

    public GuardedInputReceipt Poll(string executionId) => Poll(executionId, null);

    public GuardedInputReceipt Poll(string executionId, Action<GuardedInputReceipt>? observed)
    {
        lock (gate)
        {
            var receipt = history[executionId];
            if (active != executionId) return receipt;
            if (pendingPress is { } token)
            {
                // A failed or malformed poll is terminal, including during cleanup.
                pendingPress = null;
                active = null;
                try
                {
                    var reply = time!.PollPress(receipt, token, provisional =>
                    {
                        history[executionId] = provisional;
                        observed?.Invoke(provisional);
                    });
                    if (reply.State == GuaRemoteDispatchState.Enqueued) { pendingPress = token; active = executionId; }
                    return history[executionId] = reply;
                }
                catch { stopped = true; throw; }
            }
            if (pending is null) return receipt;
            var attempt = owner!.Poll(pending);
            if (attempt.State == GuaRemoteDispatchState.Enqueued) return receipt;
            pending = null;
            active = null;
            return Retain(receipt, attempt);
        }
    }

    private GuardedInputReceipt Retain(GuardedInputReceipt receipt, GuaRemoteDispatchAttempt attempt)
    {
        var succeeded = attempt.Completion?.GetProperty("succeeded").GetBoolean();
        if (attempt.State == GuaRemoteDispatchState.Uncertain) stopped = true;
        if (receipt.Operation == GameInputVerb.Hold && attempt.State != GuaRemoteDispatchState.Rejected && succeeded != false)
            held.Add(receipt.Target);
        if (receipt.Operation == GameInputVerb.Release && succeeded == true || receipt.Operation == GameInputVerb.Hold && succeeded == false)
            held.Remove(receipt.Target);
        var (status, reason) = attempt.State switch
        {
            GuaRemoteDispatchState.Completed => (succeeded == true ? ActionAttemptStatus.Succeeded : ActionAttemptStatus.Failed, "host-completed"),
            GuaRemoteDispatchState.Rejected => (ActionAttemptStatus.Rejected, "host-rejected"),
            GuaRemoteDispatchState.Enqueued => (ActionAttemptStatus.Pending, "enqueued"),
            _ => (ActionAttemptStatus.Pending, "unconfirmed")
        };
        return history[receipt.ActionExecutionId] = receipt with
        {
            State = attempt.State, RequestId = attempt.RequestId, Status = status, Reason = reason, Succeeded = succeeded,
            Stage = succeeded.HasValue ? ConfirmedActionStage.HostCompleted :
                attempt.RequestId.HasValue ? ConfirmedActionStage.Enqueued : receipt.Stage,
            GuaErrorCode = attempt.Completion?.GetProperty("errorCode").GetInt32(),
            Completion = attempt.Completion is { } reply ? JsonSerializer.SerializeToElement(new
            {
                completed = reply.GetProperty("completed"), succeeded = reply.GetProperty("succeeded"),
                requestId = reply.GetProperty("requestId"), sessionEpoch = reply.GetProperty("sessionEpoch"),
                errorCode = reply.GetProperty("errorCode")
            }) : null,
            DispatchError = GuardedUiClick.SafeCode(attempt.Error)
        };
    }

    public GuardedInputReceipt EndWait(string executionId, bool cancelled)
    {
        lock (gate)
        {
            var receipt = history[executionId];
            if (receipt.Status != ActionAttemptStatus.Pending) return receipt;
            pending = null;
            pendingPress = null;
            active = null;
            stopped = true;
            return history[executionId] = receipt.EndWait(cancelled);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var id in history.Keys.ToArray()) EndWait(id, true);
            owner?.Dispose();
        }
    }
}
