using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gua.Core;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public interface IGuardedReceipt<T>
{
    GuaRemoteDispatchState State { get; }
    bool DispatchBegan { get; }
    bool? Succeeded { get; }
    T AwaitConfirmation();
}

/// <summary>One serialized dispatch at a time. The SDK can block after the
/// final authorization, before the owner knows whether it enqueued a request.
/// Publish without taking a trace lock or running caller code in that window.
/// The owner consumes the attempt on first receipt or when freezing its Run.</summary>
public sealed class GuardedDispatchProgress<T> where T : class, IGuardedReceipt<T>
{
    private TaskCompletionSource<T> attempt = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Capture before an attempt. The guard signals after reservation and
    /// publication, before waiting synchronously for the enqueue response.</summary>
    public Task Published => Volatile.Read(ref attempt).Task;
    internal void Publish(T value) => Volatile.Read(ref attempt).TrySetResult(value);
    public T? Take()
    {
        var current = Volatile.Read(ref attempt);
        if (!current.Task.IsCompletedSuccessfully) return null;
        var next = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        return Interlocked.CompareExchange(ref attempt, next, current) == current ? current.Task.Result : null;
    }
}

public sealed record GuardedUiReceipt(GuaRemoteDispatchState State, bool DispatchBegan, ulong? RequestId,
    bool? Succeeded, string Reason, string SourceId, ulong SessionEpoch, string Profile, ulong Revision, string? NodeId = null,
    int? GuaErrorCode = null, string? DispatchError = null) : IGuardedReceipt<GuardedUiReceipt>
{
    public string? RunId { get; init; }
    public string? ActionExecutionId { get; init; }
    public string? ActionId { get; init; }
    public JsonElement? Selector { get; init; }
    // The CLI writes the absolute step with the Replay input hashes in its
    // trace envelope. Do not add Replay metadata to ordinary UI responses.
    [JsonIgnore] public int? ReplayStep { get; internal init; }
    [JsonIgnore] public bool HasTerminalReply => State == GuaRemoteDispatchState.Completed ||
        State == GuaRemoteDispatchState.Rejected && DispatchBegan;
    private ActionAttemptStatus? EndedAs { get; init; }
    public string Status => (EndedAs ?? State switch
    {
        GuaRemoteDispatchState.Completed when Succeeded == true => ActionAttemptStatus.Succeeded,
        GuaRemoteDispatchState.Completed => ActionAttemptStatus.Failed,
        GuaRemoteDispatchState.Rejected => ActionAttemptStatus.Rejected,
        _ => ActionAttemptStatus.Pending
    }).ToString();
    // Keep the original host reply even if the Runner could not adopt it.
    public GuardedUiReceipt AwaitConfirmation() => HasTerminalReply && EndedAs is null
        ? this with { EndedAs = ActionAttemptStatus.Pending } : this;
    public GuardedUiReceipt EndWait(bool cancelled) => Status == nameof(ActionAttemptStatus.Pending)
        ? this with { EndedAs = cancelled ? ActionAttemptStatus.Aborted : ActionAttemptStatus.TimedOut } : this;
    public string Stage => (State == GuaRemoteDispatchState.Completed ? ConfirmedActionStage.HostCompleted :
        RequestId.HasValue ? ConfirmedActionStage.Enqueued :
        DispatchBegan ? ConfirmedActionStage.DispatchAttempted : ConfirmedActionStage.NotSent).ToString();
}

