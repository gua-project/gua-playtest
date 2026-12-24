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
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>Shared Runner authority for explicitly approved Player clicks. A Planner
/// proposes a Decision. Only the gate and the guarded host can authorize its effect.</summary>
internal sealed class PlayerUiExplore : IExploreObservationFeed, IPlannerAuthority, IPreparationPlannerCheck,
    IPlanner<PlannerInputDocument, PlannerReply>
{
    internal sealed record ProposalReference(string RunId, string DecisionRequestId, string BasedOnObservationId);
    private readonly Func<BridgeObservations> createPublicSource;
    private BridgeObservations? activeRead;
    private readonly Func<GuaObservationConnection> judgement;
    private IRunObservationFeed? monitored;
    private IRunObservationFeed Feed => monitored ?? throw new InvalidOperationException("ExploreNotRunning");
    private readonly IClock clock;
    private readonly int maxNodes, maxBytes;
    private readonly Action verify;
    private readonly Action<Exception> connectionFailure;
    private readonly Action<GuardedUiReceipt> record;
    private readonly Func<GuardedUiClick, GuardedClickRecording> createRecording;
    private readonly Action<string, UiSnapshotReads> recordPublic;
    private readonly JsonObject[] reads;
    private readonly Dictionary<string, JsonObject> clicks;
    internal LivePlannerAdapter? Live { get; }
    private bool objectiveOnly;
    private GuardedUiClick? click;
    private volatile bool settling;
    private ProjectedPlannerState? latest;
    private long sequence;
    private int released;
    private readonly object resources = new();
    private readonly object releaseGate = new();
    private Task<bool>? releaseTask;
    internal ProposalReference? DecisionReference { get; private set; }
    internal long Requests { get; private set; }
    internal long PollsStarted { get; private set; }
    internal long PollsCompleted { get; private set; }

    internal PlayerUiExplore(Uri endpoint, Func<GuaObservationConnection> judgement, IClock clock,
        string[] targets, int maxNodes, int maxBytes, TimeSpan timeout, Action verify, Action<Exception> connectionFailure,
        Action<GuardedUiReceipt> record, Func<GuardedUiClick, GuardedClickRecording> createRecording,
        Action<string, UiSnapshotReads> recordPublic, LivePlanner? live = null)
    {
        this.judgement = judgement; this.clock = clock; this.maxBytes = maxBytes; this.maxNodes = maxNodes;
        this.verify = verify; this.record = record; this.createRecording = createRecording;
        this.connectionFailure = connectionFailure;
        this.recordPublic = recordPublic;
        createPublicSource = () => new(endpoint.AbsoluteUri, GuaObservationProfile.Player, timeout, maxNodes, maxBytes);
        reads = targets.SelectMany(PublicReads).ToArray();
        clicks = targets.ToDictionary(target => target, target => new JsonObject
        {
            ["kind"] = "execute", ["mode"] = "single", ["action"] = new JsonObject
            { ["kind"] = "ui", ["selector"] = new JsonObject { ["id"] = new JsonObject { ["value"] = target } }, ["operation"] = "click" }
        }, StringComparer.Ordinal);
        if (live is not null) Live = new(live, targets, createPublicSource, verify, timeout, clock);
    }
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
            latest = CapturePublic();
            Live?.Capture(latest.Observation, token);
            token.ThrowIfCancellationRequested(); return true;
        }
    }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default));

    private ProjectedPlannerState CapturePublic()
    {
        lock (resources)
        {
            if (Volatile.Read(ref released) != 0) throw new InvalidOperationException("ExplorePublicSourceClosed");
            using var source = createPublicSource(); Volatile.Write(ref activeRead, source);
            try { return CapturePublic(source); }
            finally { Volatile.Write(ref activeRead, null); }
        }
    }
    private ProjectedPlannerState CapturePublic(BridgeObservations publicSource)
    {
        verify();
        // Values belong to one immutable native tree bracketed by actual
        // source/profile/epoch checks, rather than separate per-field RPCs.
        var snapshot = publicSource.ReadUiSnapshot(reads);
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
            definitions["actions"]!.AsArray().Any(a => a!["agentExposure"]?.GetValue<string>() == "private"))
            throw new InvalidOperationException("ExplorePublicDefinitionsChanged");
        var id = "public-" + Interlocked.Increment(ref sequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var observation = ProjectPublic(id, snapshot, reads);
        verify();
        recordPublic(id, snapshot);
        return new(id, observation, definitions, reads.Select(x => (JsonObject)x.DeepClone()).ToArray(), []);
    }

    internal static JsonObject ProjectPublic(string id, UiSnapshotReads snapshot, JsonObject[] reads)
    {
        var identity = snapshot.Identity;
        var captured = snapshot.Collections;
        if (identity.Profile != "Player" || reads.Length == 0 || captured.Count != reads.Length)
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
            ["observationId"] = id, ["observedAt"] = captured[0].ObservedAt.ToString("O"), ["profile"] = "Player",
            ["sources"] = new JsonArray(new JsonObject { ["source"] = "ui", ["sourceId"] = identity.SourceId,
                ["sessionEpoch"] = identity.SessionEpoch, ["revision"] = identity.Revision, ["frameSequence"] = identity.FrameSequence }),
            ["complete"] = publicReads.All(x => x!["status"]!.GetValue<string>() == "available"), ["reads"] = publicReads
        };
    }

    public async ValueTask<ExploreObservation> CaptureAsync(CancellationToken token)
    {
        var projection = await Task.Factory.StartNew(() =>
        {
            // An obsolete capture token is not permission to destroy this Run's
            // public connection. SDK calls are finite; the owner joins before reuse.
            token.ThrowIfCancellationRequested();
            // The guarded channel may still be inside a synchronous send or poll.
            // Do not acquire its lock to decide whether to capture public state.
            var value = settling ? StaleWhileSettling(latest!) : CapturePublic();
            token.ThrowIfCancellationRequested(); return value;
        }, token, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        var observation = await Feed.CaptureAsync(token).ConfigureAwait(false);
        latest = projection;
        return Frame(observation, projection);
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

    private GuardedUiReceipt Start(string target, Action before, TimeSpan timeout, CancellationToken token)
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
                if (Live is null) return createRecording(click).Start(before, timeout, token);
                return click.Click(target, () =>
                {
                    before();
                    if (!Live.BeginDispatch(dispatch.ClickProposal.DecisionRequestId))
                        throw new RunFailureException(new(RunReason.PlannerConnectionFailure, RunPhase.Execution, RunOrigin.Planner));
                }, token);
            }
            finally { Volatile.Write(ref activeRead, null); }
        }
    }
    public ValueTask WaitForChangeAsync(CancellationToken token) => Feed.WaitForChangeAsync(token);
    private static ExploreObservation Frame(RunObservation observation, ProjectedPlannerState projection)
        => new(observation, projection, new(observation.CapturedAt,
            new Dictionary<string, Runner.Conditions.ConditionObservationUnit>(), new Dictionary<string, Runner.Conditions.ConditionLeafObservation>()));

    internal ValueTask<bool> ExecuteAsync(RunSession run, PreparedHost prepared, ResourceLimits limits,
        string runId, string publicObjective, PlannerCheckpoint[]? publicCheckpoints,
        ProgressDefinitions progress, bool hasSuccess, OwnedCleanup cleanup, CancellationToken caller)
    {
        monitored = prepared.Feed;
        objectiveOnly = !hasSuccess;
        Live?.Start(run.RunningOrigin!.Value);
        var gate = new PlannerGate(run, clock, this, runId, publicObjective, limits, publicCheckpoints);
        return ExploreDriver.ExecuteRunningAsync(run, gate, this, this, new Work(this, run.Limits.WaitTimeout),
            progress, limits, Frame(prepared.Boundary.InitialObservation, latest!),
            _ => ValueTask.FromResult(true), cleanup, caller);
    }

    public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Requests++;
        DecisionReference = new(input.RunId, input.DecisionRequestId, input.BasedOnObservationId);
        if (Live is not null) return Live.DecideAsync(input, token);
        // The offline script has one proposal. A rejection never restarts it.
        var finished = objectiveOnly && click?.Receipt is { State: GuaRemoteDispatchState.Completed, Succeeded: true };
        var next = Requests == 1 ? (JsonObject)clicks.Values.Single().DeepClone() :
            new JsonObject { ["kind"] = "finish", ["report"] = finished ? "goalClaimed" : "cannotProceed" };
        return ValueTask.FromResult(new PlannerReply(PlannerReplyStatus.Completed, Encoding.UTF8.GetBytes(
            ContractJson.Serialize(new PlannerDecisionDocument(input.RunId, input.DecisionRequestId, input.BasedOnObservationId, next)))));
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
        private readonly ClickEvidence evidence = new(owner.Record);
        public void OnExecutionConfirmed() => evidence.Confirm();

        public ValueTask<ExploreReceipt> ExecuteAsync(JsonObject decision, IExploreCalls calls, CancellationToken token) => new(Task.Run(async () =>
        {
            var target = owner.Target(decision) ?? throw new InvalidOperationException("ExploreWorkUnsupported");
            var receipt = await calls.SendGuardedAsync(0, owner.judgement().Dispatch.Click.Published, before =>
            {
                owner.verify();
                owner.settling = true;
                var result = owner.Start(target, before, timeout, token); evidence.Receive(result);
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
            lock (owner.resources)
            {
                if (owner.Live is not null || owner.PollsStarted != 0) owner.click!.Dispose();
                if (owner.Live is not null) owner.click = null;
                owner.settling = false;
            }
            return new ExploreReceipt(receipt.State switch
            {
                GuaRemoteDispatchState.Completed when receipt.Succeeded == true => ExploreWorkStatus.Completed,
                GuaRemoteDispatchState.Uncertain => ExploreWorkStatus.Unconfirmed,
                _ => receipt.DispatchBegan ? ExploreWorkStatus.Failed : ExploreWorkStatus.NotSent
            }, true);
        }, token));
    }

    private void Record(GuardedUiReceipt receipt)
    {
        if (DecisionReference is { } proposal) Live?.Record(proposal.DecisionRequestId, receipt);
        record(receipt);
    }

    private string? Target(JsonObject proposal) =>
        clicks.FirstOrDefault(pair => JsonNode.DeepEquals(pair.Value, proposal)).Key;

    public bool InputsNeutral => true; // Only a UI click is admitted; no held input is supported/acquired.
    public bool RequiresResynchronization => Volatile.Read(ref released) != 0 || latest is null;
    private bool Finish(JsonObject proposal) => Live is null && proposal["kind"]?.GetValue<string>() == "finish";
    public bool CheckPermissions(JsonObject proposal) => Finish(proposal) || Target(proposal) is not null;
    public bool CheckDefinitions(JsonObject proposal) => CheckPermissions(proposal);
    public bool CheckClock(JsonObject proposal) => CheckPermissions(proposal); // Immediate single UI only, no timing claim.
    public bool CheckInputBoundary(JsonObject proposal) => CheckPermissions(proposal);
    public bool CheckContext(JsonObject proposal, ProjectedPlannerState basis)
    {
        var guard = Finish(proposal) ? null : click?.Receipt;
        if (!ContextCurrent(latest, basis, guard)) return false;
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
    public bool CheckTargets(JsonObject proposal, ProjectedPlannerState basis) => Finish(proposal) ||
        (Live is null ? TargetAvailable(latest, reads) : Target(proposal) is { } id &&
            LivePlannerAdapter.Available(basis.Observation, id) && LivePlannerAdapter.Available(latest?.Observation, id));

    public ValueTask<bool> ReleaseAsync(CancellationToken token)
    {
        Interlocked.Exchange(ref released, 1); Volatile.Read(ref activeRead)?.Interrupt();
        lock (releaseGate)
            return new(releaseTask ??= Task.Factory.StartNew(() =>
            {
                lock (resources) { click?.Dispose(); return true; }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
    }
}
