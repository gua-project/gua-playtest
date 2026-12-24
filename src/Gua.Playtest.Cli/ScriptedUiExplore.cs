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
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>Trusted finite script composition. Public source and judgement have independent connections;
/// the script receives only PlannerInput, never a connection, Scenario or private judgement.</summary>
internal sealed partial class ScriptedUiExplore : IExploreResynchronizingFeed, IPlannerAuthority, IPreparationPlannerCheck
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
    private readonly int maxNodes, maxBytes;
    private readonly Action verify;
    private readonly Action<Exception> connectionFailure;
    private readonly Action<GuardedUiReceipt> record;
    private readonly Func<GuardedUiClick, GuardedClickRecording> createRecording;
    private readonly Action<string, UiSnapshotReads> recordPublic;
    private readonly JsonObject[] reads;
    private readonly JsonObject? clickDecision;
    private GuardedUiClick? click;
    private volatile bool settling;
    private ProjectedPlannerState? latest;
    private PlannerGate? plannerGate;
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

    internal ScriptedUiExplore(Uri endpoint, Func<GuaObservationConnection> judgement, IClock clock,
        string? target, int maxNodes, int maxBytes, TimeSpan timeout, Action verify, Action<Exception> connectionFailure,
        Action<GuardedUiReceipt> record, Func<GuardedUiClick, GuardedClickRecording> createRecording,
        Action<string, UiSnapshotReads> recordPublic, ScriptedExploreOptions? program = null, Action<GuardedInputReceipt>? recordInput = null)
    {
        this.judgement = judgement; this.clock = clock; this.program = program; this.maxBytes = maxBytes; this.maxNodes = maxNodes;
        this.recordInput = recordInput;
        this.verify = verify; this.record = record; this.createRecording = createRecording;
        this.connectionFailure = connectionFailure;
        this.recordPublic = recordPublic;
        createPublicSource = () => new(endpoint.AbsoluteUri, GuaObservationProfile.Player, timeout, maxNodes, maxBytes);
        reads = program?.Reads ?? PublicReads(target ?? throw new ArgumentNullException(nameof(target)));
        clickDecision = target is null ? null : ClickDecision(target);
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
            latest = CapturePublic().Projection; token.ThrowIfCancellationRequested(); return true;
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
        var snapshot = publicSource.ReadPlayerSnapshot(reads);
        var capturedAt = clock.Elapsed;
        using var metadata = publicSource.CreateGuardedUiClick();
        var definitionsJson = metadata.GetGameInputActionsJson();
        if (Encoding.UTF8.GetByteCount(definitionsJson) > maxBytes ||
            !(GuaDistribution.ValidateJson("game-input-actions-v2.schema.json", definitionsJson) ||
                GuaDistribution.ValidateJson("game-input-actions.schema.json", definitionsJson)))
            throw new InvalidOperationException("ExplorePublicDefinitionsUnavailable");
        var identity = snapshot.Identity;
        if (identity.SourceId != metadata.SourceId || identity.SessionEpoch != metadata.SessionEpoch ||
            identity.Profile != "Player" || judgement().LastIdentity is not { } privateIdentity ||
            privateIdentity.SourceId != identity.SourceId || privateIdentity.Epoch != identity.SessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new InvalidOperationException("ExplorePublicIdentityMismatch");
        var definitions = JsonNode.Parse(definitionsJson)!.AsObject();
        if (definitions["sessionEpoch"]!.GetValue<ulong>() != identity.SessionEpoch ||
            definitions["actions"]!.AsArray().Count > maxNodes ||
            definitions["actions"]!.AsArray().Any(a => a!["agentExposure"]?.GetValue<string>() == "private") ||
            definitions["actions"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()).Distinct(StringComparer.Ordinal).Count() != definitions["actions"]!.AsArray().Count)
            throw new InvalidOperationException("ExplorePublicDefinitionsChanged");
        if (program is not null)
        {
            var actions = definitions["actions"]!.AsArray();
            for (int i = actions.Count - 1; i >= 0; i--)
                if (!program.Buttons.Contains(actions[i]!["id"]!.GetValue<string>(), StringComparer.Ordinal)) actions.RemoveAt(i);
        }
        var id = "public-" + Interlocked.Increment(ref sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var observation = ProjectPublic(id, snapshot, reads);
        verify();
        recordPublic(id, snapshot);
        return new(new(id, observation, definitions, reads.Select(x => (JsonObject)x.DeepClone()).ToArray(), program?.Waits ?? []), capturedAt);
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
        Action verify, Action<Exception> connectionFailure, CancellationToken token)
    {
        try { return source.CreateGuardedUiClick(progress); }
        catch (WebSocketException error) when (error.InnerException is HttpRequestException
            { HttpRequestError: HttpRequestError.ConnectionError, InnerException: SocketException })
        {
            connectionFailure(error);
            token.ThrowIfCancellationRequested();
            verify();
            token.ThrowIfCancellationRequested();
            return source.CreateGuardedUiClick(progress);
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
                click = AcquireClick(source, dispatch.Click, verify, connectionFailure, token);
                token.ThrowIfCancellationRequested();
                // Stage the immutable basis before entering the SDK. Only the
                // guard's separate publication establishes a dispatch attempt.
                dispatch.ClickProposal = DecisionReference ?? throw new InvalidOperationException("ExploreProposalMissing");
                return selected is null ? createRecording(click).Start(before, timeout, token) : click.Click(selected, before, token);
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
        var planner = new Script(program?.Proposals.Decisions ?? [clickDecision!], program is null && !hasSuccess);
        var gate = plannerGate = new PlannerGate(run, clock, this, runId, publicObjective, limits, publicCheckpoints);
        return ExploreDriver.ExecuteRunningAsync(run, gate, planner, this, new Work(this, run.Limits.WaitTimeout),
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
            if (completed is { } accepted) record(accepted);
        }
    }

    private sealed class Work(ScriptedUiExplore owner, TimeSpan timeout) : IExploreWork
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
                    if (owner.program is not null) owner.CloseClick();
                }
            }, token));
        }

        private async Task<ExploreReceipt> ClickAsync(JsonObject decision, IExploreCalls calls, CancellationToken token)
        {
            var evidence = new ClickEvidence(owner.record);
            confirm = evidence.Confirm;
            var selected = owner.program is null ? null : decision["action"]!["selector"]!["id"]!["value"]!.GetValue<string>();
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
                if (receipt.State != GuaRemoteDispatchState.Enqueued)
                {
                    owner.click!.Dispose();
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

    public bool InputsNeutral => true; // Only instantaneous clicks/presses. No owner may acquire a hold.
    public bool RequiresResynchronization => Volatile.Read(ref released) != 0 || latest is null ||
        program is not null && latest.Observation["reads"]!.AsArray().Any(r => r!["status"]!.GetValue<string>() is "stale" or "gap");
    private bool Finish(JsonObject proposal) => proposal["kind"]?.GetValue<string>() == "finish";
    public bool CheckPermissions(JsonObject proposal) => program is null ? Finish(proposal) || JsonNode.DeepEquals(proposal, clickDecision)
        : Permitted(program, proposal);
    public bool CheckDefinitions(JsonObject proposal) => program is null ? CheckPermissions(proposal) : DefinitionsCurrent(proposal, latest!);
    public bool CheckClock(JsonObject proposal) => proposal["mode"]?.GetValue<string>() != "timed";
    public bool CheckInputBoundary(JsonObject proposal) => CheckPermissions(proposal);
    public bool CheckContext(JsonObject proposal, ProjectedPlannerState basis)
        => program is null ? ContextCurrent(latest, basis, Finish(proposal) ? null : click?.Receipt)
            : RelevantContextCurrent(proposal, basis);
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
        var expected = PublicReads(guard.NodeId);
        return basis.PublicReads.Length == expected.Length &&
            expected.Select((read, index) => JsonNode.DeepEquals(read, basis.PublicReads[index])).All(match => match) &&
            TargetAvailable(latest, expected);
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
    public bool CheckTargets(JsonObject proposal, ProjectedPlannerState basis) => program is null
        ? Finish(proposal) || TargetAvailable(latest, reads)
        : proposal["action"]?["kind"]?.GetValue<string>() != "ui" ||
          TargetReady(proposal, basis) && TargetReady(proposal, latest!);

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
