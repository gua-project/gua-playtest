using System.Text.Json;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Runner.Replay;
using Gua.Testing;
using Gua.Testing.Recording;

namespace Gua.Playtest.Cli;

public sealed record GuaArtifactCompletion(PersistenceResult Persistence, IReadOnlyList<ArtifactReceipt> Receipts)
{
    public int ExitCode(RunOutcome original) => Persistence.ExitCode(original);
}

internal sealed class RunDispatchProgress
{
    internal GuardedDispatchProgress<GuardedUiReceipt> Setup { get; } = new();
    internal GuardedDispatchProgress<GuardedUiReceipt> Click { get; } = new();
    internal PlayerUiExplore.ProposalReference? ClickProposal { get; set; }
    internal GuardedDispatchProgress<GuardedInputReceipt> Input { get; } = new();
    internal string? InputDecisionId { get; set; }
}

internal sealed record ReplayTraceSource(string PlanSha256, string RecordingSha256)
{
    internal bool Record(GuaRunArtifacts artifacts, int beforeStep, GuardedUiReceipt receipt)
        => ObservationRunCommand.CaptureWithoutPrimaryAuthority(() =>
        {
            var enqueued = receipt.State == GuaRemoteDispatchState.Enqueued;
            var step = artifacts.Trace.BeginStep(GuaTraceStepKind.Mark,
                enqueued ? "Guarded UI submission" : receipt.State == GuaRemoteDispatchState.Completed
                    ? "Guarded UI completion" : "Guarded UI attempt");
            if (string.IsNullOrEmpty(step) || !artifacts.Trace.Record(step, "runner.ui-replay", JsonSerializer.SerializeToElement(new
                { beforeStep, planSha256 = PlanSha256, recordingSha256 = RecordingSha256, receipt })))
                throw new InvalidOperationException("TraceCapacityReached");
            artifacts.Trace.EndStep(step, enqueued || receipt.State == GuaRemoteDispatchState.Completed && receipt.Succeeded == true
                ? GuaTraceOutcome.Passed : GuaTraceOutcome.Failed);
        }, artifacts.MarkCaptureFailure);
}

