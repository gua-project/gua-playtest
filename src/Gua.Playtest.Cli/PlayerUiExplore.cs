using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Testing;
using Gua.Core;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>Shared Runner authority for explicitly approved Player clicks. A Planner
/// proposes a Decision. Only the gate and the guarded host can authorize its effect.</summary>
internal sealed partial class PlayerUiExplore : IExploreResynchronizingFeed, IPlannerAuthority, IPreparationPlannerCheck
{
    internal sealed record ProposalReference(string RunId, string DecisionRequestId, string BasedOnObservationId);
    private readonly Func<BridgeObservations> createPublicSource;
    private BridgeObservations? activeRead;
    private readonly Func<GuaObservationConnection> judgement;
    private IRunObservationFeed? monitored;
    private IRunObservationFeed Feed => monitored ?? throw new InvalidOperationException("ExploreNotRunning");
    private readonly IClock clock;
    private readonly ScriptedExploreOptions? program;
    private readonly Action<GuardedInputReceipt>? recordInput;
    private readonly Action<Gua.Testing.Recording.GuaTimedSegmentResult>? recordSegment;
    private readonly int maxNodes, maxBytes;
    private readonly Action verify;
    private readonly Action<Exception> connectionFailure;
    private readonly Action<GuardedUiReceipt> record;
    private readonly Func<GuardedUiClick, GuardedClickRecording> createRecording;
    private readonly Action<string, UiSnapshotReads> recordPublic;
    private readonly JsonObject[] reads;
    private readonly Dictionary<string, JsonObject> clicks;
    internal LivePlannerAdapter? Live { get; }
    internal CodexPlannerAdapter? Codex { get; }
    // The host owns this Run's already-isolated server and disposes it after
    // input release. No observation, scenario or CLI default can select one.
    private readonly CodexAppServer? codex;
    private bool PlannerSelectsTarget => Live is not null || codex is not null;
    internal Func<GuardedUiClick, string, GuardedClickRecording>? RecordSelected { get; init; }
    internal PersistenceRedactor? PublicSecrets { get; init; }
    internal Action<string, TimeSpan, JsonObject>? PublicObserver { get; init; }
    private GuardedUiClick? click;
    private volatile bool settling;
    private ProjectedPlannerState? latest;
    private PlannerGate? plannerGate;
    private GuaTimedExplore? timed;
    private ProgressSummary? lastProgress;
    private long sequence;
    private int released;
    private readonly object resources = new();
    private readonly object releaseGate = new();
    private Task<bool>? releaseTask;
    internal ProposalReference? DecisionReference => plannerGate?.LastRequest?.Input is { } input
        ? new(input.RunId, input.DecisionRequestId, input.BasedOnObservationId) : null;
    internal long Requests => plannerGate?.Requests ?? 0;
    internal long PollsStarted { get; private set; }
    internal long PollsCompleted { get; private set; }