/// <summary>One explicit UI attempt, using the published remote atomic guard.
/// Borrows the observation context and owns a separate guarded connection. Never retries an attempt.</summary>
public sealed class GuardedUiClick : IDisposable
{
    private readonly GuaWebSocketContext observation;
    private readonly GuaRemoteGuardedSession? dispatch;
    private readonly ControlledUiChannel? controlled;
    internal ulong MinimumFrame => controlled?.MinimumFrame ?? 0;
    internal bool CanStep => controlled?.CanStep == true;
    private JsonElement? Completion => controlled?.Completion ?? attempt?.Completion;
    private readonly GuaObservationProfile profile;
    private readonly object gate = new();
    private GuaRemoteDispatchAttempt? attempt;
    private GuaActionType actionType;
    private GuardedUiReceipt? receipt;
    private bool disposed;
    private volatile bool buildMismatch;
    public bool BuildMismatchObserved => buildMismatch;
    private readonly RuntimeNetworkProfile? networkProfile;
    private readonly GuardedDispatchProgress<GuardedUiReceipt>? progress;
    internal GuardedUiClick(GuaWebSocketContext observation, GuaObservationProfile profile, BridgeSessionIdentity identity,
        RuntimeNetworkProfile? networkProfile = null, GuardedDispatchProgress<GuardedUiReceipt>? progress = null,
        ControlledUiChannel? controlled = null)
    {
        this.progress = progress;
        this.networkProfile = networkProfile;
        this.observation = observation; this.profile = profile;
        this.controlled = controlled;
        if (controlled is null) dispatch = observation.CreateGuardedDispatchSession(identity.SourceId);
        SourceId = identity.SourceId;
        SessionEpoch = identity.SessionEpoch;
    }
    public string SourceId { get; }
    public ulong SessionEpoch { get; }
    public GuardedUiReceipt? Receipt { get { lock (gate) return receipt; } }