/// <summary>Trusted composition across Runner and GuaIntegration, serialized by the execution
/// owner except the worker-safe Preparation trace port. No production host capability is granted.</summary>
public sealed class GuaRunArtifacts : IPreparationTrace, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly RunArtifactStore store;
    private readonly int maxReferences;
    private readonly List<ObservationReference> observations = [];
    private readonly List<DecisionReference> decisions = [];
    private readonly List<DispatchReference> dispatches = [];
    private readonly List<GuaTimedSegmentResult> timedResults = [];
    private readonly PersistenceRedactor redactor;
    internal DispatchReference[] Dispatches { get { lock (gate) return dispatches.ToArray(); } }
    private readonly Dictionary<string, string> observationIds = new(StringComparer.Ordinal);
    private readonly GuaRunArtifactWriter writer;
    private PrimaryResult? primary;
    private bool completionAttempted, captureFailed;
    public PersistenceResult PreparationPersistence { get; }
    public string RunId => store.RunId;
    public GuaRunTrace Trace => writer.Trace;
    internal static Dictionary<string, string> UsedVersions() => new()
    {
        ["Gua.Playtest.Cli"] = CliApplication.Version,
        ["Gua.Testing"] = PackageCompatibility.PackageVersion,
        ["Gua.Testing.Recording"] = PackageCompatibility.PackageVersion,
        ["dotnet"] = Environment.Version.ToString()
    };

    internal static EffectiveSetting[] Settings(string driver, EffectiveSetting build, string runtimeHash,
        ResourceLimits limits, EnvironmentDocument environment, bool live = false, bool recordVideo = false,
        EffectiveExecution.Policy? policy = null)
    {
        static string Source(long? cli) => cli is null ? "scenario-environment-minimum" : "scenario-environment-cli-minimum";
        // effective-runtime already carries every effective limit, including
        // those taken verbatim from Environment. Record the exceptions to that
        // provenance here without charging every duplicate against MaxItems.
        return [
            new("driver", driver, "explicit-command"), new("clock", "real", "explicit-command"), build,
            new("effectiveEnvironmentSha256", runtimeHash, "explicit-runtime-configuration"),
            new("profile", environment.Profile, "environment"),
            new("traceCaptureMode", environment.Trace.CaptureMode, "environment"),
            new("traceSavePolicy", environment.Trace.SavePolicy, "environment"),
            new("limits", "effective-runtime.limits", "environment"),
            new("maxDurationMilliseconds", FormattableString.Invariant($"{limits.MaxDurationMilliseconds}"), Source(policy?.MaxDurationMilliseconds.Cli)),
            new("maxActions", FormattableString.Invariant($"{limits.MaxActions}"), Source(policy?.MaxActions.Cli)),
            new("maxDecisions", FormattableString.Invariant($"{limits.MaxDecisions}"),
                live ? "environment-live-provider-minimum" : "environment"),
            new("recordVideo", recordVideo ? "true" : "false", recordVideo ? "explicit-command" : "default-off")
        ];
    }
    // The SDK has frozen its inputs. Retain each returned two-edge result,
    // including a truncated prefix. Defer schema validation and Trace I/O until
    // postprocessing so capture cannot spend the remaining execution window.
    internal void RecordTimedResult(GuaTimedSegmentResult result)
    {
        lock (gate)
        {
            if (completionAttempted || captureFailed) return;
            if (timedResults.Count >= maxReferences || result.Inputs.Count > 2) { captureFailed = true; return; }
            timedResults.Add(result);
        }
    }

    /// <summary>Storage failure evidence only; never changes the Run's primary outcome.</summary>
    public void MarkCaptureFailure() { lock (gate) captureFailed = true; }

    /// <summary>Construct at Preparing entry before launch/connect. The existing store owns
    /// metadata sanitization and immutable summaries; Gua owns its Trace/Recording bytes.</summary>
    public GuaRunArtifacts(RunArtifactStore store, RunArtifactMetadata metadata, ArtifactLimits limits,
        GuaTraceOptions options, PersistenceRedactor recordingRedactor, CancellationToken token = default)
        : this(store, metadata, limits, options, recordingRedactor, token, null) { }

    public static GuaRunArtifacts CreateReplay(RunArtifactStore store, RunArtifactMetadata metadata, ArtifactLimits limits,
        GuaTraceOptions options, PersistenceRedactor redactor, RunIdentity identity, CancellationToken token = default)
        => new(store, metadata, limits, options, redactor, token, identity);

    private GuaRunArtifacts(RunArtifactStore store, RunArtifactMetadata metadata, ArtifactLimits limits,
        GuaTraceOptions options, PersistenceRedactor recordingRedactor, CancellationToken token, RunIdentity? replayIdentity)
    {
        ArgumentNullException.ThrowIfNull(store); ArgumentNullException.ThrowIfNull(recordingRedactor);
        if (metadata.Profile != options.Profile) throw new ArgumentException("ArtifactProfileMismatch");
        this.store = store; maxReferences = limits.MaxItems; redactor = recordingRedactor;
        writer = new(store.DirectoryPath, options, limits.MaxFileBytes, limits.MaxRunBytes,
            limits.MaxItems, text => recordingRedactor.Redact(text) == text,
            bytes => SafeRecordingEncoding(recordingRedactor, bytes),
            document => recordingRedactor.RedactDocument(document, limits),
            recordingRedactor.IsSensitiveField, recordingRedactor.Redact, limits.MaxStringChars, limits.MaxItems);
        PreparationPersistence = replayIdentity is null ? store.BeginPreparation(metadata, token) : store.BeginReplayPreparation(metadata, replayIdentity, token);
    }
    private static bool SafeRecordingEncoding(PersistenceRedactor redactor, ReadOnlyMemory<byte> bytes)
    {
        using var document = JsonDocument.Parse(bytes);
        // The public Recording schema and enum/scalar identities are trusted format.
        // Only populated input/target values are checked by the writer and here.
        foreach (var step in document.RootElement.GetProperty("steps").EnumerateArray())
            foreach (var property in step.EnumerateObject())
            {
                if (property.Name is "value" or "waitCondition" or "secretKey" &&
                    property.Value.ValueKind != JsonValueKind.Null && redactor.IsSensitiveField(property.Name)) return false;
                if (property.Name == "target" && property.Value.ValueKind == JsonValueKind.Object)
                {
                    if (redactor.IsSensitiveField("target")) return false;
                    if (property.Value.EnumerateObject().Any(x => redactor.IsSensitiveField(x.Name) && x.Value.ValueKind != JsonValueKind.Null)) return false;
                }
            }
        return true;
    }

    private PreparationEvent? preparation;
    private bool actionWaitsClosed;
    private GuardedUiReceipt? completedLoad;
    internal RunDispatchProgress Dispatch { get; } = new();
    internal GuardedUiReceipt? SetupResult { get; private set; }

    // Retain a provisional terminal reply for EndWait, but do not consume
    // the only link to the proposal or Replay step until it is accepted.
    internal GuardedUiReceipt? RetainClick(GuardedUiReceipt receipt, ref GuardedUiReceipt? latest)
    {
        lock (gate)
        {
            if (actionWaitsClosed || primary is not null || completionAttempted) return null;
            latest = receipt with { RunId = RunId };
            if (receipt.HasTerminalReply && receipt.Status == nameof(ActionAttemptStatus.Pending)) return null;
            TakeClickAttempt();
            return latest;
        }
    }

    // Under gate, a single consumer wins, either the first accepted receipt
    // or primary confirmation. A staged proposal alone never grants approval.
    private GuardedUiReceipt? TakeClickAttempt()
    {
        if (Dispatch.Click.Take() is not { } click) return null;
        var attempt = click with { RunId = RunId };
        RememberDispatch(click.ActionExecutionId, click.ActionId, Dispatch.ClickProposal?.DecisionRequestId, click.NodeId);
        if (Dispatch.ClickProposal is not { } proposal) return attempt;
        try
        {
            var step = Trace.BeginStep(GuaTraceStepKind.Mark, "Planner dispatch approval");
            if (string.IsNullOrEmpty(step) || !RecordPlannerDecision(step,
                new(proposal.RunId, proposal.DecisionRequestId, proposal.BasedOnObservationId,
                    PlannerFeedbackCode.Approved), "click")) captureFailed = true;
            if (actionWaitsClosed && !Trace.Record(step, "runner.explore-ui-click",
                JsonSerializer.SerializeToElement(new { receipt = attempt, decisionReference = proposal }))) captureFailed = true;
            Trace.EndStep(step, GuaTraceOutcome.Passed);
        }
        catch (Exception) { captureFailed = true; }
        return attempt;
    }

    internal GuardedInputReceipt? TakeInputAttempt()
    {
        lock (gate)
        {
            if (primary is not null || completionAttempted || Dispatch.Input.Take() is not { } input) return null;
            RememberDispatch(input.ActionExecutionId, input.ActionId, Dispatch.InputDecisionId);
            return input;
        }
    }

    private long dispatchNumber;
    private void RememberDispatch(string? executionId, string? actionId, string? decisionId, string? targetId = null)
    {
        var number = ++dispatchNumber;
        if (dispatches.Count >= maxReferences || executionId is not { Length: > 0 and <= 128 } ||
            actionId is not { Length: > 0 and <= 128 } || redactor.Redact(executionId) != executionId ||
            redactor.Redact(actionId) != actionId || redactor.Redact(decisionId ?? "") != (decisionId ?? "") ||
            redactor.IsSensitiveField("actionExecutionId") || redactor.IsSensitiveField("actionId") ||
            decisionId is not null && redactor.IsSensitiveField("decisionId"))
        {
            captureFailed = true;
            return;
        }
        var target = targetId is { Length: > 0 and <= 128 } && !redactor.IsSensitiveField("targetId") &&
            !redactor.IsSensitiveField("nodeId") && redactor.Redact(targetId) == targetId ? targetId : null;
        dispatches.Add(new(number, executionId, actionId, decisionId, target));
    }

    // The transport receipt is immutable. Close the wait in a different event,
    // preserving both the original response and the latest confirmed stage.
    internal void CloseActionWaits(RunSnapshot snapshot, ref GuardedUiReceipt? lastClick,
        Dictionary<string, GuardedInputReceipt>? inputs = null, HostPreparation.SetupResult? acceptedSetup = null,
        ReplayTraceSource? replay = null)
    {
        lock (gate)
        {
            actionWaitsClosed = true;
            if (completedLoad is { } reply && acceptedSetup is { Index: 0 } &&
                (reply.Succeeded == true, acceptedSetup.Receipt) is (true, SetupReceipt.Confirmed) or (false, SetupReceipt.Failed))
                TraceSetup(SetupResult = reply);
            completedLoad = null;
            if (Dispatch.Setup.Take() is { } load) SetupResult = load with { RunId = RunId };
            if (TakeClickAttempt() is { } click)
            {
                if (lastClick is null || lastClick.ActionExecutionId != click.ActionExecutionId) lastClick = click;
                if (click.ReplayStep is { } index && replay?.Record(this, index, click) != true) captureFailed = true;
            }
            if (inputs is not null && TakeInputAttempt() is { } input) inputs[input.ActionExecutionId] = input;
            bool aborted = !snapshot.Events.Any(e => e.Reason is RunReason.WaitExpired or RunReason.MaxDuration or RunReason.PreparationTimeout)
                && snapshot.Primary.Cause.Reason is not (RunReason.PreparationTimeout or RunReason.MaxDuration or RunReason.WaitExpired);
            void RecordEnd<T>(T receipt)
            {
                try
                {
                    var step = Trace.BeginStep(GuaTraceStepKind.Lifecycle, "Action wait ended without confirmation");
                    if (string.IsNullOrEmpty(step) || !Trace.Record(step, "runner.action-unconfirmed", JsonSerializer.SerializeToElement(receipt)))
                        captureFailed = true;
                    Trace.EndStep(step, GuaTraceOutcome.Failed);
                }
                catch (Exception) { captureFailed = true; }
            }
            if (SetupResult is { Status: "Pending" }) RecordEnd(SetupResult = SetupResult.EndWait(aborted));
            if (lastClick is { Status: "Pending" }) RecordEnd(lastClick = lastClick.EndWait(aborted));
            if (inputs is not null)
                foreach (var receipt in inputs.Values.Where(r => r.Status == ActionAttemptStatus.Pending).ToArray())
                    RecordEnd(inputs[receipt.ActionExecutionId] = receipt.EndWait(aborted));
        }
    }

    internal void RecordSetup(GuardedUiReceipt receipt)
    {
        lock (gate)
        {
            if (actionWaitsClosed || primary is not null || completionAttempted) return;
            Dispatch.Setup.Take();
            SetupResult = receipt with { RunId = RunId };
            // A host completion or rejection precedes the finite Setup check. Keep the
            // original reply, but let that check decide whether it arrived in time.
            if (receipt.HasTerminalReply)
            {
                completedLoad = SetupResult;
                SetupResult = completedLoad.AwaitConfirmation();
                return;
            }
            TraceSetup(SetupResult);
        }
    }
    private void TraceSetup(GuardedUiReceipt receipt)
    {
        try
        {
            var step = Trace.BeginStep(GuaTraceStepKind.Lifecycle, "Approved fixture load");
            if (string.IsNullOrEmpty(step) ||
                !Trace.Record(step, "runner.setup-click", JsonSerializer.SerializeToElement(receipt)))
                captureFailed = true;
            Trace.EndStep(step, receipt.State == GuaRemoteDispatchState.Enqueued || receipt.Succeeded == true
                ? GuaTraceOutcome.Passed : GuaTraceOutcome.Failed);
        }
        catch { captureFailed = true; }
    }
    internal PreparationCode? PreparationResult
    {
        get { lock (gate) return preparation?.Code; }
    }
    internal object? PreparationSummary
    {
        get
        {
            lock (gate) return preparation is { } item
                ? verifiedCodexVersion is null
                    ? new { stage = item.Stage.ToString(), code = item.Code.ToString() }
                    : new { stage = item.Stage.ToString(), code = item.Code.ToString(), codexVersion = verifiedCodexVersion }
                : null;
        }
    }

    private string? verifiedCodexVersion;

    internal void RecordCodexReady(string version)
    {
        lock (gate)
        {
            verifiedCodexVersion = version;
            Record(new(PreparationStage.Planner, PreparationCode.Completed));
        }
    }

    public void Record(PreparationEvent evidence)
    {
        lock (gate)
        {
            if (completionAttempted) { captureFailed = true; return; }
            if (!actionWaitsClosed && completedLoad is { Succeeded: true } response &&
                evidence is { Stage: PreparationStage.Setup, Code: PreparationCode.Completed })
            {
                completedLoad = null;
                TraceSetup(SetupResult = response);
            }
            // Surface the same fixed diagnostic codes as the lifecycle Trace.
            // A later process-exit notification must not rewrite a ready start.
            if (preparation is null || preparation.Stage != PreparationStage.Ready &&
                preparation.Code is PreparationCode.Started or PreparationCode.Completed)
                preparation = evidence;
            var step = Trace.BeginStep(GuaTraceStepKind.Lifecycle, "Preparing");
            var stage = evidence.Stage.ToString();
            var code = evidence.Code.ToString();
            var details = verifiedCodexVersion is not null && evidence.Stage == PreparationStage.Planner
                ? JsonSerializer.SerializeToElement(new { stage, code, codexVersion = verifiedCodexVersion })
                : JsonSerializer.SerializeToElement(new { stage, code });
            if (string.IsNullOrEmpty(step) || !Trace.RecordStructural(step, "runner.preparation", details))
                captureFailed = true;
            Trace.EndStep(step, evidence.Code is PreparationCode.Started or PreparationCode.Completed
                ? GuaTraceOutcome.Passed : GuaTraceOutcome.Failed);
        }
    }

    /// <summary>Associate a genuine Gua observation ID with the owner's observation identity.
    /// Snapshot/profile authorization and capture completion belong to the caller.</summary>
    public string Observe(string ownerObservationId, ObservationBoundary boundary, string step,
        string channel, string reason, string availability, GuaTraceHost host,
        JsonElement? snapshot = null, string continuity = "unverified", bool sensitive = false)
    {
        lock (gate)
        {
            if (completionAttempted || (primary is null) == (boundary == ObservationBoundary.AfterCleanup) ||
                observationIds.ContainsKey(ownerObservationId) || observations.Count + decisions.Count >= maxReferences)
                throw new InvalidOperationException("TraceObservationBoundaryInvalid");
            var id = Trace.Observe(step, channel, reason, availability, host, snapshot, continuity, sensitive);
            if (id.Length == 0) { captureFailed = true; return id; }
            observationIds.Add(ownerObservationId, id); observations.Add(new(boundary, id)); return id;
        }
    }

    internal string? ObservationId(string logicalId)
    {
        lock (gate) return observationIds.GetValueOrDefault(logicalId);
    }

    public bool RecordPlannerDecision(string step, PlannerDecisionReference reference, string? approvedActionId = null)
    {
        lock (gate)
        {
            if (primary is not null || completionAttempted || reference.RunId != RunId ||
                !Enum.IsDefined(reference.Code) || !observationIds.TryGetValue(reference.BasedOnObservationId, out var observation) ||
                observations.Count + decisions.Count >= maxReferences)
                throw new InvalidOperationException("TraceDecisionReferenceInvalid");
            if (!SafeReference("decisionId", reference.DecisionRequestId) ||
                approvedActionId is not null && !SafeReference("actionId", approvedActionId))
            {
                captureFailed = true;
                return false;
            }
            var value = new DecisionReference(reference.DecisionRequestId, observation, approvedActionId, reference.Code.ToString());
            decisions.Add(value);
            var accepted = Trace.RecordStructural(step, "planner.reference", JsonSerializer.SerializeToElement(new
                { decisionId = value.DecisionId, observationId = observation, actionId = approvedActionId, code = value.ReasonCode }));
            captureFailed |= !accepted; return accepted;
        }
    }

    private bool SafeReference(string key, string id) =>
        CheckpointLabel.ValidId(id) && !redactor.IsSensitiveField(key) && redactor.Redact(id) == id;

    // Close the bounded Planner history at the same boundary as the action waits.
    // An already published click has one approval reference. Never create a
    // second decision for its final outcome or copy arbitrary proposal payloads.
    internal void RecordExploreFeedback(IReadOnlyList<PlannerDecisionReference> feedback, long omitted)
    {
        lock (gate)
        {
            var recorded = decisions.Select(item => item.DecisionId).ToHashSet(StringComparer.Ordinal);
            foreach (var group in feedback.GroupBy(item => item.DecisionRequestId, StringComparer.Ordinal))
            {
                if (!SafeReference("decisionId", group.Key)) { captureFailed = true; continue; }
                var step = Trace.BeginStep(GuaTraceStepKind.Mark, "Planner decision feedback");
                if (string.IsNullOrEmpty(step)) { captureFailed = true; return; }
                if (recorded.Add(group.Key)) captureFailed |= !RecordPlannerDecision(step, group.Last());
                captureFailed |= !Trace.RecordStructural(step, "planner.feedback", JsonSerializer.SerializeToElement(new
                {
                    decisionId = group.Key, codes = group.Select(item => item.Code.ToString()).ToArray(), omittedFeedback = omitted
                }));
                Trace.EndStep(step, GuaTraceOutcome.Passed);
            }
        }
    }

    /// <summary>Use directly as RunExecutor's pre-cleanup confirmation hook with its fresh token.</summary>
    public ValueTask<bool> ConfirmPrimaryAsync(RunSnapshot snapshot, CancellationToken token)
    {
        var timingOperation = ArtifactTimingDiagnostics.NextOperation();
        ArtifactTimingDiagnostics.Mark(store, "artifact.primary.enter", timingOperation);
        try
        {
            lock (gate)
            {
                ArtifactTimingDiagnostics.Mark(store, "artifact.primary.lock-acquired", timingOperation);
                if (primary is not null || completionAttempted) throw new InvalidOperationException("TracePrimaryAlreadyConfirmed");
                primary = snapshot.Primary;
                captureFailed |= !writer.ConfirmPrimary(Map(snapshot.Primary.Status));
                var step = Trace.BeginStep(GuaTraceStepKind.Lifecycle, "Primary confirmation");
                captureFailed |= !Trace.RecordStructural(step, "runner.primary", JsonSerializer.SerializeToElement(new
                    { status = primary.Status.ToString(), reason = primary.Cause.Reason.ToString(),
                        phase = primary.Cause.Phase.ToString(), origin = primary.Cause.Origin.ToString() }));
                Trace.EndStep(step, Map(primary.Status));
                ArtifactTimingDiagnostics.Mark(store, "artifact.primary.trace-returned", timingOperation);
                var witnesses = snapshot.DecisionObservationIds.ToHashSet(StringComparer.Ordinal);
                var references = observations.Where(x => x.Boundary != ObservationBoundary.AfterCleanup)
                    .Select(x => witnesses.Contains(x.ObservationId) ? x with { Boundary = ObservationBoundary.PrimaryDecision } : x)
                    .ToArray();
                var persistence = store.ConfirmWithDispatches(snapshot, references, decisions.ToArray(), dispatches.ToArray(), token);
                ArtifactTimingDiagnostics.Mark(store, "artifact.primary.store-returned", timingOperation, detail: persistence.Saved ? 1 : 0);
                return ValueTask.FromResult(persistence.Saved);
            }
        }
        catch
        {
            ArtifactTimingDiagnostics.Mark(store, "artifact.primary.exception", timingOperation);
            throw;
        }
        finally { ArtifactTimingDiagnostics.Mark(store, "artifact.primary.exit", timingOperation); }
    }

    public Task<GuaArtifactCompletion> CompleteAsync(RunOutcome original, DateTimeOffset finishedAt,
        GuaRecording? recording = null, bool recordingCaptureFailed = false, CancellationToken token = default)
        => CompleteCoreAsync(original, finishedAt, recording, recordingCaptureFailed, token, null);

    public Task<GuaArtifactCompletion> CompleteReplayAsync(ReplayOutcome replay, DateTimeOffset finishedAt, CancellationToken token = default)
        => CompleteCoreAsync(replay.Run, finishedAt, null, false, token, replay);

    private async Task<GuaArtifactCompletion> CompleteCoreAsync(RunOutcome original, DateTimeOffset finishedAt,
        GuaRecording? recording, bool recordingCaptureFailed, CancellationToken token, ReplayOutcome? replay)
    {
        ObservationReference[] cleanup;
        lock (gate)
        {
            if (completionAttempted || primary != original.Primary) throw new InvalidOperationException("TraceCompletionStateInvalid");
            completionAttempted = true;
            cleanup = observations.Where(x => x.Boundary == ObservationBoundary.AfterCleanup).ToArray();
            foreach (var result in timedResults) Trace.AttachTimedResult(result);
            var step = Trace.BeginStep(GuaTraceStepKind.Lifecycle, "Postprocessing");
            captureFailed |= !Trace.RecordStructural(step, "runner.postprocessing", JsonSerializer.SerializeToElement(new
                { complete = original.PostProcessingComplete, reasons = original.PostProcessing.Select(x => x.Reason.ToString()).ToArray() }));
            Trace.EndStep(step, original.PostProcessingComplete ? GuaTraceOutcome.Passed : GuaTraceOutcome.Failed);
            if (captureFailed) Trace.MarkCaptureFailure();
        }
        var bundles = await writer.CompleteAsync(recording, recordingCaptureFailed, proposed =>
            store.CanPublishArtifacts(original, [Receipt(ArtifactKind.Trace, proposed.Trace), Receipt(ArtifactKind.Recording, proposed.Recording)],
                cleanup, finishedAt)).ConfigureAwait(false);
        ArtifactReceipt[] receipts = [Receipt(ArtifactKind.Trace, bundles.Trace), Receipt(ArtifactKind.Recording, bundles.Recording)];
        return new(replay is null ? store.Complete(original, receipts, cleanup, finishedAt, token) :
            store.CompleteReplay(replay, receipts, cleanup, finishedAt, token), receipts);
    }
    private static GuaTraceOutcome Map(ResultStatus status) => status switch
    { ResultStatus.Passed => GuaTraceOutcome.Passed, ResultStatus.Aborted => GuaTraceOutcome.Interrupted, _ => GuaTraceOutcome.Failed };
    private static ArtifactReceipt Receipt(ArtifactKind kind, GuaArtifactBundle bundle) => new(kind,
        Enum.Parse<ArtifactState>(bundle.State.ToString()), bundle.Entry?.Name, bundle.Entry?.Bytes, bundle.Entry?.Sha256,
        bundle.AdditionalFiles?.Select(x => new ArtifactFileReference(x.Name, x.Bytes, x.Sha256)).ToArray());
    public ValueTask DisposeAsync() => writer.DisposeAsync();
}