    internal PlayerUiExplore(Uri endpoint, Func<GuaObservationConnection> judgement, IClock clock,
        string[] targets, int maxNodes, int maxBytes, TimeSpan timeout, Action verify, Action<Exception> connectionFailure,
        Action<GuardedUiReceipt> record, Func<GuardedUiClick, GuardedClickRecording> createRecording,
        Action<string, UiSnapshotReads> recordPublic, LivePlanner? live = null,
        ScriptedExploreOptions? program = null, Action<GuardedInputReceipt>? recordInput = null,
        Action<Gua.Testing.Recording.GuaTimedSegmentResult>? recordSegment = null, CodexAppServer? codex = null,
        Gua.Testing.GuaNetworkBridgeEndpoint? network = null, RuntimeNetworkProfile? networkProfile = null)
    {
        if (program is not null && live is not null || codex is not null && (live is not null || program is not null))
            throw new InvalidOperationException("ExploreProviderConflict");
        this.codex = codex;
        if (codex is not null) Codex = new(codex);
        this.judgement = judgement; this.clock = clock; this.program = program; this.maxBytes = maxBytes; this.maxNodes = maxNodes;
        this.recordInput = recordInput; this.recordSegment = recordSegment;
        this.verify = verify; this.record = record; this.createRecording = createRecording;
        this.connectionFailure = connectionFailure;
        this.recordPublic = recordPublic;
        createPublicSource = () => new(endpoint.AbsoluteUri, GuaObservationProfile.Player, timeout, maxNodes, maxBytes, network, networkProfile);
        reads = program?.Reads ?? targets.SelectMany(PublicReads).ToArray();
        clicks = targets.ToDictionary(target => target, ClickDecision, StringComparer.Ordinal);
        if (live is not null) Live = new(live, targets, createPublicSource, verify, timeout, clock);
    }
    internal static JsonObject ClickDecision(string target) => new()
    {
        ["kind"] = "execute", ["mode"] = "single", ["action"] = new JsonObject
        { ["kind"] = "ui", ["selector"] = new JsonObject { ["id"] = new JsonObject { ["value"] = target } }, ["operation"] = "click" }
    };
    internal static JsonObject[] PublicReads(string target)
    {
        JsonObject Read(string field) => new()
        {
            ["target"] = new JsonObject { ["source"] = "ui", ["selector"] = new JsonObject { ["id"] = new JsonObject { ["value"] = target } } },
            ["region"] = "standard", ["field"] = field, ["valueType"] = new JsonObject { ["type"] = "bool" }
        };
        return [Read("visible"), Read("enabled")];
    }
    internal static bool PublicUiReadAllowed(JsonNode? read)
    {
        if (read?["target"]?["source"]?.GetValue<string>() != "ui" || read["region"]?.GetValue<string>() != "standard" ||
            read["valueType"]?["type"]?.GetValue<string>() is not ("bool" or "integer" or "number" or "string") ||
            read["target"]?["selector"] is not JsonObject selector || selector.Count != 1 || selector["id"] is not JsonObject id ||
            id["match"]?.GetValue<string>() is { } match && match != "exact" || id["value"]?.GetValue<string>() is not { Length: > 0 and <= 128 } text)
            return false;
        return text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
    }