    /// <summary>Original server-owned definitions on this same guarded source. No projection or synthesis.</summary>
    public string GetGameInputActionsJson()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return controlled?.Actions() ?? dispatch!.GetGameInputActionsJson();
        }
    }

    public GuardedUiReceipt Click(string targetId, Action beforeDispatch, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        if (targetId.Length > 128 || targetId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or ':')))
            throw new ArgumentException("Explicit UI ID required", nameof(targetId));
        return Dispatch(new JsonObject { ["id"] = new JsonObject { ["value"] = targetId } },
            new GuaActionRequest(GuaActionType.Click, NodeId: targetId), beforeDispatch, token);
    }

    // A replay attempt must resolve the same unique selector again, on the
    // revision submitted to the host. Never dispatch to a prior query result.
    internal GuardedUiReceipt Dispatch(JsonObject selector, GuaActionRequest request, Action beforeDispatch,
        CancellationToken token, TaskCompletionSource? published = null, int? replayStep = null, UiReplayWait? replayWait = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (receipt is not null) return receipt;
            receipt = new(GuaRemoteDispatchState.Rejected, false, null, null, "preflight-rejected", SourceId, SessionEpoch, profile.ToString(), 0)
            {
                ReplayStep = replayStep,
                ActionExecutionId = Guid.NewGuid().ToString("N"),
                // Replay permissions and v1 Recording actions share the Gua wire ID.
                ActionId = JsonNamingPolicy.SnakeCaseLower.ConvertName(request.Action.ToString()),
                Selector = JsonSerializer.SerializeToElement(selector)
            };
            token.ThrowIfCancellationRequested();
            var status = observation.GetContextStatus();
            using var snapshot = JsonDocument.Parse(observation.GetObserveSnapshotJson());
            var document = snapshot.RootElement.GetProperty("document");
            if (status.SessionEpoch != SessionEpoch || document.GetProperty("sourceId").GetString() != SourceId ||
                document.GetProperty("sessionEpoch").GetUInt64() != status.SessionEpoch ||
                !string.Equals(document.GetProperty("profile").GetString(), profile.ToString(), StringComparison.OrdinalIgnoreCase))
                return receipt = receipt with { Reason = "identity-mismatch" };
            var matches = observation.Query(BridgeSelectors.Ui(selector));
            replayWait?.CheckQuery(matches);
            if (!matches.Valid || matches.Matches.Count != 1 || matches.Matches[0].Id != request.NodeId)
                return receipt = receipt with { Reason = "target-unavailable" };
            using var tree = JsonDocument.Parse(observation.GetUiTreeJson());
            if (!GuaDistribution.ValidateJson("ui-tree.schema.json", tree.RootElement.GetRawText()) ||
                !BridgeSelectors.UiMatchesTree(selector, tree.RootElement, matches.Matches.Select(x => x.Id)))
                return receipt = receipt with { Reason = "target-unconfirmed" };
            if (networkProfile is not null)
            {
                try { RuntimeNetworkObservation.ConfirmBuild(tree.RootElement, networkProfile, token); }
                catch (InvalidDataException error) when (error.Message == "RuntimeBuildMismatch")
                {
                    buildMismatch = true;
                    throw;
                }
            }
            var after = observation.GetContextStatus();
            var revision = tree.RootElement.GetProperty("revision").GetUInt64();
            if (tree.RootElement.GetProperty("frameSequence").GetUInt64() < MinimumFrame ||
                revision != status.Revision || after.Revision != revision || status.SessionEpoch != after.SessionEpoch ||
                tree.RootElement.TryGetProperty("sessionEpoch", out var epoch) && epoch.GetUInt64() != status.SessionEpoch)
                return receipt = receipt with { Reason = "stale-target" };
            var guard = new GuaDispatchGuard(status.SessionEpoch, profile, revision, SourceId);
            receipt = receipt with { SessionEpoch = guard.SessionEpoch, Revision = revision, NodeId = matches.Matches[0].Id };
            actionType = request.Action;
            void Begin()
            {
                token.ThrowIfCancellationRequested();
                beforeDispatch();
                // Publish the irreversible boundary before the synchronous transport
                // waits for a reply. Neither enqueue nor request ID is known yet.
                receipt = receipt with { DispatchBegan = true, State = GuaRemoteDispatchState.Uncertain, Reason = "unconfirmed" };
                progress?.Publish(receipt);
                published?.TrySetResult();
            }
            if (controlled is not null) return receipt = controlled.Send(receipt, guard, request, Begin, token);
            attempt = dispatch!.SendUi(guard, request with { RequestId = 0 }, Begin);
            return receipt = Snapshot();
        }
    }
    public GuardedUiReceipt Poll()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (controlled is not null && receipt is { State: GuaRemoteDispatchState.Enqueued })
                return receipt = controlled.Poll(receipt, profile, actionType);
            if (attempt is not null && attempt.State == GuaRemoteDispatchState.Enqueued) dispatch!.Poll(attempt);
            return receipt = Snapshot();
        }
    }
    internal T ReadForRecording<T>(Func<IGuaContext, T> read)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return read(observation);
        }
    }
    internal bool TryRecordingEvent(ulong requestId, out GuaActionEvent result)
    {
        result = default;
        // The execution owner may hold this gate across synchronous SDK I/O.
        // An artifact continuation must yield rather than block a pool worker.
        if (!Monitor.TryEnter(gate)) return false;
        try
        {
            // A real correlated completion remains immutable after owned disconnect.
            // Only the execution owner polls the transport. Artifact continuations
            // consume retained evidence without adding I/O or stealing its window.
            if (Completion is null)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
            }
            if (receipt?.State == GuaRemoteDispatchState.Uncertain)
                throw new InvalidOperationException("RecordingCompletionUnconfirmed");
            if (Completion is not { } completion) { result = default; return false; }
            result = JsonSerializer.Deserialize<GuaActionEvent>(completion.GetRawText(), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            var expected = receipt ?? throw new InvalidOperationException("RecordingReceiptMissing");
            if (result.RequestId != requestId || result.SessionEpoch != expected.SessionEpoch || result.NodeId != expected.NodeId ||
                result.Action != actionType || !result.Revision.HasValue)
                throw new InvalidOperationException("RecordingCompletionMismatch");
            return true;
        }
        finally { Monitor.Exit(gate); }
    }
    private GuardedUiReceipt Snapshot()
    {
        if (attempt is null) return receipt ?? throw new InvalidOperationException("NoClickAttempt");
        return receipt! with { State = attempt.State, RequestId = attempt.RequestId,
            Succeeded = attempt.Completion is { } completed ? completed.GetProperty("succeeded").GetBoolean() : null,
            GuaErrorCode = attempt.Completion is { } completion ? completion.GetProperty("error").GetInt32() : null,
            DispatchError = SafeCode(attempt.Error),
            Reason = attempt.State switch { GuaRemoteDispatchState.Enqueued => "enqueued",
                GuaRemoteDispatchState.Completed => "host-completed", GuaRemoteDispatchState.Uncertain => "unconfirmed", _ => "host-rejected" } };
    }
    internal static string? SafeCode(string? value) => value is null ? null : value.Length is > 0 and <= 128 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.') ? value : "invalid-error-code";
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; dispatch?.Dispose(); controlled?.Dispose(); } }
}
