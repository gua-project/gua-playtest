using System.Text;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.TestFixtures;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class PlannerGateTests
{
    private sealed class Clock : IClock
    {
        private readonly List<(TimeSpan Due, TaskCompletionSource Completion)> timers = [];
        private TimeSpan elapsed;
        public bool ThrowReads;
        public TimeSpan Elapsed { get => ThrowReads ? throw new IOException("PRIVATE_CLOCK_FAILURE") : elapsed; set => elapsed = value; }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            cancellationToken.Register(() => completion.TrySetCanceled(cancellationToken));
            timers.Add((Elapsed + duration, completion)); return new(completion.Task);
        }
        public void At(TimeSpan time)
        {
            Elapsed = time;
            foreach (var timer in timers.Where(x => x.Due <= time).ToArray()) timer.Completion.TrySetResult();
        }
    }
    private sealed class Authority : IPlannerAuthority
    {
        public bool InputsNeutral { get; set; } = true;
        public bool RequiresResynchronization { get; set; }
        public bool Permission = true, Definition = true, Context = true, Target = true, Timing = true, Boundary = true;
        public bool Mutate;
        public Action? BeforePermissionCheck;
        public bool CheckPermissions(JsonObject proposal) { BeforePermissionCheck?.Invoke(); if (Mutate) proposal["kind"] = "finish"; return Permission; }
        public bool CheckDefinitions(JsonObject proposal) => Definition;
        public bool CheckContext(JsonObject proposal, ProjectedPlannerState basis) => Context;
        public bool CheckTargets(JsonObject proposal, ProjectedPlannerState basis) => Target;
        public bool CheckClock(JsonObject proposal) => Timing;
        public bool CheckInputBoundary(JsonObject proposal) => Boundary;
    }
    private sealed class Setup
    {
        public Clock Clock = new();
        public Authority Authority = new();
        public RunSession Run;
        public PlannerGate Gate;
        public Setup(long actions = 5, long decisions = 5, IClock? gateClock = null,
            string publicObjective = "Buy through the exposed control", PlannerCheckpoint[]? publicCheckpoints = null,
            int maxEvidence = 1024, int maxObservationBytes = 100000)
        {
            var limits = new RunLimits(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), actions, decisions, 2, maxEvidence);
            Run = new(limits, Clock, Clock); Run.BeginPreparation(); Run.BeginRunning();
            var projection = new ResourceLimits(5000, actions, decisions, 1000, 1000, 1000, 2000, 1000, 0,
                1000, maxObservationBytes, 100, 1024, 12, 4, 2, 100000, 1024, 1024, 100000);
            Gate = new(Run, gateClock ?? Clock, Authority, "run-1", publicObjective, projection, publicCheckpoints);
        }
        public PlannerRequest Begin() => Gate.Begin(State())!;
    }
    private static JsonObject Read() => JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"public"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}""")!.AsObject();
    private static ProjectedPlannerState State(string status = "available")
    {
        var observationRead = new JsonObject { ["read"] = Read(), ["status"] = status };
        if (status == "available") observationRead["value"] = new JsonObject { ["type"] = "bool", ["value"] = true };
        var observation = new JsonObject
        {
            ["observationId"] = "observation-1", ["observedAt"] = "2026-10-06T13:00:00Z", ["profile"] = "Player",
            ["sources"] = new JsonArray(new JsonObject { ["source"] = "ui", ["sourceId"] = "source-1", ["sessionEpoch"] = 1, ["revision"] = 1, ["frameSequence"] = 1 }),
            ["complete"] = status is "available" or "unavailable", ["reads"] = new JsonArray(observationRead)
        };
        return new("observation-1", observation,
            JsonNode.Parse("""{"schemaVersion":1,"sessionEpoch":1,"revision":1,"context":"fixture","actions":[]}""")!.AsObject(), [Read()], []);
    }
    private static JsonObject Single() => JsonNode.Parse("""{"kind":"execute","mode":"single","action":{"kind":"semantic","actionId":"purchase","operation":"press"}}""")!.AsObject();
    private static JsonObject Timed(int count = 2)
    {
        var inputs = new JsonArray();
        for (var i = 0; i < count; i++) inputs.Add(new JsonObject { ["offsetMilliseconds"] = i, ["kind"] = 1, ["operation"] = i == 0 ? 1 : 3, ["target"] = "purchase" });
        return new() { ["kind"] = "execute", ["mode"] = "timed", ["segment"] = new JsonObject
        { ["schemaVersion"] = 1, ["durationMilliseconds"] = 100, ["maxLatenessMilliseconds"] = 0, ["executionTimeoutMilliseconds"] = 1000, ["cleanupTimeoutMilliseconds"] = 1000, ["inputs"] = inputs } };
    }
    private static byte[] Response(PlannerRequest request, JsonObject decision, string runId = "run-1", string observationId = "observation-1")
        => Encoding.UTF8.GetBytes(ContractJson.Serialize(new PlannerDecisionDocument(runId, request.DecisionRequestId, observationId, decision)));

    internal static PlannerInputDocument ProjectLabels(params PlannerCheckpoint[] labels)
        => new Setup(publicCheckpoints: labels).Begin().CopyInput();

    [Fact]
    public void OriginalObservationBytesAreBoundedBeforeIntegerNormalizationAndBudgetConsumption()
    {
        var state = State();
        var max = Encoding.UTF8.GetByteCount(state.Observation.ToJsonString());
        var setup = new Setup(maxObservationBytes: max);
        state.Observation["sources"]![0]!["revision"] = JsonNode.Parse("1.0000");
        Assert.Equal(max + 5, Encoding.UTF8.GetByteCount(state.Observation.ToJsonString()));
        var error = Assert.Throws<ArgumentException>(() => setup.Gate.Begin(state));
        Assert.Equal("ProjectedPlannerInputInvalid", error.Message);
        Assert.Equal(0, setup.Run.Budget.Snapshot.Decisions);
        var accepted = setup.Gate.Begin(State())!;
        Assert.Equal(max, Encoding.UTF8.GetByteCount(accepted.CopyInput().Observation.ToJsonString()));
        Assert.Equal(1, setup.Run.Budget.Snapshot.Decisions);
    }

    [Fact]
    public void ScenarioCheckpointMalformedLabelIsNotReplacedDuringProjection()
    {
        var error = Assert.Throws<ArgumentException>(() => ProjectLabels(new PlannerCheckpoint("label", "\ud800")));
        Assert.Equal("ProjectedPlannerInputInvalid", error.Message);
        Assert.Equal("\uFFFD", Assert.Single(ProjectLabels(new PlannerCheckpoint("label", "\uFFFD")).Checkpoints!).Name);
    }

    [Fact]
    public void ScenarioCheckpointEmptyProjectionOmitsTheOptionalWireField()
    {
        var input = ProjectLabels();
        Assert.Null(input.Checkpoints);
        Assert.DoesNotContain("checkpoints", ContractJson.Serialize(input));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScenarioCheckpointVisibilityDoesNotPublishReviewScoringOrFeedback(bool share)
    {
        var condition = JsonNode.Parse("""
            {"kind":"assertion","read":{"target":{"source":"world"},"region":"property","name":"PRIVATE_READ",
            "valueType":{"type":"string"}},"quantifier":"one","operator":"equals","expected":{"type":"string","value":"PRIVATE_EXPECTED"}}
            """)!.AsObject();
        var scenario = new ScenarioDocument("scenario", "v1", "PRIVATE_SCENARIO",
            new("Explore", condition, null) { Name = "PRIVATE_GOAL", Description = "PRIVATE_EXPLANATION" },
            new(5000, 5, null), null)
        {
            Description = "PRIVATE_DESCRIPTION",
            Checkpoints = [
                new("c", "Chest C", condition, "PRIVATE_C", ExposeToPlanner: share),
                new("PRIVATE_ID", "PRIVATE_NAME", condition, UseForStagnation: true),
                new("a", "Chest A", condition, "PRIVATE_A", ExposeToPlanner: share, UseForStagnation: true)
            ]
        };
        var labels = scenario.GetPlannerCheckpoints();
        var setup = new Setup(publicObjective: scenario.Goal.Objective, publicCheckpoints: labels);
        if (share) labels![0] = new("PRIVATE_REPLACEMENT", "PRIVATE_REPLACEMENT");
        scenario.Checkpoints[0] = scenario.Checkpoints[1];
        var first = setup.Begin();
        var copy = first.CopyInput();
        Assert.Empty(copy.Feedback);
        if (share) copy.Checkpoints![0] = new("PRIVATE_MUTATION", "PRIVATE_MUTATION");
        var proposal = new JsonObject { ["kind"] = "wait", ["condition"] = condition.DeepClone(), ["timeoutMilliseconds"] = 100 };
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, setup.Gate.Adopt(first, Response(first, proposal)).Code);
        var second = setup.Begin().CopyInput();
        Assert.Equal("PermissionDenied", Assert.Single(second.Feedback)["code"]!.GetValue<string>());
        foreach (var input in new[] { first.CopyInput(), second })
        {
            var wire = ContractJson.Serialize(input);
            Assert.Equal("Explore", input.Objective);
            Assert.DoesNotContain("PRIVATE", wire);
            Assert.DoesNotContain("description", wire);
            if (share) Assert.Equal([new PlannerCheckpoint("c", "Chest C"), new PlannerCheckpoint("a", "Chest A")], input.Checkpoints!);
            else Assert.DoesNotContain("checkpoints", wire);
        }
    }

    [Theory]
    [InlineData("clock", "1.000000000000000000000000000001", false)]
    [InlineData("clock", "0.0", true)]
    [InlineData("semanticValueType", "1.000000000000000000000000000001", false)]
    [InlineData("semanticValueType", "1e0", true)]
    [InlineData("semanticValueType", "1.0", true)]
    [InlineData("semanticValueType", "null", true)]
    [InlineData("durationMilliseconds", "100e0", true)]
    [InlineData("durationMilliseconds", "100.000000000000000000000000000001", false)]
    [InlineData("wait", "100.000000000000000000000000000001", false)]
    [InlineData("wait", "100e0", true)]
    public void NumericTimingInAResponseCannotEscapeValidationOrRunAsAHostFault(string field, string number, bool approved)
    {
        var setup = new Setup();
        var request = setup.Begin();
        var decision = field == "wait" ? new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = JsonNode.Parse(number) } : Timed();
        if (field == "semanticValueType") decision["segment"]!["inputs"]![0]![field] = JsonNode.Parse(number);
        else if (field != "wait") decision["segment"]![field] = JsonNode.Parse(number);
        var bytes = Response(request, decision);
        Assert.Equal(approved ? PlannerFeedbackCode.Approved : PlannerFeedbackCode.OutputInvalid, setup.Gate.Adopt(request, bytes).Code);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, setup.Gate.Adopt(request, bytes).Code);
        Assert.Empty(setup.Run.Exceptions);
        Assert.Null(setup.Run.Primary);
        Assert.Equal(0, setup.Run.Budget.Snapshot.Actions);
        if (!approved) Assert.Equal(0, setup.Run.Budget.Snapshot.ReservedActions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WholeRealtimeSegmentMustStillFitBeforeTheFirstDispatch(bool timeLostAfterApproval)
    {
        var test = TestFixtures.TemporalGolden.Case("segment-budget");
        var s = new Setup();
        var remaining = TimeSpan.FromMilliseconds(test["remainingMilliseconds"]!.GetValue<int>());
        var decision = Timed(3);
        decision["segment"]!["durationMilliseconds"] = test["segmentMilliseconds"]!.GetValue<long>();
        s.Clock.At(s.Run.Limits.MaxDuration - TimeSpan.FromMilliseconds(100));
        var request = s.Begin();
        if (!timeLostAfterApproval) s.Authority.BeforePermissionCheck = () => s.Clock.At(s.Run.Limits.MaxDuration - remaining);
        var adopted = s.Gate.Adopt(request, Response(request, decision));
        if (timeLostAfterApproval)
        {
            var approval = Assert.IsType<ApprovedDecision>(adopted.Approved);
            s.Authority.BeforePermissionCheck = () => s.Clock.At(s.Run.Limits.MaxDuration - remaining);
            Assert.Equal(PlannerFeedbackCode.BudgetDenied, approval.BeginDispatch(0));
            Assert.All(approval.Deliveries, state => Assert.Equal(DeliveryState.NotSent, state));
        }
        else
        {
            Assert.Equal(PlannerFeedbackCode.BudgetDenied, adopted.Code);
            Assert.Null(adopted.Approved);
            Assert.Equal(0, s.Run.Budget.Snapshot.ActionDecisions);
        }
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
        Assert.Equal(1, s.Run.Budget.Snapshot.Decisions);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ProposedExecutionTimeoutHasAnExclusiveRealDeadlineEvenOnSimulationTime(int clock)
    {
        var s = new Setup();
        var proposal = Timed(); var request = s.Begin();
        proposal["segment"]!["clock"] = clock;
        proposal["segment"]!["executionTimeoutMilliseconds"] = 100;
        Assert.Equal(PlannerFeedbackCode.BudgetDenied, s.Gate.Adopt(request, Response(request, proposal)).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
        request = s.Begin(); proposal["segment"]!["executionTimeoutMilliseconds"] = 101;
        var approved = Assert.IsType<ApprovedDecision>(s.Gate.Adopt(request, Response(request, proposal)).Approved);
        Assert.Equal(TimeSpan.FromMilliseconds(101), approved.ResultDeadline);
        s.Clock.At(approved.ResultDeadline);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, approved.BeginDispatch(0));
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void SegmentCountsOnlyTheUnelapsedSuffixAndDoesNotReapplyItAtRelease()
    {
        var s = new Setup();
        var proposal = Timed();
        proposal["segment"]!["inputs"]![0]!["offsetMilliseconds"] = 80;
        proposal["segment"]!["inputs"]![1]!["offsetMilliseconds"] = 100;
        s.Clock.At(TimeSpan.FromMilliseconds(4899));
        var request = s.Begin();
        var decision = Assert.IsType<ApprovedDecision>(s.Gate.Adopt(request, Response(request, proposal)).Approved);
        s.Clock.At(TimeSpan.FromMilliseconds(4979));
        Assert.Equal(PlannerFeedbackCode.Approved, decision.BeginDispatch(0)); decision.ConfirmSent(0);
        s.Clock.At(TimeSpan.FromMilliseconds(4999));
        Assert.Equal(PlannerFeedbackCode.Approved, decision.BeginDispatch(1)); decision.ConfirmSent(1);
        Assert.True(decision.ConfirmResult());
        Assert.Equal(PlannerFeedbackCode.Confirmed, decision.Complete());
        Assert.Equal(new BudgetSnapshot(2, 0, 1, 1, 0), s.Run.Budget.Snapshot);
    }

    [Fact]
    public void AnUnguardedSendCannotBeConfirmedAfterTheFact()
    {
        var s = new Setup(); var request = s.Begin();
        var approved = s.Gate.Adopt(request, Response(request, Single())).Approved!;
        approved.RecordUnconfirmedSend(0);
        Assert.Equal([DeliveryState.Uncertain], approved.Deliveries);
        Assert.False(approved.ConfirmResult());
        Assert.Equal(PlannerFeedbackCode.SentUnconfirmed, approved.Complete());
        Assert.Null(s.Gate.Begin(State()));
        Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Evaluate()!.Cause.Reason);
    }

    [Fact]
    public void OneRequestAndDuplicateResponseCannotDispatchTwice()
    {
        var s = new Setup(); var request = s.Begin();
        Assert.Null(s.Gate.Begin(State()));
        var bytes = Response(request, Single());
        var approved = s.Gate.Adopt(request, bytes).Approved!;
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(request, bytes).Code);
        Assert.Equal(PlannerFeedbackCode.Approved, approved.BeginDispatch(0));
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, approved.BeginDispatch(0));
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        approved.ConfirmSent(0); Assert.True(approved.ConfirmResult());
        Assert.Equal(PlannerFeedbackCode.Confirmed, approved.Complete());
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("owner")]
    [InlineData("shell")]
    [InlineData("url")]
    [InlineData("file")]
    [InlineData("clock")]
    [InlineData("profile")]
    public void UnknownControlFieldsAreUnsentAndFiniteRetryIsFresh(string field)
    {
        var s = new Setup(decisions: 2); var request = s.Begin(); var proposal = Single();
        proposal["action"]![field] = "PRIVATE_MARKER";
        Assert.Equal(PlannerFeedbackCode.OutputInvalid, s.Gate.Adopt(request, Response(request, proposal)).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        var retry = s.Begin(); Assert.NotNull(retry); Assert.NotEqual(request.DecisionRequestId, retry.DecisionRequestId);
        var input = retry.CopyInput(); Assert.Equal("OutputInvalid", input.Feedback.Single()["code"]!.GetValue<string>());
        Assert.DoesNotContain("PRIVATE_MARKER", ContractJson.Serialize(input));
        Assert.NotNull(s.Gate.Adopt(retry, Response(retry, Single())).Approved); // final decision can approve
    }

    [Theory]
    [InlineData("finish-and-action")]
    [InlineData("wait-and-observe")]
    [InlineData("open-segment")]
    [InlineData("unbounded-wait")]
    [InlineData("internal-command")]
    [InlineData("replace-profile")]
    public void MultipleKindsAndUnboundedOrPrivilegedCommandsConsumeOnlyOneDecision(string kind)
    {
        var s = new Setup(); var request = s.Begin();
        var proposal = kind switch
        {
            "finish-and-action" => Single(),
            "wait-and-observe" => new JsonObject { ["kind"] = "observe", ["reads"] = new JsonArray(Read()), ["durationMilliseconds"] = 1 },
            "open-segment" => Timed(),
            "unbounded-wait" => new JsonObject { ["kind"] = "wait" },
            "internal-command" => new JsonObject { ["kind"] = "reset" },
            _ => new JsonObject { ["kind"] = "finish", ["report"] = "goalClaimed", ["profile"] = "Debug" }
        };
        if (kind == "finish-and-action") proposal["report"] = "goalClaimed";
        if (kind == "open-segment") proposal["segment"]!.AsObject().Remove("durationMilliseconds");
        var rejected = s.Gate.Adopt(request, Response(request, proposal));
        Assert.Equal(PlannerFeedbackCode.OutputInvalid, rejected.Code);
        Assert.True(rejected.RetryAllowed);
        Assert.Null(rejected.Approved);
        Assert.Equal(new BudgetSnapshot(0, 0, 1, 0, 0), s.Run.Budget.Snapshot);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(request, Response(request, Single())).Code);
    }

    [Theory]
    [InlineData("run-other", "observation-1")]
    [InlineData("run-1", "observation-other")]
    public void CorrelationMismatchConsumesTheRequest(string runId, string observationId)
    {
        var s = new Setup(); var request = s.Begin();
        Assert.Equal(PlannerFeedbackCode.CorrelationMismatch, s.Gate.Adopt(request, Response(request, Single(), runId, observationId)).Code);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(request, Response(request, Single())).Code);
    }

    [Theory]
    [InlineData("{\"kind\":")]
    [InlineData("{\"kind\":\"plannerDecision\",\"kind\":\"plannerDecision\"}")]
    [InlineData("[]")]
    public void PartialMalformedAndDuplicateKeysDoNotExecute(string json)
    {
        var s = new Setup(); var request = s.Begin();
        Assert.Equal(PlannerFeedbackCode.OutputInvalid, s.Gate.Adopt(request, Encoding.UTF8.GetBytes(json)).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Theory]
    [InlineData(0, PlannerFeedbackCode.PermissionDenied)]
    [InlineData(1, PlannerFeedbackCode.DefinitionChanged)]
    [InlineData(2, PlannerFeedbackCode.ContextChanged)]
    [InlineData(3, PlannerFeedbackCode.TargetInvalid)]
    [InlineData(4, PlannerFeedbackCode.ClockUnsupported)]
    [InlineData(5, PlannerFeedbackCode.InputBoundaryInvalid)]
    public void CurrentChecksAreIndependentAndRepeatedAtDispatch(int check, PlannerFeedbackCode expected)
    {
        var s = new Setup(); var request = s.Begin();
        var approved = s.Gate.Adopt(request, Response(request, Timed())).Approved!;
        switch (check) { case 0: s.Authority.Permission = false; break; case 1: s.Authority.Definition = false; break;
            case 2: s.Authority.Context = false; break; case 3: s.Authority.Target = false; break; case 4: s.Authority.Timing = false; break; case 5: s.Authority.Boundary = false; break; }
        Assert.Equal(expected, approved.BeginDispatch(0));
        Assert.All(approved.Deliveries, x => Assert.Equal(DeliveryState.NotSent, x));
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void EntireSegmentReservesAtomicallyAndRechecksAfterPartialExecution()
    {
        var tooSmall = new Setup(actions: 1); var r = tooSmall.Begin();
        Assert.Equal(PlannerFeedbackCode.BudgetDenied, tooSmall.Gate.Adopt(r, Response(r, Timed())).Code);
        Assert.Equal(0, tooSmall.Run.Budget.Snapshot.ReservedActions);
        var s = new Setup(); var request = s.Begin(); var approved = s.Gate.Adopt(request, Response(request, Timed())).Approved!;
        Assert.Equal(2, s.Run.Budget.Snapshot.ReservedActions);
        Assert.Equal(PlannerFeedbackCode.Approved, approved.BeginDispatch(0)); approved.ConfirmSent(0);
        s.Authority.Target = false;
        Assert.Equal(PlannerFeedbackCode.TargetInvalid, approved.BeginDispatch(1));
        Assert.Equal(PlannerFeedbackCode.PartialExecution, approved.Complete());
        Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Evaluate()!.Cause.Reason);
        Assert.Null(s.Gate.Begin(State()));
    }

    [Fact]
    public void MissingResultStopsWithoutAutomaticPurchaseRetry()
    {
        var s = new Setup(); var request = s.Begin(); var approved = s.Gate.Adopt(request, Response(request, Single())).Approved!;
        approved.BeginDispatch(0);
        Assert.Equal(PlannerFeedbackCode.SentUnconfirmed, approved.Complete());
        Assert.Null(s.Gate.Begin(State())); // even before pending host evidence is arbitrated
        Assert.Equal(RunOrigin.Host, s.Run.Evaluate()!.Cause.Origin);
        Assert.Null(s.Gate.Begin(State()));
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void FirstDispatchRequiresFreshNeutralityEvenAfterAdoption()
    {
        var s = new Setup();
        var request = s.Begin();
        var approved = s.Gate.Adopt(request, Response(request, Timed())).Approved!;
        s.Authority.InputsNeutral = false;
        Assert.Equal(PlannerFeedbackCode.InputsNotNeutral, approved.BeginDispatch(0));
        Assert.Equal(PlannerFeedbackCode.NotSent, approved.Complete());
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
    }

    [Theory]
    [InlineData("private")]
    [InlineData("duplicate")]
    [InlineData("epoch")]
    [InlineData("profile")]
    public void InvalidPublicCatalogCannotReachThePlanner(string invalid)
    {
        var s = new Setup();
        var state = State();
        var definition = JsonNode.Parse("""
            {"id":"jump","description":"Jump","valueType":"button","active":true,
             "holdable":false,"bindings":[],"risk":"safe","requiresConfirmation":false}
            """)!.AsObject();
        var actions = state.ActionDefinitions["actions"]!.AsArray();
        actions.Add(definition);
        if (invalid == "private") definition["agentExposure"] = "private";
        if (invalid == "duplicate") actions.Add(definition.DeepClone());
        if (invalid == "epoch") state.ActionDefinitions["sessionEpoch"] = 2;
        if (invalid == "profile") state.Observation["profile"] = "Debug";
        Assert.Throws<ArgumentException>(() => s.Gate.Begin(state));
        Assert.Equal(0, s.Run.Budget.Snapshot.Decisions);
    }

    [Fact]
    public void AListedWaitStillRequiresAllItsNestedReadsToBePublic()
    {
        var s = new Setup();
        var hidden = Read(); hidden["field"] = "enabled";
        var condition = new JsonObject
        {
            ["kind"] = "any", ["conditions"] = new JsonArray(new JsonObject
            {
                ["kind"] = "assertion", ["read"] = hidden, ["quantifier"] = "one",
                ["operator"] = "equals", ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true }
            })
        };
        var request = s.Gate.Begin(State() with { PublicWaitConditions = [condition] })!;
        var decision = new JsonObject { ["kind"] = "wait", ["condition"] = condition, ["timeoutMilliseconds"] = 100 };
        var refusal = s.Gate.Adopt(request, Response(request, decision));
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, refusal.Code);
        Assert.True(refusal.RetryAllowed);
        Assert.DoesNotContain("enabled", ContractJson.Serialize(s.Begin().CopyInput()));
    }

    [Theory]
    [InlineData("visible")]
    [InlineData("other-selector")]
    [InlineData("other-region")]
    [InlineData("other-type")]
    [InlineData("id")]
    public void TargetWaitRequiresTheExactPublicIdentityRead(string permission)
    {
        var s = new Setup();
        var condition = new JsonObject
        {
            ["kind"] = "any", ["conditions"] = new JsonArray(new JsonObject
            {
                ["kind"] = "targets", ["target"] = Read()["target"]!.DeepClone(), ["operator"] = "exists"
            })
        };
        var allowed = Read();
        allowed["field"] = "id";
        allowed["valueType"]!["type"] = "string";
        if (permission == "other-selector") allowed["target"]!["selector"]!["id"]!["value"] = "other";
        if (permission == "other-region") allowed["region"] = "property";
        if (permission == "other-type") allowed["valueType"]!["type"] = "bool";
        var request = s.Gate.Begin(State() with
        {
            PublicReads = permission == "visible" ? [Read()] : [Read(), allowed],
            PublicWaitConditions = [condition]
        })!;
        var decision = new JsonObject { ["kind"] = "wait", ["condition"] = condition, ["timeoutMilliseconds"] = 100 };
        var result = s.Gate.Adopt(request, Response(request, decision));
        if (permission == "id")
        {
            Assert.Equal(PlannerFeedbackCode.Approved, result.Code);
            Assert.NotNull(result.Approved);
            return;
        }
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, result.Code);
        Assert.Null(result.Approved);
        Assert.True(result.RetryAllowed);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(request, Response(request, decision)).Code);
        var feedback = Assert.Single(s.Begin().CopyInput().Feedback);
        Assert.Equal(2, feedback.Count);
        Assert.Equal("PermissionDenied", feedback["code"]!.GetValue<string>());
        Assert.Equal(request.DecisionRequestId, feedback["relatedDecisionRequestId"]!.GetValue<string>());
    }

    [Fact]
    public void SegmentOwnedInputDoesNotPreventItsApprovedRelease()
    {
        var s = new Setup(); var request = s.Begin(); var approved = s.Gate.Adopt(request, Response(request, Timed())).Approved!;
        approved.BeginDispatch(0); s.Authority.InputsNeutral = false;
        Assert.Equal(PlannerFeedbackCode.Approved, approved.BeginDispatch(1));
        Assert.Null(s.Gate.Begin(State()));
    }

    [Fact]
    public void MutableProjectionAndAdapterCannotRewriteApprovedData()
    {
        var s = new Setup(); var state = State(); var request = s.Gate.Begin(state)!;
        state.Observation["profile"] = "Debug";
        request.CopyInput().Observation["profile"] = "Testing";
        Assert.Equal("Player", request.CopyInput().Observation["profile"]!.GetValue<string>());
        s.Authority.Mutate = true;
        var approved = s.Gate.Adopt(request, Response(request, Single())).Approved!;
        approved.CopyDecision()["kind"] = "finish";
        Assert.Equal("execute", approved.CopyDecision()["kind"]!.GetValue<string>());
    }

    [Fact]
    public void FinishAndWaitDoNotVerifyGoal()
    {
        foreach (var decision in new JsonObject[] { new() { ["kind"] = "finish", ["report"] = "goalClaimed" }, new() { ["kind"] = "wait", ["durationMilliseconds"] = 100 } })
        {
            var s = new Setup(); var request = s.Begin(); var approved = s.Gate.Adopt(request, Response(request, decision)).Approved!;
            Assert.Empty(approved.Deliveries); Assert.False(s.Run.GoalVerified);
            approved.ConfirmResult(); approved.Complete();
            Assert.Equal(ResultStatus.Unverified, s.Run.Evaluate(executionComplete: true)!.Status);
        }
    }

    [Fact]
    public async Task Injected_hidden_wait_is_denied_without_disclosing_the_fault_to_the_script()
    {
        var faults = new FaultHarness([new("inject-hidden-wait", FaultBoundary.BeforePlannerReply, 1)]);
        var planner = new ScriptedPlanner([new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = 10 }]);
        var setup = new Setup();
        var request = setup.Begin();
        var input = request.CopyInput();
        var response = await planner.DecideAsync(input, default);
        var privateRead = Read();
        privateRead["target"]!["selector"]!["id"]!["value"] = "hidden-marker";
        var condition = new JsonObject { ["kind"] = "assertion", ["read"] = privateRead, ["quantifier"] = "one",
            ["operator"] = "equals", ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true } };
        faults.ApplyAt(FaultBoundary.BeforePlannerReply, () =>
        {
            response.Decision.Remove("durationMilliseconds");
            response.Decision["condition"] = condition;
            response.Decision["timeoutMilliseconds"] = 10;
            return response.Decision.ContainsKey("condition");
        });
        faults.RequireAllFired();
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, setup.Gate.Adopt(request, Encoding.UTF8.GetBytes(ContractJson.Serialize(response))).Code);
        Assert.Equal(0, setup.Run.Budget.Snapshot.Actions);
        foreach (var projected in new[] { input, setup.Begin().CopyInput() })
        {
            Assert.DoesNotContain("inject-hidden-wait", ContractJson.Serialize(projected));
            Assert.DoesNotContain("hidden-marker", ContractJson.Serialize(projected));
        }
    }

    [Fact]
    public void NonPublicConditionAndReadAreDeniedWithoutRevealingExistence()
    {
        var s = new Setup(); var r = s.Begin();
        var read = Read(); read["target"]!["selector"]!["id"]!["value"] = "private";
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, s.Gate.Adopt(r, Response(r, new() { ["kind"] = "observe", ["reads"] = new JsonArray(read) })).Code);
        r = s.Begin();
        var condition = new JsonObject { ["kind"] = "assertion", ["read"] = Read(), ["quantifier"] = "one", ["operator"] = "equals", ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true } };
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, s.Gate.Adopt(r, Response(r, new() { ["kind"] = "wait", ["condition"] = condition, ["timeoutMilliseconds"] = 100 })).Code);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("omitted")]
    [InlineData("gap")]
    public void ProjectionPreservesCompletenessAndNoInventedValue(string status)
    {
        var s = new Setup(); var request = s.Gate.Begin(State(status))!;
        var observation = request.CopyInput().Observation;
        Assert.Equal(status, observation["reads"]![0]!["status"]!.GetValue<string>());
        Assert.Null(observation["reads"]![0]!["value"]);
        Assert.Equal(status == "unavailable", observation["complete"]!.GetValue<bool>());
    }

    [Fact]
    public void ARealEmptyCollectionRemainsAvailableAndHasAnExplicitZeroLength()
    {
        var s = new Setup();
        var state = State();
        var inventory = JsonNode.Parse("""{"target":{"source":"world"},"region":"property","name":"inventory","valueType":{"type":"list","elementType":"string"}}""")!.AsObject();
        state.Observation["sources"]![0]!["source"] = "world";
        state.Observation["reads"]![0]!["read"] = inventory.DeepClone();
        state.Observation["reads"]![0]!["value"] = JsonNode.Parse("""{"type":"list","elementType":"string","value":[]}""");
        var input = s.Gate.Begin(state with { PublicReads = [inventory] })!.CopyInput();
        var item = Assert.Single(input.Observation["reads"]!.AsArray())!;
        Assert.True(input.Observation["complete"]!.GetValue<bool>());
        Assert.Equal("available", item["status"]!.GetValue<string>());
        Assert.Empty(item["value"]!["value"]!.AsArray());
    }

    [Fact]
    public void LostBaselineRequiresHostResynchronizationAndNeutralInputs()
    {
        var s = new Setup(); s.Authority.RequiresResynchronization = true;
        Assert.Null(s.Gate.Begin(State("gap"))); Assert.Equal(0, s.Run.Budget.Snapshot.Decisions);
        s.Authority.RequiresResynchronization = false; s.Authority.InputsNeutral = false;
        Assert.Null(s.Gate.Begin(State()));
        s.Authority.InputsNeutral = true; Assert.NotNull(s.Begin());
    }

    [Fact]
    public void CancelledAndLateResponsesHaveNoAuthority()
    {
        var s = new Setup(); var request = s.Begin(); s.Gate.Cancel(request);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(request, Response(request, Single())).Code);
        request = s.Begin(); s.Clock.Elapsed = request.Deadline;
        Assert.Equal(PlannerFeedbackCode.PlannerTimeout, s.Gate.Adopt(request, Response(request, Single())).Code);
        Assert.Equal(RunReason.PlannerTimeout, s.Run.Evaluate()!.Cause.Reason);
    }

    private sealed class Feed : IRunObservationFeed
    {
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token) => new(new RunObservation(TimeSpan.Zero, new([]), new([])));
        public ValueTask WaitForChangeAsync(CancellationToken token) => new(Task.Delay(Timeout.Infinite, token));
    }
    private sealed class BlockedPlanner(List<string> order) : IPlanner<PlannerInputDocument, PlannerReply>
    {
        public TaskCompletionSource<PlannerReply> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
        { token.Register(() => order.Add("cancel-planner")); Started.SetResult(); return new(Completion.Task); }
    }
    [Fact]
    public async Task OnePermitCannotStartTwoBackendTurns()
    {
        var s = new Setup(); var request = s.Begin(); var planner = new BlockedPlanner([]);
        var first = PlannerTurn.AwaitAsync(s.Gate, request, s.Run, s.Clock, s.Clock, new Feed(), planner, _ => new(true));
        await Assert.ThrowsAsync<ArgumentException>(() => PlannerTurn.AwaitAsync(s.Gate, request, s.Run,
            s.Clock, s.Clock, new Feed(), new ImmediatePlanner(new(PlannerReplyStatus.ConnectionFailure)), _ => new(true)).AsTask());
        planner.Completion.SetResult(new(PlannerReplyStatus.Completed, Response(request, Single())));
        Assert.NotNull((await first).Adoption!.Approved);
        Assert.Equal(1, s.Run.Budget.Snapshot.Decisions);
        Assert.Null(s.Run.Primary);
    }

    [Fact]
    public async Task UnresponsivePlannerClosesAuthorityReleasesThenCancelsAndIgnoresLateReply()
    {
        var s = new Setup(); var request = s.Begin(); var order = new List<string>(); var planner = new BlockedPlanner(order);
        var work = PlannerTurn.AwaitAsync(s.Gate, request, s.Run, s.Clock, s.Clock, new Feed(), planner,
            _ => { Assert.Equal(ExecutionState.Completing, s.Run.State); order.Add("release-inputs"); return new ValueTask<bool>(true); }).AsTask();
        await planner.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        s.Clock.At(request.Deadline);
        var result = await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Interrupted); Assert.True(result.OwnedInputsReleased);
        Assert.Equal(new[] { "release-inputs", "cancel-planner" }, order);
        Assert.Equal(RunReason.PlannerTimeout, s.Run.Primary!.Cause.Reason);
        planner.Completion.SetResult(new(PlannerReplyStatus.Completed, Response(request, Single())));
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(request, Response(request, Single())).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void ProjectionCannotIncludeUnapprovedReadOrFabricatedGapValue()
    {
        var s = new Setup(); var state = State();
        Assert.Throws<ArgumentException>(() => s.Gate.Begin(state with { PublicReads = [] }));
        state = State("gap"); state.Observation["reads"]![0]!["value"] = new JsonObject { ["type"] = "bool", ["value"] = true };
        Assert.Throws<ArgumentException>(() => s.Gate.Begin(state));
    }

    [Fact]
    public void RevisionChangeAloneDoesNotRejectRelevantValidPrerequisites()
    {
        var s = new Setup(); var state = State(); var request = s.Gate.Begin(state)!;
        state.ActionDefinitions["revision"] = 2;
        state.Observation["sources"]![0]!["revision"] = 2;
        // The authority's current relevant-context/target/definition checks still pass.
        Assert.Equal(PlannerFeedbackCode.Approved, s.Gate.Adopt(request, Response(request, Single())).Code);
    }

    [Fact]
    public void ApprovedPublicObserveAndExistingWaitHaveFiniteAuthority()
    {
        var s = new Setup(); var r = s.Begin();
        var observed = s.Gate.Adopt(r, Response(r, new() { ["kind"] = "observe", ["reads"] = new JsonArray(Read()) })).Approved!;
        Assert.Empty(observed.Deliveries); Assert.True(observed.ConfirmResult()); observed.Complete();
        var condition = new JsonObject { ["kind"] = "assertion", ["read"] = Read(), ["quantifier"] = "one", ["operator"] = "equals", ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true } };
        r = s.Gate.Begin(State() with { PublicWaitConditions = [condition] })!;
        var wait = s.Gate.Adopt(r, Response(r, new() { ["kind"] = "wait", ["condition"] = condition, ["timeoutMilliseconds"] = 100 })).Approved!;
        Assert.Equal(TimeSpan.FromMilliseconds(100), wait.Deadline);
        Assert.False(s.Run.GoalVerified);
        Assert.Equal(PlannerFeedbackCode.NotSent, wait.Complete()); // no invented confirmation
    }

    [Theory]
    [InlineData("durationMilliseconds", 1001)]
    [InlineData("maxLatenessMilliseconds", 1)]
    [InlineData("executionTimeoutMilliseconds", 1001)]
    [InlineData("cleanupTimeoutMilliseconds", 1001)]
    public void TimedProposalCannotRaiseEffectiveCeilings(string field, int value)
    {
        var s = new Setup(); var r = s.Begin(); var proposal = Timed(); proposal["segment"]![field] = value;
        Assert.Equal(PlannerFeedbackCode.BudgetDenied, s.Gate.Adopt(r, Response(r, proposal)).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
    }

    [Theory]
    [InlineData(6, 10, "")]
    [InlineData(4, 9, "")]
    public void InternalRawOperationsRemainUnsent(int kind, int operation, string target)
    {
        var s = new Setup(); var r = s.Begin(); var proposal = new JsonObject { ["kind"] = "execute", ["mode"] = "single",
            ["action"] = new JsonObject { ["kind"] = "raw", ["input"] = new JsonObject { ["offsetMilliseconds"] = 0, ["kind"] = kind, ["operation"] = operation, ["target"] = target } } };
        Assert.Equal(PlannerFeedbackCode.OutputInvalid, s.Gate.Adopt(r, Response(r, proposal)).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    private sealed class ImmediatePlanner(PlannerReply reply, bool throws = false) : IPlanner<PlannerInputDocument, PlannerReply>
    {
        public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
            => throws ? throw new IOException("PRIVATE_BACKEND_EXCEPTION") : new(reply);
    }
    [Theory]
    [InlineData(PlannerReplyStatus.UsageLimit, RunReason.PlannerUsageLimit)]
    [InlineData(PlannerReplyStatus.ConnectionFailure, RunReason.PlannerConnectionFailure)]
    [InlineData(PlannerReplyStatus.OutputInvalid, RunReason.PlannerOutputInvalid)]
    public async Task BackendFaultsHaveCanonicalPlannerOrigin(PlannerReplyStatus status, RunReason reason)
    {
        var s = new Setup(); var r = s.Begin();
        var result = await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(), new ImmediatePlanner(new(status)), _ => new(true));
        Assert.True(result.Interrupted); Assert.True(result.OwnedInputsReleased);
        Assert.Equal(reason, s.Run.Primary!.Cause.Reason); Assert.Equal(RunOrigin.Planner, s.Run.Primary.Cause.Origin);
        Assert.Equal(ResultStatus.Failed, s.Run.Primary.Status);
        var expected = status switch
        {
            PlannerReplyStatus.UsageLimit => PlannerFeedbackCode.PlannerUsageLimit,
            PlannerReplyStatus.ConnectionFailure => PlannerFeedbackCode.PlannerConnectionFailure,
            _ => PlannerFeedbackCode.OutputInvalid
        };
        Assert.Equal(expected, Assert.Single(s.Gate.Feedback).Code);
    }

    [Fact]
    public async Task BackendExceptionDoesNotBecomeScenarioInvalidOrLeakItsMessage()
    {
        var s = new Setup(); var r = s.Begin();
        await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(), new ImmediatePlanner(new(PlannerReplyStatus.Completed), throws: true), _ => new(true));
        Assert.Equal(RunReason.PlannerConnectionFailure, s.Run.Primary!.Cause.Reason);
        Assert.DoesNotContain("PRIVATE_BACKEND_EXCEPTION", s.Run.Primary.ToString());
        Assert.Empty(s.Run.Exceptions);
    }

    [Fact]
    public async Task ExhaustedInvalidOutputRetriesTerminateWithPlannerCause()
    {
        var s = new Setup(decisions: 1); var r = s.Begin();
        var result = await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(),
            new ImmediatePlanner(new(PlannerReplyStatus.Completed, Encoding.UTF8.GetBytes("{\"partial\":"))), _ => new(true));
        Assert.False(result.Adoption!.RetryAllowed); Assert.True(result.Interrupted);
        Assert.Equal(PlannerFeedbackCode.OutputInvalid, result.Adoption.Code);
        Assert.Equal(RunReason.PlannerOutputInvalid, s.Run.Primary!.Cause.Reason);
        Assert.Equal(RunOrigin.Planner, s.Run.Primary.Cause.Origin);
        Assert.Equal(ResultStatus.Failed, s.Run.Primary.Status);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void RecoveryRetryCannotDowngradeToGeneralDecisionBudget()
    {
        var s = new Setup(); var r = s.Gate.Begin(State(), recovering: true)!;
        Assert.True(r.Recovering); Assert.Equal(1, s.Run.Budget.Snapshot.RecoveryDecisions);
        var rejection = s.Gate.Adopt(r, Encoding.UTF8.GetBytes("{\"partial\":")); Assert.True(rejection.RetryAllowed);
        r = s.Begin(); Assert.True(r.Recovering); Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
        rejection = s.Gate.Adopt(r, Encoding.UTF8.GetBytes("{\"partial\":"));
        Assert.False(rejection.RetryAllowed); Assert.NotNull(rejection.TerminalEvent);
        Assert.Null(s.Gate.Begin(State())); Assert.Equal(2, s.Run.Budget.Snapshot.Decisions);
    }

    [Fact]
    public void RecoveryModeAlsoSurvivesUnsentDispatchRejection()
    {
        var s = new Setup(); var r = s.Gate.Begin(State(), recovering: true)!;
        var approved = s.Gate.Adopt(r, Response(r, Single())).Approved!;
        s.Authority.Permission = false;
        Assert.Equal(PlannerFeedbackCode.PermissionDenied, approved.BeginDispatch(0));
        Assert.Equal(PlannerFeedbackCode.NotSent, approved.Complete());
        s.Authority.Permission = true; r = s.Begin();
        Assert.True(r.Recovering); Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
        Assert.NotNull(s.Gate.Adopt(r, Response(r, Single())).Approved);
    }

    [Fact]
    public void TimedInputsCannotDispatchReleaseBeforePress()
    {
        var s = new Setup(); var r = s.Begin(); var approved = s.Gate.Adopt(r, Response(r, Timed())).Approved!;
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, approved.BeginDispatch(1));
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(PlannerFeedbackCode.Approved, approved.BeginDispatch(0));
        Assert.Equal(PlannerFeedbackCode.Approved, approved.BeginDispatch(1));
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, approved.BeginDispatch(0));
    }

    [Fact]
    public void GateUsesOwnerClockEvenWhenCallerSuppliesAnotherClock()
    {
        var s = new Setup(gateClock: new Clock { Elapsed = TimeSpan.FromHours(1) });
        var r = s.Begin();
        Assert.Equal(5000, r.CopyInput().Remaining["durationMilliseconds"]!.GetValue<long>());
        s.Clock.At(r.Deadline);
        Assert.Equal(PlannerFeedbackCode.PlannerTimeout, s.Gate.Adopt(r, Response(r, Single())).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void ExpiredConfirmedResponseClosesPermitAndCarriesWaitExpired()
    {
        var s = new Setup(); var r = s.Begin();
        s.Clock.At(TimeSpan.FromMilliseconds(500)); Assert.True(s.Gate.ConfirmResponse(r));
        Assert.False(s.Gate.ConfirmResponse(r)); // confirmation cannot rebase its window
        s.Clock.At(r.Deadline);
        var adoption = s.Gate.Adopt(r, Response(r, Single()));
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, adoption.Code); Assert.False(adoption.RetryAllowed);
        Assert.Equal(new RunEvent(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Host), adoption.TerminalEvent);
        Assert.Equal(TimeSpan.FromSeconds(5), s.Run.NextRealEvaluationAt); // old permit already closed
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, s.Gate.Adopt(r, Response(r, Single())).Code);
        Assert.Null(s.Gate.Begin(State())); Assert.Equal(RunReason.WaitExpired, s.Run.Evaluate()!.Cause.Reason);
    }

    private sealed class CompletedRecordingPlanner(byte[] response, List<string> order) : IPlanner<PlannerInputDocument, PlannerReply>
    {
        public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
        { token.Register(() => order.Add("cancel-planner")); return new(new PlannerReply(PlannerReplyStatus.Completed, response)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdoptionClockFaultArbitratesThenAttemptsFiniteReleaseBeforeInterrupt(bool blockedRelease)
    {
        var s = new Setup(); var r = s.Begin(); var order = new List<string>();
        s.Authority.BeforePermissionCheck = () => s.Clock.ThrowReads = true;
        var result = await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(),
            new CompletedRecordingPlanner(Response(r, Single()), order), _ =>
            {
                Assert.Equal(ExecutionState.Completing, s.Run.State);
                Assert.Equal(new RunEvent(RunReason.InvalidContract, RunPhase.Execution, RunOrigin.Clock), s.Run.Primary!.Cause);
                order.Add("release-inputs");
                return blockedRelease ? new(new TaskCompletionSource<bool>().Task) : new(true);
            }).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Interrupted); Assert.Equal(!blockedRelease, result.OwnedInputsReleased);
        Assert.Equal(new[] { "release-inputs", "cancel-planner" }, order);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.NotEmpty(s.Run.Exceptions); Assert.All(s.Run.Exceptions, x => Assert.DoesNotContain("PRIVATE_CLOCK_FAILURE", x.ToString()));
    }

    private sealed class JoinedFeed(Clock clock) : IRunObservationFeed
    {
        public int Calls;
        public TaskCompletionSource<RunObservation> First = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
            => ++Calls == 1 ? new(First.Task) : new(new RunObservation(clock.Elapsed, new([]), new([])));
        public ValueTask WaitForChangeAsync(CancellationToken token) => new(Task.Delay(Timeout.Infinite, token));
    }

    private sealed class TwoCaptureFeed : IRunObservationFeed
    {
        public int Calls;
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            var sample = new RunObservation(TimeSpan.Zero, new([]), new([]));
            if (++Calls == 2) return new(sample);
            var capture = new TaskCompletionSource<RunObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
            // Deliver the first unit when the completed backend supersedes it.
            // This fixes the test at exactly one pre-join and one post-join
            // capture irrespective of when the provider worker is scheduled.
            if (Calls == 1) token.Register(() => capture.TrySetResult(sample));
            return new(capture.Task);
        }
        public ValueTask WaitForChangeAsync(CancellationToken token) => new(Task.Delay(Timeout.Infinite, token));
    }
    [Fact]
    public async Task ReadyTerminalAdoptionDoesNotOpenAnotherUnboundedCapture()
    {
        var s = new Setup(decisions: 1); var r = s.Begin(); var feed = new TwoCaptureFeed();
        var result = await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, feed,
            new ImmediatePlanner(new(PlannerReplyStatus.Completed, Encoding.UTF8.GetBytes("{}"))), _ => new(true))
            .AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2, feed.Calls); Assert.True(result.Interrupted); Assert.True(result.OwnedInputsReleased);
        Assert.Equal(RunReason.PlannerOutputInvalid, s.Run.Primary!.Cause.Reason);
    }
    [Fact]
    public void AlreadyCancelledAdoptionCannotReserveAnActionOrOpenANewRequest()
    {
        var s = new Setup(); var request = s.Begin();
        var result = s.Gate.Adopt(request, Response(request, Single()), new CancellationToken(true));
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, result.Code);
        Assert.Null(result.Approved);
        Assert.False(result.RetryAllowed);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
        Assert.Equal(RunReason.Cancelled, s.Run.Primary!.Cause.Reason);
        Assert.Null(s.Gate.Begin(State()));
    }

    [Fact]
    public async Task ReturnedDecisionCannotDispatchAfterCallerCancellationCompletes()
    {
        var s = new Setup(); var r = s.Begin(); using var caller = new CancellationTokenSource();
        var result = await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(),
            new ImmediatePlanner(new(PlannerReplyStatus.Completed, Response(r, Single()))), _ => new(true), caller.Token);
        Assert.False(result.Interrupted); caller.Cancel();
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, result.Adoption!.Approved!.BeginDispatch(0));
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions); Assert.Equal(RunReason.Cancelled, s.Run.Primary!.Cause.Reason);
    }
    [Fact]
    public async Task DispatchAndCancellationRevocationShareAnAtomicBoundary()
    {
        var s = new Setup(); var r = s.Begin(); using var caller = new CancellationTokenSource();
        var approved = s.Gate.Adopt(r, Response(r, Single()), caller.Token).Approved!;
        using var entered = new ManualResetEventSlim(); using var resume = new ManualResetEventSlim();
        s.Authority.BeforePermissionCheck = () => { entered.Set(); Assert.True(resume.Wait(TimeSpan.FromSeconds(3))); };
        var dispatch = Task.Run(() => approved.BeginDispatch(0));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(3)));
        var cancellation = Task.Run(caller.Cancel);
        for (var i = 0; !caller.IsCancellationRequested && i < 1000; i++) await Task.Delay(1);
        Assert.True(caller.IsCancellationRequested); await cancellation.WaitAsync(TimeSpan.FromSeconds(3));
        resume.Set(); Assert.Equal(PlannerFeedbackCode.ResponseClosed, await dispatch.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions); Assert.Equal(RunReason.Cancelled, s.Run.Primary!.Cause.Reason);
    }
    [Theory]
    [InlineData(false, 1)] [InlineData(false, 5)] [InlineData(true, 1)] [InlineData(true, 5)]
    public void AuthorityExceptionsAreHostFailuresWithEvidenceAndNoPlannerRetry(bool atDispatch, long decisions)
    {
        var s = new Setup(decisions: decisions); var r = s.Begin();
        var approved = atDispatch ? s.Gate.Adopt(r, Response(r, Single())).Approved : null;
        s.Authority.BeforePermissionCheck = () => throw new IOException("PRIVATE_HOST_VALIDATION");
        if (atDispatch) Assert.Equal(PlannerFeedbackCode.HostFailure, approved!.BeginDispatch(0));
        else
        {
            var adoption = s.Gate.Adopt(r, Response(r, Single()));
            Assert.Equal(PlannerFeedbackCode.HostFailure, adoption.Code); Assert.False(adoption.RetryAllowed);
            Assert.Equal(new RunEvent(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), adoption.TerminalEvent);
        }
        Assert.Equal(new RunEvent(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), s.Run.Primary!.Cause);
        Assert.DoesNotContain(s.Run.Events, x => x.Reason == RunReason.PlannerOutputInvalid);
        Assert.Contains(s.Run.Exceptions, x => x.Type == typeof(IOException).FullName);
        Assert.All(s.Run.Exceptions, x => Assert.DoesNotContain("PRIVATE_HOST_VALIDATION", x.ToString()));
        Assert.Null(s.Gate.Begin(State())); Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }
    private static PlannerGate Replacement(Setup s, PlannerInputDocument input)
        => new(s.Run, s.Clock, s.Authority, input.RunId, input.Objective, input.Limits);
    [Fact]
    public void ReplacementGateRequiresOriginalRunIdentityAndActualLimits()
    {
        var s = new Setup(); var first = s.Begin();
        var input = first.CopyInput(); s.Gate.Cancel(first);
        Assert.Throws<ArgumentException>(() => Replacement(s, input with { RunId = "new-run" }));
        Assert.Throws<ArgumentException>(() => Replacement(s, input with
            { Limits = input.Limits with { StagnationActionLimit = input.Limits.StagnationActionLimit + 1 } }));
        Assert.NotNull(Replacement(s, input).Begin(State()));
    }

    [Fact]
    public void BoundedFeedbackKeepsTheMostRecentReasonsAndAnIndependentCopy()
    {
        const int capacity = 32; // RunLimits' actual minimum, shared with gate evidence.
        var s = new Setup(decisions: 40, maxEvidence: capacity);
        var first = s.Begin();
        s.Gate.Adopt(first, []);
        for (int i = 0; i < capacity - 2; i++)
            Assert.True(s.Gate.Adopt(s.Begin(), []).RetryAllowed);
        var second = s.Begin();
        s.Gate.Adopt(second, Response(second, Single(), runId: "other"));
        var third = s.Begin();
        var earlier = third.CopyInput();
        earlier.Feedback[^1]["code"] = "forged";
        s.Gate.Adopt(third, []);
        Assert.Equal(1, s.Gate.OmittedFeedback);
        var next = s.Begin().CopyInput();
        Assert.Equal(capacity, next.Feedback.Length);
        Assert.DoesNotContain(s.Gate.Feedback, item => item.DecisionRequestId == first.DecisionRequestId);
        Assert.Equal(["CorrelationMismatch", "OutputInvalid"], next.Feedback.TakeLast(2).Select(x => x["code"]!.GetValue<string>()));
        Assert.Equal([second.DecisionRequestId, third.DecisionRequestId], s.Gate.Feedback.TakeLast(2).Select(x => x.DecisionRequestId));
        Assert.Equal(capacity + 2, s.Run.Budget.Snapshot.Decisions);
    }

    [Fact]
    public void ReconstructedGateCannotReuseIdsOrAdoptOldResponseBytes()
    {
        var s = new Setup(); var old = s.Begin(); var input = old.CopyInput(); var bytes = Response(old, Single());
        s.Gate.Cancel(old); var replacement = Replacement(s, input); var current = replacement.Begin(State())!;
        Assert.NotEqual(old.DecisionRequestId, current.DecisionRequestId);
        Assert.Equal(PlannerFeedbackCode.CorrelationMismatch, replacement.Adopt(current, bytes).Code);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }
    [Fact]
    public void ReconstructedGatePreservesRecoveryAndUncertainDispatchStops()
    {
        var s = new Setup(); var old = s.Gate.Begin(State(), recovering: true)!; var input = old.CopyInput();
        s.Gate.Adopt(old, Encoding.UTF8.GetBytes("{}")); var replacement = Replacement(s, input);
        var retry = replacement.Begin(State())!;
        Assert.True(retry.Recovering); Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
        Assert.Contains(retry.CopyInput().Feedback, x => x["relatedDecisionRequestId"]!.GetValue<string>() == old.DecisionRequestId);
        var approved = replacement.Adopt(retry, Response(retry, Single())).Approved!;
        approved.BeginDispatch(0); Assert.Equal(PlannerFeedbackCode.SentUnconfirmed, approved.Complete());
        Assert.Null(Replacement(s, input).Begin(State())); // reconstruction cannot escape the pre-arbiter stop
    }

    [Theory]
    [InlineData(true, 5, RunReason.Cancelled)]
    [InlineData(false, 1, RunReason.PlannerOutputInvalid)]
    public async Task CancellationDuringAdoptionRevokesAuthorityAndReleasesBeforeInterrupt(bool permission, long decisions, RunReason reason)
    {
        var s = new Setup(decisions: decisions); var r = s.Begin(); var order = new List<string>();
        using var caller = new CancellationTokenSource();
        s.Authority.Permission = permission;
        s.Authority.BeforePermissionCheck = caller.Cancel;
        var result = await PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(),
            new CompletedRecordingPlanner(Response(r, Single()), order), _ =>
            {
                Assert.Equal(ExecutionState.Completing, s.Run.State);
                order.Add("release-inputs"); return new(true);
            }, caller.Token);
        Assert.True(result.Interrupted); Assert.True(result.OwnedInputsReleased);
        Assert.Equal(reason, s.Run.Primary!.Cause.Reason);
        Assert.Equal(new[] { "release-inputs", "cancel-planner" }, order);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        if (permission) Assert.Equal(PlannerFeedbackCode.ResponseClosed, result.Adoption!.Approved!.BeginDispatch(0));
        else { Assert.Null(result.Adoption!.Approved); Assert.False(result.Adoption.RetryAllowed); }
    }

    [Fact]
    public async Task CompletedReplyJoinsOldCaptureThenAdoptsAfterOriginalPlannerDeadline()
    {
        var s = new Setup(); var r = s.Begin(); var originalDeadline = r.Deadline;
        var feed = new JoinedFeed(s.Clock); var planner = new BlockedPlanner([]);
        var work = PlannerTurn.AwaitAsync(s.Gate, r, s.Run, new Clock(), new Clock(), feed, planner, _ => new(true)).AsTask();
        s.Clock.At(TimeSpan.FromMilliseconds(500));
        var bytes = Response(r, Single());
        planner.Completion.SetResult(new(PlannerReplyStatus.Completed, bytes));
        for (var i = 0; r.Deadline == originalDeadline && i < 1000; i++) await Task.Delay(1);
        Assert.Equal(TimeSpan.FromMilliseconds(2500), r.Deadline);
        Array.Clear(bytes); // Reusing the provider buffer must not change a completed reply during the join.
        Assert.Equal(1, feed.Calls); // ordinary adapter cannot start a replacement while underlying capture runs
        s.Clock.At(TimeSpan.FromMilliseconds(1100));
        feed.First.SetResult(new(s.Clock.Elapsed, new([]), new([])));
        var result = await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, feed.Calls); Assert.False(result.Interrupted);
        Assert.Equal(PlannerFeedbackCode.Approved, result.Adoption!.Code);
        Assert.Null(s.Run.Primary); Assert.Equal(PlannerFeedbackCode.Approved, result.Adoption.Approved!.BeginDispatch(0));
    }

    [Fact]
    public async Task TurnRejectsAnotherRunBeforeInvokingPlanner()
    {
        var s = new Setup(); var other = new Setup(); var r = s.Begin();
        var planner = new BlockedPlanner([]);
        await Assert.ThrowsAsync<ArgumentException>(() => PlannerTurn.AwaitAsync(s.Gate, r, other.Run,
            s.Clock, s.Clock, new Feed(), planner, _ => new(true)).AsTask());
        Assert.Equal(0, other.Run.Budget.Snapshot.Decisions);
    }

    private sealed class ThrowingCancellationPlanner : IPlanner<PlannerInputDocument, PlannerReply>
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
        {
            token.Register(() => throw new IOException("PRIVATE_CANCEL_EXCEPTION"));
            Started.SetResult();
            return new(new TaskCompletionSource<PlannerReply>().Task);
        }
    }
    [Fact]
    public async Task ThrowingCancellationCallbackCannotReplaceReleaseOrPrimaryEvidence()
    {
        var s = new Setup(); var r = s.Begin();
        var planner = new ThrowingCancellationPlanner();
        var work = PlannerTurn.AwaitAsync(s.Gate, r, s.Run, s.Clock, s.Clock, new Feed(), planner, _ => new(true)).AsTask();
        await planner.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        s.Clock.At(r.Deadline);
        var result = await work.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(result.Interrupted); Assert.True(result.OwnedInputsReleased);
        Assert.Equal(RunReason.PlannerTimeout, s.Run.Primary!.Cause.Reason);
        Assert.Contains(s.Run.Exceptions, x => x.Type == typeof(IOException).FullName); Assert.All(s.Run.Exceptions, x => Assert.DoesNotContain("PRIVATE_CANCEL_EXCEPTION", x.ToString()));
    }

    private sealed class BlockingProvider(bool blockAtEntry, ManualResetEventSlim unblock) : IPlanner<PlannerInputDocument, PlannerReply>
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
        {
            token.Register(() => { Cancelled.SetResult(); if (!blockAtEntry) unblock.Wait(TimeSpan.FromSeconds(15)); });
            Started.SetResult();
            if (blockAtEntry) unblock.Wait(TimeSpan.FromSeconds(15));
            Returned.SetResult();
            return new(new TaskCompletionSource<PlannerReply>().Task);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BlockingBackendCannotHoldTheOwnerAtEntryOrDuringInterrupt(bool blockAtEntry)
    {
        var s = new Setup(); var request = s.Begin();
        using var unblock = new ManualResetEventSlim();
        var planner = new BlockingProvider(blockAtEntry, unblock);
        var releasedFirst = false;
        var monitoring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Task.Run(async () =>
        {
            var pending = PlannerTurn.AwaitAsync(s.Gate, request, s.Run, s.Clock, s.Clock, new Feed(), planner,
                _ => new(releasedFirst = s.Run.State == ExecutionState.Completing && !planner.Cancelled.Task.IsCompleted));
            monitoring.SetResult();
            return await pending;
        });
        try
        {
            await planner.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await monitoring.Task.WaitAsync(TimeSpan.FromSeconds(3));
            s.Clock.At(request.Deadline);
            var result = await run.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.True(result.Interrupted); Assert.True(result.OwnedInputsReleased); Assert.True(releasedFirst);
            Assert.True(planner.Cancelled.Task.IsCompleted);
            Assert.Equal(RunReason.PlannerTimeout, s.Run.Primary!.Cause.Reason);
            Assert.Equal(PlannerFeedbackCode.PlannerTimeout, Assert.Single(s.Gate.Feedback).Code);
            Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        }
        finally
        {
            unblock.Set();
            await planner.Returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await run.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ApprovalExpiringDuringAuthorityChecksClosesPermitAndPreservesTimeout(bool permission)
    {
        var s = new Setup(); var r = s.Begin();
        s.Authority.Permission = permission;
        s.Authority.BeforePermissionCheck = () => s.Clock.Elapsed = r.Deadline;
        var result = s.Gate.Adopt(r, Response(r, Single()));
        Assert.Equal(PlannerFeedbackCode.PlannerTimeout, result.Code); Assert.False(result.RetryAllowed);
        Assert.Equal(RunReason.PlannerTimeout, result.TerminalEvent!.Reason);
        Assert.Equal(TimeSpan.FromSeconds(5), s.Run.NextRealEvaluationAt); // expired planner operation closed
        Assert.Null(s.Gate.Begin(State()));
        Assert.Equal(RunReason.PlannerTimeout, s.Run.Evaluate()!.Cause.Reason);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Fact]
    public void RecoveryProjectionIncludesOnlyTheEffectiveRemainingDecisions()
    {
        var s = new Setup(decisions: 5); var r = s.Gate.Begin(State(), recovering: true)!;
        Assert.Equal(1, r.CopyInput().Remaining["decisions"]!.GetValue<long>());
        s.Gate.Adopt(r, Encoding.UTF8.GetBytes("{\"partial\":"));
        r = s.Begin(); Assert.True(r.Recovering);
        Assert.Equal(0, r.CopyInput().Remaining["decisions"]!.GetValue<long>());
        Assert.NotNull(s.Gate.Adopt(r, Response(r, Single())).Approved); // last request still approves work
        var normal = new Setup(); Assert.Equal(4, normal.Begin().CopyInput().Remaining["decisions"]!.GetValue<long>());
    }

    [Fact]
    public void PartialTimedDispatchCannotConfirmOrSuppressTerminalFailure()
    {
        var s = new Setup(); var r = s.Begin(); var approved = s.Gate.Adopt(r, Response(r, Timed())).Approved!;
        Assert.False(approved.ConfirmResult()); approved.BeginDispatch(0); approved.ConfirmSent(0);
        Assert.False(approved.ConfirmResult());
        Assert.Equal(PlannerFeedbackCode.PartialExecution, approved.Complete());
        Assert.False(approved.ConfirmResult()); Assert.Null(s.Gate.Begin(State()));
        Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Evaluate()!.Cause.Reason);
        var full = new Setup(); r = full.Begin(); approved = full.Gate.Adopt(r, Response(r, Timed())).Approved!;
        approved.BeginDispatch(0); approved.BeginDispatch(1);
        Assert.True(approved.ConfirmResult()); Assert.Equal(PlannerFeedbackCode.Confirmed, approved.Complete());
    }
}
