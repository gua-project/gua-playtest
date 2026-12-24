using System.Text;
using System.Text.Json;
using Gua.Core;
using Gua.Playtest.Core;
using Gua.Testing;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Gua's published UI scheduler and correlated completion reader. The supplied lifecycle
/// lease MUST serialize every host reset/replacement/frame writer, not only this connection.
/// Admission checks current definitions/profile/permission/secrets/context for the whole batch.
/// A host without that trusted lease cannot safely use public UI wire v1 to dispatch.
/// Use one instance per Run. Previously supplied values remain protected across checkpoints.</summary>
public sealed class GuaUiReplay : IReplayPlayback
{
    private readonly IGuaContext context;
    private readonly Func<IDisposable> lifecycleLease;
    private readonly Func<ReplayBatch, bool, ReplayCheck> admit;
    private readonly Func<string, string?>? secretResolver;
    private readonly HashSet<string> diagnosticSupplies = new(StringComparer.Ordinal);
    private readonly TimeSpan pollInterval;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    // Gua's native ActionRequest.value has 256 bytes including the NUL terminator.
    internal static bool ValidSupply(string? value) => !string.IsNullOrEmpty(value) &&
        value.Length < 256 && !value.Contains('\0') && StrictUtf8.GetByteCount(value) < 256;
    public GuaUiReplay(IGuaContext context, Func<IDisposable> lifecycleLease,
        Func<ReplayBatch, bool, ReplayCheck> admit, TimeSpan pollInterval, Func<string, string?>? secretResolver = null)
    {
        ArgumentNullException.ThrowIfNull(context); ArgumentNullException.ThrowIfNull(lifecycleLease); ArgumentNullException.ThrowIfNull(admit);
        if (pollInterval <= TimeSpan.Zero || pollInterval > TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(pollInterval));
        this.context = context; this.lifecycleLease = lifecycleLease; this.admit = admit;
        this.pollInterval = pollInterval; this.secretResolver = secretResolver;
    }
    public ReplayCheck Check(ReplayBatch batch, bool starting = true)
    {
        GuaRecording recording;
        try
        {
            recording = Parse(batch);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or ArgumentException or OverflowException)
        { return ReplayCheck.Unsupported; }
        if (batch.Timing != "conditionSynchronized" ||
            recording.Steps.Any(s => s.Action is not (GuaRecordedAction.click or GuaRecordedAction.focus or
                GuaRecordedAction.set_value or GuaRecordedAction.set_checked or GuaRecordedAction.select or
                GuaRecordedAction.scroll or GuaRecordedAction.press_key) || s.CoordinateFallback is not null))
            return ReplayCheck.Unsupported;
        if (secretResolver is null && recording.Steps.Any(s => s.Sensitive)) return ReplayCheck.SecretUnavailable;
        return admit(batch, starting);
    }
    public ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token)
        => new(Task.Run(async () =>
        {
            if (batch.Timing != "conditionSynchronized")
                return new ReplayReceipt(ReplayReceiptStatus.Failed, 0, true, new NotSupportedException("UiRecordedTimingUnsupported"));
            var recording = Parse(batch);
            // Gua normally resolves lazily. Refuse an unavailable suffix before
            // the first send, and use the same supply for every occurrence.
            var supplies = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var step in recording.Steps)
            {
                if (!step.Sensitive || supplies.ContainsKey(step.SecretKey!)) continue;
                var value = secretResolver?.Invoke(step.SecretKey!);
                if (!ValidSupply(value)) return new ReplayReceipt(ReplayReceiptStatus.Failed, 0, true);
                supplies.Add(step.SecretKey!, value!);
            }
            // Only the current batch can resolve inputs. A later wait can
            // still observe a prior value, even after the binding rotated.
            string[] protectedValues;
            lock (diagnosticSupplies)
            {
                diagnosticSupplies.UnionWith(supplies.Values);
                protectedValues = [.. diagnosticSupplies];
            }
            if (UiReplayWait.HasPrivateArguments(recording, protectedValues))
                return new ReplayReceipt(ReplayReceiptStatus.Failed, 0, true, new InvalidDataException("ReplayPrivateArguments"));
            using var gate = new UiReplayGate(calls, token);
            var queued = new QueuedContext(context, lifecycleLease, calls, recording, protectedValues, () => admit(batch, false), gate, token);
            try
            {
                await GuaReplayer.ReplayAsync(queued, recording, new GuaReplayOptions
                {
                    TimingMode = GuaReplayTimingMode.PreferConditions,
                    ActionTimeout = batch.Timeout, PollInterval = pollInterval,
                    SecretResolver = key => supplies.GetValueOrDefault(key), FailOnCoordinateFallback = true
                }, gate.Token).ConfigureAwait(false);
                return new ReplayReceipt(ReplayReceiptStatus.Succeeded, queued.CompletedSteps, true);
            }
            catch (ReplayDispatchClosedException)
            {
                // UI playback awaits each correlated result before requesting the next action.
                return new ReplayReceipt(ReplayReceiptStatus.Succeeded, queued.CompletedSteps, true);
            }
            catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == gate.Token)
            { throw new OperationCanceledException(token); }
            catch (Exception error) when (gate.Omitted(error))
            { return new ReplayReceipt(ReplayReceiptStatus.Succeeded, queued.CompletedSteps, true); }
            catch (GuaActionException exception)
            {
                return new ReplayReceipt(exception.Kind is GuaActionFailureKind.Failed or GuaActionFailureKind.Rejected
                    ? ReplayReceiptStatus.Failed : ReplayReceiptStatus.Unconfirmed, queued.CompletedSteps, true, exception);
            }
        }, token));
    // The shared Recording schema also describes game-input operations. A v1
    // UI reader must reject fields it would otherwise silently discard.
    private static readonly JsonSerializerOptions UiRecordingOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };
    internal static GuaRecording Parse(ReplayBatch batch)
    {
        var recording = JsonSerializer.Deserialize<GuaRecording>(batch.RecordingJson, UiRecordingOptions)
            ?? throw new InvalidDataException("ReplayRecordingInvalid");
        if (recording.Steps is null || recording.Steps.Any(step => step is null))
            throw new InvalidDataException("ReplayRecordingInvalid");
        GuaRecordingFile.Validate(recording);
        // A valid Recording can still produce an invalid selector (e.g. an
        // empty role name). Check the exact derived selector before any send.
        foreach (var step in recording.Steps)
        {
            if (step.WaitCondition is { } wait && UiReplayWait.Read(wait) is null)
                throw new InvalidDataException("ReplayWaitInvalid");
            if (step.Target is { CurrentFocus: false } target &&
                !GuaDistribution.ValidateJson("selector.schema.json", GuardedUiReplayPolicy.Selector(target).ToJsonString()))
                throw new InvalidDataException("ReplaySelectorInvalid");
        }
        if (recording.Steps.Count != batch.Count || batch.OffsetBaseMilliseconds < 0 || batch.Timeout <= TimeSpan.Zero)
            throw new InvalidDataException("ReplayRecordingInvalid");
        recording = recording with { Steps = recording.Steps.Select(s => s with
        { RelativeMilliseconds = checked(s.RelativeMilliseconds - batch.OffsetBaseMilliseconds) }).ToArray() };
        GuaRecordingFile.Validate(recording); return recording;
    }
    private sealed class QueuedContext(IGuaContext context, Func<IDisposable> lease, IReplayCalls calls,
        GuaRecording recording, IReadOnlyCollection<string> supplies, Func<ReplayCheck> admit, UiReplayGate gate, CancellationToken token) : IGuaContext
    {
        private int next;
        private readonly UiReplayWait wait = new(recording, supplies);
        private readonly HashSet<ulong> completed = [];
        private readonly Dictionary<ulong, (ulong Epoch, string? Node)> pending = [];
        public int CompletedSteps => completed.Count;
        private T Read<T>(Func<T> callback) => calls.ReadAsync(() =>
        {
            gate.CheckRead();
            using var held = lease() ?? throw new InvalidOperationException("ReplayLifecycleLeaseRequired");
            return callback();
        }, token).AsTask().GetAwaiter().GetResult();
        public string GetUiTreeJson()
        {
            wait.BeforeTreeRead();
            return Read(() => wait.ReadTree(context));
        }
        public GuaVersion GetVersion() => Read(context.GetVersion);
        public GuaContextStatus GetContextStatus() => Read(context.GetContextStatus);
        public GuaNodeState GetNodeState(string id) => Read(() => context.GetNodeState(id));
        public string FindNodeById(string id) => Read(() => context.FindNodeById(id));
        public string FindNodeByRole(string role, string? name = null) => Read(() => context.FindNodeByRole(role, name));
        public string FindNodeByText(string text) => Read(() => context.FindNodeByText(text));
        public GuaQueryResult Query(GuaSelector selector)
        {
            wait.Resolved();
            return Read(() => wait.CheckQuery(context.Query(selector)));
        }
        public bool EnqueueClick(string id) => throw new NotSupportedException("ReplayUsesCorrelatedActions");
        public GuaActionError EnqueueAction(GuaActionRequest request, out ulong requestId)
        {
            wait.Resolved();
            var index = next;
            var result = calls.SendAsync(index, beforeSend =>
            {
                using var held = lease() ?? throw new InvalidOperationException("ReplayLifecycleLeaseRequired");
                context.GetVersion().EnsureCompatible("2", 1);
                var before = context.GetContextStatus();
                if (!wait.MatchesEpoch(before.SessionEpoch)) throw new InvalidOperationException("ReplayQueryChanged");
                var target = recording.Steps[index].Target!;
                // Re-resolve the SAME recorded selector under the shared lifecycle lease.
                // Require one Gua match without formatting candidates into a failure.
                string? id = null;
                if (!target.CurrentFocus)
                {
                    var selector = GuardedUiReplayPolicy.Selector(target);
                    var query = wait.CheckQuery(context.Query(BridgeSelectors.Ui(selector)));
                    if (!query.Valid || query.Matches.Count != 1) throw new InvalidOperationException("ReplayQueryChanged");
                    id = query.Matches[0].Id;
                    var treeJson = context.GetUiTreeJson();
                    if (!GuaDistribution.ValidateJson("ui-tree.schema.json", treeJson)) throw new InvalidOperationException("ReplayTreeInvalid");
                    using var document = JsonDocument.Parse(treeJson);
                    var tree = document.RootElement;
                    if (tree.GetProperty("revision").GetUInt64() != before.Revision ||
                        tree.TryGetProperty("sessionEpoch", out var epoch) && epoch.GetUInt64() != before.SessionEpoch ||
                        !BridgeSelectors.UiMatchesTree(selector, tree, [id])) throw new InvalidOperationException("ReplayQueryChanged");
                }
                var after = context.GetContextStatus();
                if (before.SessionEpoch != after.SessionEpoch || before.Revision != after.Revision)
                    throw new InvalidOperationException("ReplayContextChanged");
                var approval = admit();
                if (approval != ReplayCheck.Approved) throw new ReplayAdmissionException(approval);
                beforeSend();
                gate.BeginSend();
                var error = context.EnqueueAction(request with { NodeId = id, RequestId = 0 }, out var actualId);
                if (error == GuaActionError.None && actualId != 0) pending.Add(actualId, (after.SessionEpoch, id));
                return new ReplaySend<(GuaActionError, ulong)>((error, actualId), error == GuaActionError.None && actualId != 0);
            }, token).AsTask().GetAwaiter().GetResult();
            next++; requestId = result.Item2; return result.Item1;
        }
        public bool TryPollActionEvent(ulong requestId, out GuaActionEvent e)
        {
            var result = calls.PollAsync(CompletedSteps, () =>
            {
                using var held = lease() ?? throw new InvalidOperationException("ReplayLifecycleLeaseRequired");
                if (!pending.TryGetValue(requestId, out var expected) || context.GetContextStatus().SessionEpoch != expected.Epoch)
                    throw new InvalidOperationException("ReplaySessionChanged");
                var found = context.TryPollActionEvent(requestId, out var action);
                if (found && (action.RequestId != requestId || action.SessionEpoch != expected.Epoch || action.NodeId != expected.Node))
                    throw new InvalidOperationException("ReplayCorrelationInvalid");
                return (found, action, found && action.Succeeded);
            }, token).AsTask().GetAwaiter().GetResult();
            e = result.Result;
            if (result.Found)
            {
                if (e.RequestId != requestId) throw new InvalidOperationException("ReplayCorrelationInvalid");
                completed.Add(requestId);
                if (e.Succeeded)
                {
                    wait.Succeeded(CompletedSteps);
                    gate.Succeeded();
                }
            }
            return result.Found;
        }
        public bool TryPollActionEvent(out GuaActionEvent e) => throw new NotSupportedException("ReplayRequiresRequestId");
        public bool TryPollEvent(out GuaEvent e) => throw new NotSupportedException("ReplayCannotConsumeOtherEvents");
    }
}