    public ValueTask<bool> CheckAsync(CancellationToken token) => new(Task.Factory.StartNew(() =>
    {
        using var interrupt = token.Register(() => Volatile.Read(ref activeRead)?.Interrupt());
        lock (resources)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref released) != 0) throw new InvalidOperationException("ExplorePublicSourceClosed");
            if (codex is { IsReady: false }) return false;
            latest = CapturePublic().Projection;
            Live?.Capture(latest.Observation, token);
            token.ThrowIfCancellationRequested(); return true;
        }
    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default));

    internal readonly record struct PublicSample(ProjectedPlannerState Projection, TimeSpan? CapturedAt)
    {
        internal ExploreObservation Combine(RunObservation judgement, ProgressObservation progress, PublicWait? wait)
        {
            // The private feed can complete after a public within boundary.
            // Only the Run owner confirms the result against its real deadline.
            if (CapturedAt is { } at) wait?.Observe(Projection, at);
            return new(judgement, Projection, progress);
        }
    }

    private PublicSample CapturePublic(bool resubscribe = false)
    {
        lock (resources)
        {
            if (Volatile.Read(ref released) != 0) throw new InvalidOperationException("ExplorePublicSourceClosed");
            using var source = createPublicSource(); Volatile.Write(ref activeRead, source);
            try
            {
                if (resubscribe)
                {
                    source.Resubscribe();
                    if (!source.SubscriptionMatches(source.Identify())) throw new InvalidOperationException("ExplorePublicIdentityMismatch");
                }
                return CapturePublic(source);
            }
            finally { Volatile.Write(ref activeRead, null); }
        }
    }
    private PublicSample CapturePublic(BridgeObservations publicSource)
    {
        verify();
        // Values belong to one immutable native tree bracketed by actual
        // source/profile/epoch checks, rather than separate per-field RPCs.
        var minimumFrame = judgement().TimeControl?.PublishedFrame ?? 0;
        var snapshot = publicSource.ReadPlayerSnapshot(reads);
        if (snapshot.Identity.FrameSequence < minimumFrame) throw new InvalidOperationException("TimeObservationStale");
        var capturedAt = clock.Elapsed;
        var metadata = publicSource.PlayerActions();
        var definitionsJson = metadata.Json;
        if (Encoding.UTF8.GetByteCount(definitionsJson) > maxBytes ||
            !(GuaDistribution.ValidateJson("game-input-actions-v2.schema.json", definitionsJson) ||
                GuaDistribution.ValidateJson("game-input-actions.schema.json", definitionsJson)))
            throw new InvalidOperationException("ExplorePublicDefinitionsUnavailable");
        var identity = snapshot.Identity;
        if (identity.SourceId != metadata.SourceId || identity.SessionEpoch != metadata.SessionEpoch ||
            identity.Profile != "Player" || judgement().LastIdentity is not { } privateIdentity ||
            privateIdentity.SourceId != identity.SourceId || privateIdentity.Epoch != identity.SessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new InvalidOperationException("ExplorePublicIdentityMismatch");
        var definitions = ProjectDefinitions(definitionsJson, identity.SessionEpoch, maxNodes, program?.Buttons ?? []);
        var id = "public-" + Interlocked.Increment(ref sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var observation = ProjectPublic(id, snapshot, reads);
        if (PublicSecrets is { } secrets) RequirePublic(observation, definitions, secrets);
        verify();
        recordPublic(id, snapshot);
        PublicObserver?.Invoke(id, capturedAt, observation);
        return new(new(id, observation, definitions, reads.Select(x => (JsonObject)x.DeepClone()).ToArray(), program?.Waits ?? []), capturedAt);
    }

    internal static void RequirePublic(JsonObject observation, JsonObject definitions, PersistenceRedactor secrets)
    {
        // Even an accidentally echoed launch key in a Player label, action or
        // source ID must fail before a Planner capture or trace attachment.
        if (!CommandOutput.SafeJson(observation.ToJsonString(), secrets) || !CommandOutput.SafeJson(definitions.ToJsonString(), secrets))
            throw new InvalidOperationException("ExplorePrivateValue");
    }

    internal static JsonObject ProjectDefinitions(string definitionsJson, ulong epoch, int maxNodes, string[] buttons)
    {
        var definitions = JsonNode.Parse(definitionsJson)!.AsObject();
        var actions = definitions["actions"]!.AsArray();
        if (definitions["sessionEpoch"]!.GetValue<ulong>() != epoch || actions.Count > maxNodes ||
            actions.Any(a => a!["agentExposure"]?.GetValue<string>() == "private") ||
            actions.Select(a => a!["id"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != actions.Count)
            throw new InvalidOperationException("ExplorePublicDefinitionsChanged");
        // A UI-only Planner has no permission to use any semantic game input.
        for (int i = actions.Count - 1; i >= 0; i--)
        {
            var action = actions[i]!;
            if (!buttons.Contains(action["id"]!.GetValue<string>(), StringComparer.Ordinal) ||
                action["valueType"]?.GetValue<string>() != "button" || action["active"]?.GetValue<bool>() != true ||
                action["requiresConfirmation"]?.GetValue<bool>() != false)
                actions.RemoveAt(i);
        }
        return definitions;
    }

    internal static JsonObject ProjectPublic(string id, UiSnapshotReads snapshot, JsonObject[] reads)
    {
        var identity = snapshot.Identity;
        var captured = snapshot.Collections;
        if (identity.Profile != "Player" || captured.Count != reads.Length || captured.Count == 0 && snapshot.CapturedAt is null)
            throw new InvalidOperationException("ExplorePublicIdentityMismatch");
        var publicReads = new JsonArray();
        for (int index = 0; index < reads.Length; index++)
        {
            var collection = captured[index];
            var value = collection.Reads.Count == 1 ? collection.Reads[0] : null;
            var availability = collection.Availability == ReadAvailability.Available
                ? value?.Availability ?? ReadAvailability.Unavailable : collection.Availability;
            if (availability == ReadAvailability.Available &&
                (value?.Identity is not { } source || value.Value is null || source.Source != "ui" ||
                 source.SourceId != identity.SourceId || source.SessionEpoch != identity.SessionEpoch ||
                 source.Profile != "player" || source.Revision != identity.Revision || source.FrameSequence != identity.FrameSequence ||
                 source.RuntimeId != reads[index]["target"]!["selector"]!["id"]!["value"]!.GetValue<string>()))
                availability = ReadAvailability.Stale;
            var item = new JsonObject { ["read"] = reads[index].DeepClone(), ["status"] = availability.ToString().ToLowerInvariant() };
            if (availability == ReadAvailability.Available && value?.Value is { } wire) item["value"] = JsonNode.Parse(wire.GetRawText());
            publicReads.Add(item);
        }
        return new JsonObject
        {
            ["observationId"] = id, ["observedAt"] = (snapshot.CapturedAt ?? captured[0].ObservedAt).ToString("O"), ["profile"] = "Player",
            ["sources"] = new JsonArray(new JsonObject { ["source"] = "ui", ["sourceId"] = identity.SourceId,
                ["sessionEpoch"] = identity.SessionEpoch, ["revision"] = identity.Revision, ["frameSequence"] = identity.FrameSequence }),
            ["complete"] = publicReads.All(x => x!["status"]!.GetValue<string>() == "available"), ["reads"] = publicReads
        };
    }

    public ValueTask<ExploreObservation> CaptureAsync(CancellationToken token) => CaptureAsync(token, false);
    public ValueTask<ExploreObservation> CaptureFullAsync(CancellationToken token) => CaptureAsync(token, true);

    private async ValueTask<ExploreObservation> CaptureAsync(CancellationToken token, bool full)
    {
        var sample = await Task.Factory.StartNew(() =>
        {
            // An obsolete capture token is not permission to destroy this Run's
            // public connection. SDK calls are finite; the owner joins before reuse.
            token.ThrowIfCancellationRequested();
            // The guarded channel may still be inside a synchronous send or poll.
            // Do not acquire its lock to decide whether to capture public state.
            var value = settling ? new PublicSample(StaleWhileSettling(latest!), null) : CapturePublic(full);
            token.ThrowIfCancellationRequested(); return value;
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        var observation = await Feed.CaptureAsync(token).ConfigureAwait(false);
        latest = sample.Projection;
        return Frame(observation, sample);
    }
    internal static ProjectedPlannerState StaleWhileSettling(ProjectedPlannerState original)
    {
        var copy = (JsonObject)original.Observation.DeepClone(); copy["complete"] = false;
        foreach (var read in copy["reads"]!.AsArray().OfType<JsonObject>()) { read["status"] = "stale"; read.Remove("value"); }
        return original with { Observation = copy }; // Retain real ID/time/source; never invent a fresh sample.
    }

    // This factory only opens the two read-only handshakes for a new owner.
    // An HTTP connection error precedes any dispatch. Keep that evidence and
    // allow one fresh handshake under the same deadline. Never retry a click,
    // a protocol or identity mismatch, or an interrupted observation.
    internal static GuardedUiClick AcquireClick(BridgeObservations source, GuardedDispatchProgress<GuardedUiReceipt>? progress,
        Action verify, Action<Exception> connectionFailure, CancellationToken token, GuaGameTime? time = null)
    {
        try { return source.CreateGuardedUiClick(progress, time, verify); }
        catch (WebSocketException error) when (error.InnerException is HttpRequestException
            { HttpRequestError: HttpRequestError.ConnectionError, InnerException: SocketException })
        {
            connectionFailure(error);
            token.ThrowIfCancellationRequested();
            verify();
            token.ThrowIfCancellationRequested();
            return source.CreateGuardedUiClick(progress, time, verify);
        }
    }

    private GuardedUiReceipt Start(Action before, TimeSpan timeout, CancellationToken token, string? selected = null)
    {
        lock (resources)
        {
            token.ThrowIfCancellationRequested();
            if (Volatile.Read(ref released) != 0 || click is not null) throw new InvalidOperationException("ExploreDispatchClosed");
            using var source = createPublicSource(); Volatile.Write(ref activeRead, source);
            try
            {
                var dispatch = judgement().Dispatch;
                click = AcquireClick(source, dispatch.Click, verify, connectionFailure, token, judgement().TimeControl);
                token.ThrowIfCancellationRequested();
                // Stage the immutable basis before entering the SDK. Only the
                // guard's separate publication establishes a dispatch attempt.
                dispatch.ClickProposal = DecisionReference ?? throw new InvalidOperationException("ExploreProposalMissing");
                void Guard()
                {
                    if (judgement().TimeControl is { Controlled: true }) judgement().VerifySequenceDispatch(click, token);
                    if (Live is null) before();
                    else if (!Live.BeginDispatch(dispatch.ClickProposal.DecisionRequestId, before))
                        throw new RunFailureException(new(RunReason.PlannerConnectionFailure, RunPhase.Execution, RunOrigin.Planner));
                }
                if (selected is null) return createRecording(click).Start(Guard, timeout, token);
                if (codex is not null && RecordSelected is not null)
                    return RecordSelected(click, selected).Start(Guard, timeout, token);
                return click.Click(selected, Guard, token);
            }
            finally { Volatile.Write(ref activeRead, null); }
        }
    }
    public ValueTask WaitForChangeAsync(CancellationToken token) => Feed.WaitForChangeAsync(token);
    private ExploreObservation Frame(RunObservation observation, PublicSample sample)
        => sample.Combine(observation, program is not null
            ? judgement().LatestProgress ?? throw new InvalidOperationException("ExploreProgressMissing")
            : new(observation.CapturedAt,
            new Dictionary<string, Runner.Conditions.ConditionObservationUnit>(), new Dictionary<string, Runner.Conditions.ConditionLeafObservation>()),
            Volatile.Read(ref activeWait));

    internal ValueTask<bool> ExecuteAsync(RunSession run, PreparedHost prepared, ResourceLimits limits,
        string runId, string publicObjective, PlannerCheckpoint[]? publicCheckpoints,
        ProgressDefinitions progress, bool hasSuccess, OwnedCleanup cleanup, CancellationToken caller)
    {
        monitored = prepared.Feed;
        Live?.Start(run.RunningOrigin!.Value);
        IPlanner<PlannerInputDocument, PlannerReply> planner = Live is not null ? Live :
            Codex is not null ? Codex :
            new Script(program?.Proposals.Decisions ?? [clicks.Values.Single()], program is null && !hasSuccess);
        var gate = plannerGate = new PlannerGate(run, clock, this, runId, publicObjective, limits, publicCheckpoints);
        IExploreWork work = new Work(this, run.Limits.WaitTimeout);
        if (program is not null && judgement().TimeControl is { SupportsTimedSegments: true } time)
        {
            var host = new GuaGameTime.StepHost(time, program.Buttons, maxNodes,
                () => JsonSerializer.SerializeToElement(latest!.ActionDefinitions), new(runId, () =>
                {
                    var progress = judgement().Dispatch;
                    progress.InputDecisionId = DecisionReference!.DecisionRequestId;
                    return progress.Input;
                }, recordInput!, recordSegment));
            timed = new(host, new(limits.MaxSegmentMilliseconds, limits.MaxLatenessMilliseconds,
                limits.CleanupTimeoutMilliseconds, Gua.Testing.Recording.GuaSegmentClock.Simulation, false, false));
            work = new TimedExploreWork(timed.PlayAsync, work);
        }
        return ExploreDriver.ExecuteRunningAsync(run, gate, planner, this, work,
            progress, limits, Frame(prepared.Boundary.InitialObservation, new(latest!, null)),
            _ => ValueTask.FromResult(true), cleanup, caller, summary => lastProgress = summary);
    }

    private sealed class Script(JsonObject[] decisions, bool legacyObjectiveOnly) : IPlanner<PlannerInputDocument, PlannerReply>
    {
        private int proposed;
        private string? clickRequest;
        public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            // Consume the proposal once even on rejection. Exhaustion never loops the script.
            var index = Interlocked.Increment(ref proposed) - 1;
            if (legacyObjectiveOnly && index == 0) clickRequest = input.DecisionRequestId;
            // A finish report can itself be confirmed. Only the one actual
            // click's confirmation can end the objective-only script.
            var claimed = clickRequest is not null && input.Feedback.Any(item =>
                item["relatedDecisionRequestId"]?.GetValue<string>() == clickRequest && item["code"]?.GetValue<string>() == "Confirmed");
            var next = index < decisions.Length ? (JsonObject)decisions[index].DeepClone() :
                new JsonObject { ["kind"] = "finish", ["report"] = claimed ? "goalClaimed" : "cannotProceed" };
            return ValueTask.FromResult(new PlannerReply(PlannerReplyStatus.Completed, Encoding.UTF8.GetBytes(
                ContractJson.Serialize(new PlannerDecisionDocument(input.RunId, input.DecisionRequestId, input.BasedOnObservationId, next)))));
        }
    }

    // A failed completion carries as much original host evidence as a successful
    // one. Only the monitor may decide that either reply arrived in time.
    internal sealed class ClickEvidence(Action<GuardedUiReceipt> record)
    {
        private GuardedUiReceipt? completed;
        internal void Receive(GuardedUiReceipt value)
        {
            if (value.HasTerminalReply) completed = value;
            record(value.AwaitConfirmation());
        }
        internal void Confirm()
        {
            if (completed is { } accepted) { completed = null; record(accepted); }
        }
    }

    private sealed class Work(PlayerUiExplore owner, TimeSpan timeout) : IExploreWork
    {
        private Action? confirm;
        public void OnExecutionConfirmed() => Interlocked.Exchange(ref confirm, null)?.Invoke();

        public ValueTask<ExploreReceipt> ExecuteAsync(JsonObject decision, IExploreCalls calls, CancellationToken token)
        {
            confirm = null;
            if (decision["kind"]!.GetValue<string>() == "observe") return ValueTask.FromResult(new ExploreReceipt(ExploreWorkStatus.Completed, true));
            if (decision["kind"]!.GetValue<string>() == "wait") return owner.WaitAsync(decision["condition"]!.AsObject(), token);
            if (decision["action"]?["kind"]?.GetValue<string>() != "ui")
                return owner.PressAsync(decision["action"]!.AsObject(), calls, callback => confirm = callback, token);
            return new(Task.Run(async () =>
            {
                try { return await ClickAsync(decision, calls, token).ConfigureAwait(false); }
                finally
                {
                    if (owner.program is not null || owner.PlannerSelectsTarget) owner.CloseClick();
                }
            }, token));
        }

        private async Task<ExploreReceipt> ClickAsync(JsonObject decision, IExploreCalls calls, CancellationToken token)
        {
            var evidence = new ClickEvidence(owner.Record);
            confirm = evidence.Confirm;
            var selected = owner.program is not null ? decision["action"]!["selector"]!["id"]!["value"]!.GetValue<string>()
                : !owner.PlannerSelectsTarget ? null : owner.Target(decision) ?? throw new InvalidOperationException("ExploreWorkUnsupported");
            var receipt = await calls.SendGuardedAsync(0, owner.judgement().Dispatch.Click.Published, before =>
            {
                owner.verify();
                owner.settling = true;
                var result = owner.Start(before, timeout, token, selected); evidence.Receive(result);
                if (result.State != GuaRemoteDispatchState.Enqueued) owner.settling = false;
                return new ExploreSend<GuardedUiReceipt>(result, result.State is GuaRemoteDispatchState.Enqueued or GuaRemoteDispatchState.Completed);
            }, token).ConfigureAwait(false);
            while (receipt.State == GuaRemoteDispatchState.Enqueued)
            {
                await owner.clock.DelayAsync(TimeSpan.FromMilliseconds(25), token).ConfigureAwait(false);
                receipt = await calls.PollGuardedAsync(() =>
                {
                    owner.verify(); owner.PollsStarted++; var value = owner.click!.Poll(); owner.PollsCompleted++;
                    if (value.State != GuaRemoteDispatchState.Enqueued) evidence.Receive(value);
                    return value;
                }, token).ConfigureAwait(false);
            }
            if (owner.program is null && owner.Live is null && owner.PollsStarted != 0)
            {
                lock (owner.resources)
                {
                    owner.click?.Dispose();
                    owner.settling = false;
                }
            }
            return new ExploreReceipt(receipt.State switch
            {
                GuaRemoteDispatchState.Completed when receipt.Succeeded == true => ExploreWorkStatus.Completed,
                GuaRemoteDispatchState.Uncertain => ExploreWorkStatus.Unconfirmed,
                _ => receipt.DispatchBegan ? ExploreWorkStatus.Failed : ExploreWorkStatus.NotSent
            }, true);
        }
    }

    private void Record(GuardedUiReceipt receipt)
    {
        if (DecisionReference is { } proposal) Live?.Record(proposal.DecisionRequestId, receipt);
        record(receipt);
    }

    private string? Target(JsonObject proposal) =>
        clicks.FirstOrDefault(pair => JsonNode.DeepEquals(pair.Value, proposal)).Key;

    public bool InputsNeutral => timed?.InputsNeutral ?? true;
    public bool RequiresResynchronization => Volatile.Read(ref released) != 0 || latest is null ||
        program is not null && latest.Observation["reads"]!.AsArray().Any(r => r!["status"]!.GetValue<string>() is "stale" or "gap");
    private bool WithoutTarget(JsonObject proposal) => Live is null && (proposal["kind"]?.GetValue<string>() == "finish" ||
        codex is not null && proposal["kind"]?.GetValue<string>() == "wait" && proposal["durationMilliseconds"] is not null);
    public bool CheckPermissions(JsonObject proposal) => program is null ? WithoutTarget(proposal) || Target(proposal) is not null
        : Permitted(program, proposal);
    public bool CheckDefinitions(JsonObject proposal) => program is null ? CheckPermissions(proposal) :
        timed is null && proposal["segment"] is not null || DefinitionsCurrent(proposal, latest!);
    public bool CheckClock(JsonObject proposal) => program is null ? CheckPermissions(proposal) :
        proposal["mode"]?.GetValue<string>() != "timed" || timed?.CheckClock(proposal) == true;
    public bool CheckInputBoundary(JsonObject proposal) => CheckPermissions(proposal) &&
        (proposal["mode"]?.GetValue<string>() != "timed" || timed?.CheckInputBoundary(proposal) == true);
    public bool CheckContext(JsonObject proposal, ProjectedPlannerState basis)
    {
        if (program is not null) return RelevantContextCurrent(proposal, basis);
        var guard = WithoutTarget(proposal) ? null : click?.Receipt;
        if (!ContextCurrent(latest, basis, guard)) return false;
        if (codex is not null) return guard is null || guard.NodeId == Target(proposal);
        // A board may swap labels without changing either selector. Never
        // carry a video proposal across a different tree revision.
        return Live is null || DecisionReference is { } reference && reference.BasedOnObservationId == basis.ObservationId &&
            Live.MayDispatch(reference.DecisionRequestId) &&
            JsonNode.DeepEquals(latest!.Observation["sources"]![0]!["revision"], basis.Observation["sources"]![0]!["revision"]) &&
            (guard is null || guard.NodeId == Target(proposal));
    }
    internal static bool ContextCurrent(ProjectedPlannerState? latest, ProjectedPlannerState basis, GuardedUiReceipt? guard)
    {
        var actual = latest?.Observation["sources"]?[0]; var source = basis.Observation["sources"]?[0];
        if (actual is null || source is null || latest!.Observation["profile"]?.GetValue<string>() != "Player" ||
            basis.Observation["profile"]?.GetValue<string>() != "Player" ||
            !JsonNode.DeepEquals(actual["sourceId"], source["sourceId"]) || !JsonNode.DeepEquals(actual["sessionEpoch"], source["sessionEpoch"])) return false;
        if (guard is null) return true;
        // The guard must cover the latest public snapshot. A newer tree than
        // the proposal can still authorize the same visible, enabled target.
        if (guard.SourceId != source["sourceId"]!.GetValue<string>() || guard.Profile != "Player" ||
            guard.SessionEpoch != source["sessionEpoch"]!.GetValue<ulong>() ||
            !JsonNode.DeepEquals(actual["revision"], JsonValue.Create(guard.Revision))) return false;
        var revision = source["revision"]!.GetValue<ulong>();
        if (guard.Revision == revision) return true;
        if (guard.Revision < revision || guard.NodeId is null) return false;
        // A planner can have several allowed buttons. Only the selected one
        // must remain uniquely visible and enabled at both captures.
        return SelectedTargetAvailable(basis, guard.NodeId) && SelectedTargetAvailable(latest, guard.NodeId);
    }
    private static bool SelectedTargetAvailable(ProjectedPlannerState? state, string id)
    {
        if (state?.Observation["profile"]?.GetValue<string>() != "Player" ||
            state.Observation["reads"] is not JsonArray items || items.Count != state.PublicReads.Length) return false;
        // ProjectPublic ties every entry to the same tree. Another allowed button
        // may be absent. Missing entries, stale captures and gaps still fail closed.
        var complete = true;
        for (int i = 0; i < items.Count; i++)
        {
            var status = items[i]?["status"]?.GetValue<string>();
            if (!JsonNode.DeepEquals(items[i]?["read"], state.PublicReads[i]) ||
                status is not ("available" or "unavailable")) return false;
            if (status == "unavailable") complete = false;
        }
        return state.Observation["complete"]?.GetValue<bool>() == complete && VisibleAndEnabled(items, id);
    }

    internal static bool VisibleAndEnabled(JsonArray items, string target)
    {
        foreach (var read in PublicReads(target))
        {
            var matches = items.Where(item => JsonNode.DeepEquals(item?["read"], read)).ToArray();
            if (matches is not [JsonObject match] || match["status"]?.GetValue<string>() != "available" ||
                match["value"]?["type"]?.GetValue<string>() != "bool" ||
                match["value"]?["value"]?.GetValue<bool>() != true) return false;
        }
        return true;
    }
    private static bool TargetAvailable(ProjectedPlannerState? state, JsonObject[] expected)
    {
        if (state?.Observation["complete"]?.GetValue<bool>() != true ||
            state.Observation["reads"] is not JsonArray items || items.Count != expected.Length) return false;
        for (int index = 0; index < items.Count; index++)
        {
            var item = items[index];
            if (!JsonNode.DeepEquals(item?["read"], expected[index]) || item?["status"]?.GetValue<string>() != "available" ||
                item["value"]?["type"]?.GetValue<string>() != "bool" || item["value"]?["value"]?.GetValue<bool>() != true) return false;
        }
        return true;
    }
    public bool CheckTargets(JsonObject proposal, ProjectedPlannerState basis)
    {
        if (program is not null)
            return proposal["action"]?["kind"]?.GetValue<string>() != "ui" || TargetReady(proposal, basis) && TargetReady(proposal, latest!);
        if (WithoutTarget(proposal)) return true;
        if (!PlannerSelectsTarget) return TargetAvailable(latest, reads);
        if (Target(proposal) is not { } id) return false;
        if (Live is not null)
            return LivePlannerAdapter.Available(basis.Observation, id) && LivePlannerAdapter.Available(latest?.Observation, id);
        return SelectedTargetAvailable(basis, id) && SelectedTargetAvailable(latest, id);
    }

    public ValueTask<bool> ReleaseAsync(CancellationToken token)
    {
        Interlocked.Exchange(ref released, 1); Volatile.Read(ref activeRead)?.Interrupt();
        lock (releaseGate)
            return new(releaseTask ??= Task.Factory.StartNew(() =>
            {
                try { CloseClick(); }
                finally { ClosePress(); }
                return true;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }
}
