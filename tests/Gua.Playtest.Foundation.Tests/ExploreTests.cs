using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Testing.Recording;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Planning;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

// Explore's owner/worker continuations have physical watchdogs. Unrelated tests
// deliberately blocking pool workers must not consume those watchdogs.
[CollectionDefinition("Explore owner timing", DisableParallelization = true)]
public sealed class ExploreOwnerTimingCollection { }

[Collection("Explore owner timing")]
public sealed class ExploreTests
{
    private sealed class Clock : IClock
    {
        private readonly List<(TimeSpan Due, TaskCompletionSource Completion)> timers = [];
        private readonly object sync = new();
        private TimeSpan elapsed;
        public Action<TimeSpan>? TimerRegistered;
        public TimeSpan Elapsed { get { lock (sync) return elapsed; } }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (duration <= TimeSpan.Zero) return ValueTask.CompletedTask;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            token.Register(() => completion.TrySetCanceled(token));
            TimeSpan due;
            lock (sync)
            {
                due = elapsed + duration;
                timers.Add((due, completion));
            }
            TimerRegistered?.Invoke(due);
            return new(completion.Task);
        }
        public void At(int milliseconds)
        {
            lock (sync)
            {
                elapsed = TimeSpan.FromMilliseconds(milliseconds);
                foreach (var timer in timers.Where(x => x.Due <= elapsed).ToArray()) timer.Completion.TrySetResult();
            }
        }
    }
    private static ResourceLimits Limits(long actions = 30, long decisions = 30, long recovery = 2, long stagnation = 8, long repeats = 3)
        => new(5000, actions, decisions, 1000, 1000, 1000, 2000, 1000, 0, 1000, 100000, 100, 1024,
            stagnation, repeats, recovery, 100000, 1024, 1024, 100000);
    private static JsonObject Read(string type = "number") => JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"public"}}},"region":"standard","field":"visible","valueType":{"type":"number"}}""")!.AsObject()
        .Also(x => { x["valueType"]!["type"] = type; if (type != "bool") { x["region"] = "observe"; x.Remove("field"); x["name"] = "hp"; } });
    private static JsonObject Action(string id = "attack") => new()
    { ["kind"] = "execute", ["mode"] = "single", ["action"] = new JsonObject { ["kind"] = "semantic", ["actionId"] = id, ["operation"] = "press" } };
    private static JsonObject Situation(int position = 0) => new() { ["position"] = position, ["context"] = "arena" };
    private static PreparedCondition Condition() => PreparedCondition.Create(new JsonObject
    {
        ["kind"] = "assertion", ["read"] = Read("bool"), ["quantifier"] = "one", ["operator"] = "equals",
        ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true }
    }, new(100, 1024));
    private static ConditionObservationUnit Unit(bool value) => new([KeyValuePair.Create("$",
        new ConditionLeafObservation("scope", true, [new("target", "{\"type\":\"bool\",\"value\":" + (value ? "true" : "false") + "}")]))]);
    private static ProgressObservation Progress(Clock clock, double? hp = null, bool? milestone = null, JsonObject? situation = null, string identity = "target")
        => new(clock.Elapsed,
            milestone.HasValue ? new Dictionary<string, ConditionObservationUnit> { ["milestone"] = Unit(milestone.Value) } : new Dictionary<string, ConditionObservationUnit>(),
            hp.HasValue ? new Dictionary<string, ConditionLeafObservation> { ["hp"] = new("scope", true,
                [new(identity, "{\"type\":\"number\",\"value\":" + hp.Value.ToString("R", CultureInfo.InvariantCulture) + "}")]) } : new Dictionary<string, ConditionLeafObservation>(), situation);
    private static ProgressDefinitions Metric(double improvement = 10) => new([], [new("hp", Read(), MetricDirection.Minimize, improvement, new(100, 1024))]);

    [Theory]
    [InlineData(90, 130, true)]
    [InlineData(100, 130, true)]
    [InlineData(101, 130, false)]
    [InlineData(100, 1000, true)]
    public void PublicWaitUsesItsOwnCaptureButCannotExtendTheRealDeadline(int publicMs, int privateMs, bool satisfied)
    {
        var s = new Setup();
        var approval = s.Run.ApproveObservation(TimeSpan.FromSeconds(1))!;
        var condition = PreparedCondition.Create(new JsonObject
        {
            ["kind"] = "time", ["withinMilliseconds"] = 100,
            ["condition"] = new JsonObject
            {
                ["kind"] = "assertion", ["read"] = Read("bool"), ["quantifier"] = "one", ["operator"] = "equals",
                ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true }
            }
        }, new(100, 1024));
        var wait = new PlayerUiExplore.PublicWait(condition, condition.Start(s.Clock));
        s.Clock.At(publicMs);
        var projection = s.Feed.Frame().Public;
        projection.Observation["reads"] = new JsonArray(new JsonObject
        {
            ["read"] = Read("bool"), ["status"] = "available",
            ["value"] = new JsonObject { ["type"] = "bool", ["value"] = true }
        });
        var sample = new PlayerUiExplore.PublicSample(projection, s.Clock.Elapsed);
        s.Clock.At(privateMs);
        var judgement = s.Feed.Frame();
        var frame = sample.Combine(judgement.Run, judgement.Progress, wait);
        Assert.Same(judgement.Run, frame.Run);
        Assert.Equal(s.Clock.Elapsed, frame.Progress.CapturedAt);
        Assert.Equal(satisfied, wait.Result.Task.IsCompletedSuccessfully);
        if (satisfied && privateMs < 1000) Assert.True(approval.ConfirmResult());
        else
        {
            s.Clock.At(1000);
            Assert.False(approval.ConfirmResult());
            Assert.Equal(RunReason.WaitExpired, s.Run.Evaluate()!.Cause.Reason);
        }
    }

    [Fact]
    public void BestValueDoesNotResurrectAcrossRecoveryOrRuntimeReplacementAndSmallChangesAccumulate()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(), Limits(), clock, Progress(clock, 100));
        Assert.True(tracker.ObserveBoundary(Progress(clock, 90), Action()).Improved);
        Assert.False(tracker.ObserveBoundary(Progress(clock, 100), Action(), true).Improved);
        tracker.BeginRecovery(); Assert.Equal(ExplorePhase.Recovering, tracker.Phase);
        Assert.False(tracker.ObserveBoundary(Progress(clock, 90, identity: "replacement"), Action()).Improved);
        Assert.False(tracker.ObserveBoundary(Progress(clock, 87), Action()).Improved);
        Assert.False(tracker.ObserveBoundary(Progress(clock, 84), Action()).Improved);
        Assert.True(tracker.ObserveBoundary(Progress(clock, 80), Action()).Improved);
        Assert.Equal(ExplorePhase.Exploring, tracker.Phase);
    }
    [Fact]
    public void ScenarioCheckpointStagnationUsesOnlyOptedInDefinitionsRegardlessOfVisibility()
    {
        var condition = new JsonObject
        {
            ["kind"] = "assertion", ["read"] = Read("bool"), ["quantifier"] = "one", ["operator"] = "equals",
            ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true }
        };
        var scenario = new ScenarioDocument("test", "v1", "Test", new("Explore", null, null), new(5000, 10, null), null)
        {
            Checkpoints = [
                new("private", "Review only", condition),
                new("public", "Hint", condition, ExposeToPlanner: true),
                new("milestone", "Hidden progress", condition, UseForStagnation: true)
            ]
        };
        var definitions = ProgressDefinitions.FromScenarioCheckpoints(scenario, new(100, 1024));
        Assert.Equal("milestone", Assert.Single(definitions.Milestones).Id);
        Assert.Equal("public", Assert.Single(scenario.GetPlannerCheckpoints()!).Id);
        var clock = new Clock();
        var tracker = new ProgressTracker(definitions, Limits(), clock, Progress(clock, milestone: false));
        Assert.True(tracker.ObserveBoundary(Progress(clock, milestone: true), Action()).Improved);
        Assert.False(tracker.ObserveBoundary(Progress(clock, milestone: true), Action()).Improved);
        Assert.Null(scenario.Goal.Success);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScenarioCheckpointMilestonesPreserveValidatedSelectorDistances(bool assertion)
    {
        var condition = JsonNode.Parse(assertion
            ? """{"kind":"assertion","read":{"region":"standard","field":"active","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}"""
            : """{"kind":"targets","operator":"exists"}""")!.AsObject();
        var target = JsonNode.Parse("""{"source":"object","selector":{"near":{"relativeToObjectId":"origin","maxDistance":-1e-100},"limit":1}}""")!;
        (condition["read"] ?? condition)["target"] = target;
        var scenario = new ScenarioDocument("test", "v1", "Test", new("Explore", null, null), new(5000, 10, null), null)
        {
            Checkpoints = [new("first", "First", condition, UseForStagnation: true)]
        };
        ProgressDefinitions Prepare() => ProgressDefinitions.FromScenarioCheckpoints(scenario, new(100, 1024));
        Assert.Equal("SelectorDistanceInvalid", Assert.Throws<AssertionConfigurationException>(Prepare).Code);
        target["selector"]!["near"]!["maxDistance"] = JsonNode.Parse("1e308");
        var prepared = Assert.Single(Prepare().Milestones).Condition;
        Assert.Contains("1e308", Assert.Single(prepared.Leaves).DefinitionJson);
        target["selector"]!["limit"] = JsonNode.Parse("1e308");
        Assert.Equal("IntegerRange", Assert.Throws<AssertionConfigurationException>(Prepare).Code);
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("CAB")]
    [InlineData("BCA")]
    public async Task TreasureGoalRequiresCollectionAndReturnInAnyOrder(string order)
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../fixtures/contracts"));
        var report = await new StaticContractValidator([root]).ValidateFileAsync(Path.Combine(root, "treasure.yaml"));
        var scenario = Assert.IsType<ScenarioDocument>(report.Document);
        var clock = new Clock();
        var goal = PreparedCondition.Create(scenario.Goal.Success!, new(100, 1024)).Start(clock);
        var points = scenario.Checkpoints!.ToDictionary(p => p.Id,
            p => PreparedCondition.Create(p.Condition, new(100, 1024)).Start(clock));
        static ConditionLeafObservation Leaf(string json) => new("world", true, [new("world-1", json)]);
        ConditionLeafObservation Collected(string ids) => Leaf(System.Text.Json.JsonSerializer.Serialize(
            new { type = "set", elementType = "string", value = ids.Select(c => c.ToString()) }));
        TruthValue Goal(string ids, string location) => goal.Evaluate(new(new Dictionary<string, ConditionLeafObservation>
        {
            ["$/conditions/0"] = Collected(ids),
            ["$/conditions/1"] = Leaf(System.Text.Json.JsonSerializer.Serialize(new { type = "string", value = location }))
        })).Evaluation.Truth;
        for (int i = 1; i <= order.Length; i++)
        {
            var ids = order[..i];
            foreach (char chest in order)
            {
                var unit = new ConditionObservationUnit([KeyValuePair.Create("$", Collected(ids))]);
                Assert.Equal(ids.Contains(chest) ? TruthValue.True : TruthValue.False,
                    points["chest-" + chest].Evaluate(unit).Evaluation.Truth);
            }
            Assert.Equal(TruthValue.False, Goal(ids, "forest"));
        }
        // Previous True readings cannot turn an incomplete current set into proof of collection.
        Assert.Equal(TruthValue.False, Goal(order[..2], "village"));
        Assert.Equal(TruthValue.True, Goal(order, "village"));
    }

    [Fact]
    public void MilestoneCountsOnlyFirstProvenRuntimeReachAndNeverInitialTrue()
    {
        var clock = new Clock(); var definitions = new ProgressDefinitions([new("milestone", Condition())], []);
        var initialTrue = new ProgressTracker(definitions, Limits(), clock, Progress(clock, milestone: true));
        Assert.False(initialTrue.Initial.Improved);
        initialTrue.ObserveBoundary(Progress(clock, milestone: false), Action());
        Assert.False(initialTrue.ObserveBoundary(Progress(clock, milestone: true), Action()).Improved);
        var initialFalse = new ProgressTracker(definitions, Limits(), clock, Progress(clock, milestone: false));
        Assert.True(initialFalse.ObserveBoundary(Progress(clock, milestone: true), Action()).Improved);
        initialFalse.ObserveBoundary(Progress(clock, milestone: false), Action(), true); initialFalse.BeginRecovery();
        Assert.False(initialFalse.ObserveBoundary(Progress(clock, milestone: true), Action()).Improved);
    }
    [Fact]
    public void UndefinedAndMissingProgressAreUnknownNotZeroAndRevisionAnimationIsNotProgress()
    {
        var clock = new Clock(); var undefined = new ProgressTracker(new([], []), Limits(stagnation: 2), clock, Progress(clock));
        for (int i = 0; i < 10; i++)
        {
            var result = undefined.ObserveBoundary(Progress(clock), Action());
            Assert.False(result.Defined); Assert.False(result.Known); Assert.False(result.Improved); Assert.Equal(StallSignal.None, result.Signal);
        }
        var missing = new ProgressTracker(Metric(), Limits(stagnation: 2), clock, Progress(clock, 100));
        for (int i = 0; i < 10; i++) Assert.Equal(StallSignal.None, missing.ObserveBoundary(Progress(clock), Action()).Signal);
    }
    [Fact]
    public void ComparableOscillationIncludesSituationAndWholeOperationSequence()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(new([], []), Limits(), clock, Progress(clock, situation: Situation()));
        for (int cycle = 0; cycle < 3; cycle++)
        {
            var outward = tracker.ObserveBoundary(Progress(clock, situation: Situation(1)), Action("right"));
            Assert.Equal(StallSignal.None, outward.Signal);
            var returning = tracker.ObserveBoundary(Progress(clock, situation: Situation()), Action("left"));
            Assert.Equal(cycle == 2 ? StallSignal.ComparableRepetition : StallSignal.None, returning.Signal);
        }
    }
    [Fact]
    public void RepeatThresholdDoesNotDependOnUndefinedProgressThreshold()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(new([], []), Limits(stagnation: 1, repeats: 2), clock, Progress(clock, situation: Situation()));
        Assert.Equal(StallSignal.None, tracker.ObserveBoundary(Progress(clock, situation: Situation()), Action()).Signal);
        Assert.Equal(StallSignal.ComparableRepetition, tracker.ObserveBoundary(Progress(clock, situation: Situation()), Action()).Signal);
    }
    [Fact]
    public void ThreeOperationRouteRepeatsAfterNineBoundariesWithIndependentThresholds()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(new([], []), Limits(stagnation: 8, repeats: 3), clock, Progress(clock, situation: Situation()));
        for (int i = 0; i < 9; i++)
        {
            var step = i % 3;
            var boundary = tracker.ObserveBoundary(Progress(clock, situation: Situation((step + 1) % 3)), Action("step-" + step));
            Assert.Equal(i == 8 ? StallSignal.ComparableRepetition : StallSignal.None, boundary.Signal);
        }
    }
    [Fact]
    public void ImprovingAttackIsNotRepetitionAndMissingSituationBreaksComparison()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(1), Limits(), clock, Progress(clock, 100, situation: Situation()));
        for (int i = 1; i < 10; i++) Assert.Equal(StallSignal.None,
            tracker.ObserveBoundary(Progress(clock, 100 - i, situation: Situation()), Action()).Signal);
        var absent = new ProgressTracker(new([], []), Limits(), clock, Progress(clock, situation: Situation()));
        absent.ObserveBoundary(Progress(clock, situation: Situation()), Action());
        absent.ObserveBoundary(Progress(clock), Action());
        absent.ObserveBoundary(Progress(clock, situation: Situation()), Action());
        Assert.Equal(StallSignal.None, absent.ObserveBoundary(Progress(clock, situation: Situation()), Action()).Signal);
    }
    [Fact]
    public void UnknownMetricBaselineIsNotAnImprovementAndMalformedIncompleteValueIsNotHidden()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(), Limits(), clock, Progress(clock));
        Assert.False(tracker.ObserveBoundary(Progress(clock, 90), Action()).Improved);
        var invalid = new ProgressObservation(clock.Elapsed, new Dictionary<string, ConditionObservationUnit>(),
            new Dictionary<string, ConditionLeafObservation> { ["hp"] = new("scope", false, [new("target", "{\"type\":\"number\",\"value\":\"private-invalid\"}")]) });
        Assert.True(tracker.ObserveBoundary(invalid, Action()).ObservationViolation);
    }
    [Fact]
    public void MissingProgressInsideAnActionCannotBeErasedByTheFinalSample()
    {
        var clock = new Clock();
        var tracker = new ProgressTracker(Metric(), Limits(stagnation: 1), clock, Progress(clock, 100));
        tracker.ObserveSample(Progress(clock));
        tracker.ObserveSample(Progress(clock, 100));
        var afterGap = tracker.ObserveBoundary(Progress(clock, 100), Action());
        Assert.False(afterGap.Known);
        Assert.Equal(StallSignal.None, afterGap.Signal);
        Assert.Equal(StallSignal.ProgressNotUpdated, tracker.ObserveBoundary(Progress(clock, 100), Action()).Signal);
    }

    [Fact]
    public void UnknownBoundaryBreaksNoProgressStreakAndEmptySituationCannotProveRepetition()
    {
        var clock = new Clock();
        var tracker = new ProgressTracker(Metric(), Limits(stagnation: 2), clock, Progress(clock, 100));
        tracker.ObserveBoundary(Progress(clock, 100), Action());
        tracker.ObserveBoundary(Progress(clock));
        Assert.Equal(StallSignal.None, tracker.ObserveBoundary(Progress(clock, 100), Action()).Signal);
        var empty = Progress(clock, situation: new JsonObject());
        tracker = new ProgressTracker(new([], []), Limits(repeats: 2), clock, empty);
        for (int i = 0; i < 4; i++)
            Assert.Equal(StallSignal.None, tracker.ObserveBoundary(empty, Action()).Signal);
    }

    [Fact]
    public void IncompleteProgressCannotCertifyAComparableRepetitionEvenWhenTheSituationIsUnchanged()
    {
        var clock = new Clock();
        var tracker = new ProgressTracker(Metric(), Limits(repeats: 2), clock, Progress(clock, 100, situation: Situation()));
        ProgressSummary Attack() => tracker.ObserveBoundary(Progress(clock, 100, situation: Situation()), Action());
        Assert.Equal(StallSignal.None, Attack().Signal);
        tracker.ObserveSample(Progress(clock, situation: Situation()));
        Assert.Equal(StallSignal.None, Attack().Signal);
        Assert.Equal(StallSignal.None, Attack().Signal);
        Assert.Equal(StallSignal.ComparableRepetition, Attack().Signal);
    }

    [Fact]
    public void APartialSituationWithNullFieldsIsNotAComparablePosition()
    {
        var clock = new Clock();
        ProgressObservation Partial() => Progress(clock, situation: new() { ["room"] = "arena", ["position"] = new JsonArray(0, null) });
        var tracker = new ProgressTracker(new([], []), Limits(repeats: 2), clock, Partial());
        for (var i = 0; i < 3; i++)
            Assert.Equal(StallSignal.None, tracker.ObserveBoundary(Partial(), Action()).Signal);
    }

    [Fact]
    public void DefinedStagnationRequiresConfirmedActionDecisionsAndWaitSamplesDoNotShortenTheWindow()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(), Limits(stagnation: 2), clock, Progress(clock, 100));
        for (int i = 0; i < 10; i++) Assert.Equal(StallSignal.None, tracker.ObserveSample(Progress(clock, 100)).Signal);
        Assert.Equal(StallSignal.None, tracker.ObserveBoundary(Progress(clock, 100), Action()).Signal);
        Assert.Equal(StallSignal.ProgressNotUpdated, tracker.ObserveBoundary(Progress(clock, 100), Action()).Signal);
    }

    private sealed class Authority : IPlannerAuthority
    {
        public GuaTimedExplore? Timing;
        public bool InputsNeutral => Timing?.InputsNeutral ?? true;
        public bool RequiresResynchronization { get; set; }
        public bool CheckPermissions(JsonObject proposal) => true;
        public bool CheckDefinitions(JsonObject proposal) => true;
        public bool CheckContext(JsonObject proposal, ProjectedPlannerState basis) => true;
        public bool CurrentTarget = true;
        public bool CheckTargets(JsonObject proposal, ProjectedPlannerState basis) => CurrentTarget;
        public bool CheckClock(JsonObject proposal) => !proposal.ContainsKey("segment") || Timing?.CheckClock(proposal) != false;
        public bool CheckInputBoundary(JsonObject proposal) => !proposal.ContainsKey("segment") || Timing?.CheckInputBoundary(proposal) != false;
    }
    private sealed class Feed(Clock clock) : IExploreResynchronizingFeed, IRunObservationFeed
    {
        ValueTask<RunObservation> IRunObservationFeed.CaptureAsync(CancellationToken token) => ValueTask.FromResult(Frame().Run);
        public int Captures;
        public bool Goal;
        public bool Failure;
        public double? PrivateMetric;
        public ConditionObservationUnit? PrivateMilestone;
        public Func<CancellationToken, ValueTask>? WaitOverride;
        public Func<ExploreObservation, ExploreObservation>? TransformCapture;
        public Func<CancellationToken, ValueTask<ExploreObservation>>? FullCapture;
        public ValueTask<ExploreObservation> CaptureFullAsync(CancellationToken token) => FullCapture!(token);
        public ExploreObservation Frame()
        {
            var observation = new JsonObject
            {
                ["observationId"] = "observation-" + Captures, ["observedAt"] = "2026-10-10T11:00:00Z", ["profile"] = "Player",
                ["sources"] = new JsonArray(new JsonObject { ["source"] = "ui", ["sourceId"] = "source", ["sessionEpoch"] = 1, ["revision"] = Captures, ["frameSequence"] = Captures }),
                ["complete"] = true, ["reads"] = new JsonArray()
            };
            var state = new ProjectedPlannerState("observation-" + Captures, observation,
                JsonNode.Parse("""{"schemaVersion":1,"sessionEpoch":1,"revision":1,"context":"fixture","actions":[]}""")!.AsObject(), [], []);
            var progress = Progress(clock, PrivateMetric, situation: Situation());
            if (PrivateMilestone is not null) progress = progress with { Milestones = new Dictionary<string, ConditionObservationUnit> { ["milestone"] = PrivateMilestone } };
            // The Planner can advance the fake clock concurrently. The private and
            // public projections describe one atomic observation.
            return new(new(progress.CapturedAt, Unit(Goal), Unit(Failure)), state, progress);
        }
        public ValueTask<ExploreObservation> CaptureAsync(CancellationToken token) { token.ThrowIfCancellationRequested(); Captures++; var frame = Frame(); return ValueTask.FromResult(TransformCapture?.Invoke(frame) ?? frame); }
        public async ValueTask WaitForChangeAsync(CancellationToken token) { if (WaitOverride is { } wait) await wait(token); else await Task.Delay(Timeout.Infinite, token); }
    }
    private sealed class Planner(Func<int, JsonObject> proposal) : IPlanner<PlannerInputDocument, PlannerReply>
    {
        public readonly List<PlannerInputDocument> Inputs = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<CancellationToken, ValueTask>? BeforeReply;
        public async ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
        {
            Inputs.Add(input);
            Started.TrySetResult();
            if (BeforeReply is { } wait) await wait(token);
            return new PlannerReply(PlannerReplyStatus.Completed,
                Encoding.UTF8.GetBytes(ContractJson.Serialize(new PlannerDecisionDocument(input.RunId, input.DecisionRequestId, input.BasedOnObservationId, proposal(Inputs.Count)))));
        }
    }
    private sealed class Work(Func<JsonObject, IExploreCalls, CancellationToken, ValueTask<ExploreReceipt>> body) : IExploreWork
    {
        public int Calls, Confirmations;
        public void OnExecutionConfirmed() => Confirmations++;
        public ValueTask<ExploreReceipt> ExecuteAsync(JsonObject decision, IExploreCalls calls, CancellationToken token)
        { Calls++; return body(decision, calls, token); }
    }
    private static JsonObject Finish(string reason = "goalClaimed") => new() { ["kind"] = "finish", ["report"] = reason };
    private sealed class Setup
    {
        public readonly Clock Clock = new();
        public readonly RunSession Run;
        public readonly PlannerGate Gate;
        public readonly Authority Authority = new();
        public readonly Feed Feed;
        public readonly ResourceLimits Limits;
        public readonly ProgressDefinitions Definitions;
        public readonly OwnedCleanup Cleanup = new();
        public Setup(bool success = false, bool failure = false, ResourceLimits? limits = null, ProgressDefinitions? definitions = null,
            IGameTimeBoundary? time = null)
        {
            Limits = limits ?? ExploreTests.Limits();
            Definitions = definitions ?? new([], []);
            Run = new(new RunLimits(TimeSpan.FromMilliseconds(Limits.MaxDurationMilliseconds), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), Limits.MaxActions, Limits.MaxDecisions, Limits.RecoveryDecisionLimit, 1024),
                Clock, Clock, success ? Condition() : null, failure ? Condition() : null, gameTime: time);
            Run.BeginPreparation(); Run.BeginRunning();
            Gate = new(Run, Clock, Authority, "run-1", "public objective", Limits); Feed = new(Clock);
        }
        public ValueTask<bool> Execute(Planner planner, IExploreWork work, CancellationToken token = default, Action<ProgressSummary>? record = null,
            Func<CancellationToken, ValueTask<bool>>? release = null, ExploreObservation? initial = null)
            => ExploreDriver.ExecuteRunningAsync(Run, Gate, planner, Feed, work, Definitions, Limits, initial ?? Feed.Frame(),
                release ?? (_ => ValueTask.FromResult(true)), Cleanup, token, record);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueWakeReturnsCallerCancellationToken(bool unrelatedCancellation)
    {
        var s = new Setup(); using var cancel = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource(); unrelated.Cancel();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Feed.WaitOverride = token =>
        {
            entered.TrySetResult();
            return new(unrelatedCancellation ? Task.FromCanceled(unrelated.Token) : Task.Delay(Timeout.Infinite, token));
        };
        // Exercise the real queue/source race directly, independently of which
        // asynchronous winner the higher-level monitor happens to observe first.
        var feedType = typeof(ExploreDriver).GetNestedType("Feed", System.Reflection.BindingFlags.NonPublic)!;
        var feed = (IRunObservationFeed)Activator.CreateInstance(feedType, s.Feed, s.Run,
            (Action<ProgressObservation>)(_ => { }), (Func<TimeSpan?>)(() => null))!;
        // Queue wakes also inspect the real approved operation's Goal closure.
        var request = s.Gate.Begin(s.Feed.Frame().Public)!;
        var response = await new Planner(_ => Action()).DecideAsync(request.CopyInput(), default);
        var approved = Assert.IsType<ApprovedDecision>(s.Gate.Adopt(request, response.CompletedJson!).Approved);
        using var calls = new ExploreCalls(approved);
        feedType.GetField("Calls")!.SetValue(feed, calls);
        var wait = feed.WaitForChangeAsync(cancel.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        if (!unrelatedCancellation)
        {
            cancel.Cancel();
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
            Assert.Equal(cancel.Token, exception.CancellationToken);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<RunFailureException>(() => wait);
            Assert.Equal(RunReason.ExecutionError, exception.Cause.Reason);
            Assert.Equal(RunOrigin.Host, exception.Cause.Origin);
            Assert.Equal(unrelated.Token, Assert.IsAssignableFrom<OperationCanceledException>(exception.InnerException).CancellationToken);
        }
    }
    [Theory]
    [InlineData(false, 999)]
    [InlineData(false, 1000)]
    [InlineData(true, 999)]
    [InlineData(true, 1000)]
    public void FinalDecisionDeadlineDistinguishesUnsentDispatchFromSentCompletion(bool alreadySent, int atMilliseconds)
    {
        var s = new Setup(success: true, limits: Limits(decisions: 1, recovery: 1));
        var request = s.Gate.Begin(s.Feed.Frame().Public)!;
        Assert.True(s.Gate.ConfirmResponse(request));
        var json = Encoding.UTF8.GetBytes(ContractJson.Serialize(new PlannerDecisionDocument(
            "run-1", request.DecisionRequestId, request.CopyInput().BasedOnObservationId, Action())));
        var approved = s.Gate.Adopt(request, json).Approved!;
        Assert.NotNull(approved);
        var originalDeadline = approved.Deadline;
        Assert.Equal(TimeSpan.FromMilliseconds(1000), approved.ResultDeadline);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), originalDeadline);
        if (alreadySent)
        {
            Assert.Equal(PlannerFeedbackCode.Approved, approved.BeginDispatch(0));
            approved.ConfirmSent(0);
        }
        s.Clock.At(atMilliseconds);
        if (!alreadySent)
        {
            Assert.Equal(atMilliseconds < 1000 ? PlannerFeedbackCode.Approved : PlannerFeedbackCode.ResponseClosed,
                approved.BeginDispatch(0));
            if (atMilliseconds < 1000) approved.ConfirmSent(0);
        }
        if (atMilliseconds < 1000)
        {
            Assert.True(approved.ConfirmResult());
            Assert.Null(s.Run.Evaluate(Unit(false), s.Clock.Elapsed));
            s.Clock.At(1999);
            Assert.Null(s.Run.Evaluate(Unit(false), s.Clock.Elapsed));
            Assert.Equal(originalDeadline, approved.Deadline); // No rebased final opportunity.
            s.Clock.At(2000);
        }
        else Assert.False(approved.ConfirmResult());
        s.Run.Evaluate(Unit(false), s.Clock.Elapsed);
        Assert.Equal(alreadySent && atMilliseconds == 1000 ? RunReason.ActionUnconfirmed : RunReason.DecisionsExhausted,
            s.Run.Primary!.Cause.Reason);
        Assert.Equal(alreadySent || atMilliseconds < 1000 ? 1 : 0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(1, s.Run.Budget.Snapshot.Decisions);
        Assert.False(s.Run.GoalVerified);
        Assert.Contains(s.Run.Events, e => e.Reason == RunReason.DecisionsExhausted);
        if (!alreadySent || atMilliseconds < 1000) Assert.Contains(s.Run.Events, e => e.Reason == RunReason.WaitExpired);
        Assert.DoesNotContain(s.Run.Events, e => e.Reason is RunReason.MaxDuration or RunReason.PlannerTimeout);
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, approved.BeginDispatch(0));
        Assert.Null(s.Gate.Begin(s.Feed.Frame().Public)); // No retry or refund after closure.
    }

    [Theory]
    [InlineData(true, "goal")]
    [InlineData(false, "goal")]
    [InlineData(true, "expires")]
    [InlineData(false, "expires")]
    [InlineData(true, "cancel")]
    [InlineData(false, "cancel")]
    public async Task FinalBudgetWindowRetainsOriginalDeadlineForDelayedGoal(bool finalAction, string outcome)
    {
        var s = new Setup(success: true, limits: Limits(actions: finalAction ? 1 : 30, decisions: finalAction ? 30 : 1, recovery: 1));
        var planner = new Planner(_ => Action()); int completed = 0;
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Feed.WaitOverride = token =>
        {
            if (Volatile.Read(ref completed) != 0 && s.Run.NextRealEvaluationAt == TimeSpan.FromSeconds(2))
                waiting.TrySetResult();
            return new ValueTask(change.Task.WaitAsync(token));
        };
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); return new ExploreSend<bool>(true, true); }, token);
            Volatile.Write(ref completed, 1); return new(ExploreWorkStatus.Completed, true);
        });
        using var cancellation = new CancellationTokenSource();
        var execution = s.Execute(planner, work, cancellation.Token).AsTask();
        var first = await Task.WhenAny(execution, waiting.Task).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(first == waiting.Task, "Observation opportunity closed: " + s.Run.Primary?.Cause.Reason);
        Assert.Equal(TimeSpan.FromSeconds(2), s.Run.NextRealEvaluationAt);
        s.Feed.Goal = outcome == "goal";
        s.Clock.At(outcome == "expires" ? 2000 : 300);
        if (outcome == "cancel") cancellation.Cancel();
        change.TrySetResult();
        Assert.False(await execution.WaitAsync(TimeSpan.FromSeconds(3)));
        var expected = outcome == "goal" ? RunReason.GoalSatisfied : outcome == "cancel" ? RunReason.Cancelled :
            finalAction ? RunReason.ActionsExhausted : RunReason.DecisionsExhausted;
        Assert.True(expected == s.Run.Primary!.Cause.Reason,
            $"Expected {expected}, got {s.Run.Primary.Cause.Reason}: " + System.Text.Json.JsonSerializer.Serialize(s.Run.Exceptions));
        if (outcome == "expires") Assert.Contains(s.Run.Events, e => e.Reason == RunReason.WaitExpired);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions); Assert.Single(planner.Inputs);
    }
    [Theory]
    [InlineData(false, ResultStatus.Unverified, RunReason.ExplorationFinished)]
    [InlineData(true, ResultStatus.Failed, RunReason.SuccessUnconfirmed)]
    public async Task PlannerFinishNeverGradesMachineGoal(bool success, ResultStatus status, RunReason reason)
    {
        var s = new Setup(success); var planner = new Planner(_ => Finish());
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        Assert.True(await s.Execute(planner, work)); s.Run.Evaluate(executionComplete: true);
        Assert.Equal(status, s.Run.Primary!.Status); Assert.Equal(reason, s.Run.Primary.Cause.Reason);
        Assert.Equal(0, work.Calls); Assert.True(s.Feed.Captures >= 2);
    }
    [Fact]
    public async Task PlannerReportedStallConsumesBothBudgetsAndPrivateProgressDoesNotEnterFeedback()
    {
        var s = new Setup(); var planner = new Planner(_ => Finish("stuck"));
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(RunReason.RecoveryExhausted, s.Run.Primary!.Cause.Reason);
        Assert.Equal(RunOrigin.Budget, s.Run.Primary.Cause.Origin);
        Assert.Equal(3, s.Run.Budget.Snapshot.Decisions); Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
        Assert.Equal(3, planner.Inputs.Count);
        Assert.All(planner.Inputs, input => Assert.DoesNotContain("milestone", ContractJson.Serialize(input), StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, work.Calls);
    }

    private static ProgressDefinitions CheckpointDefinitions(bool selected)
    {
        var condition = new JsonObject
        {
            ["kind"] = "assertion", ["read"] = Read("bool"), ["quantifier"] = "one", ["operator"] = "equals",
            ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true }
        };
        return ProgressDefinitions.FromScenarioCheckpoints(new ScenarioDocument("collect", "v1", "Collect",
            new("Explore", null, null), new(5000, 10, null), null)
        {
            Checkpoints = [new("hidden-id", "hidden-label", condition, UseForStagnation: selected),
                new("review-id", "review-label", condition)]
        }, new(100, 1024));
    }

    private static async Task<(RunOutcome Outcome, BudgetSnapshot Budget)> ExploreCheckpoints(Setup s, Planner planner,
        Work work, Func<CheckpointObservation> sample, Action<ProgressSummary> record)
    {
        var run = new RunSession(s.Run.Limits, s.Clock, s.Clock, scenarioProgress: s.Definitions);
        ExploreObservation WithCheckpoints(ExploreObservation frame)
            => frame with { Run = frame.Run with { Checkpoints = sample() } };
        s.Feed.TransformCapture = WithCheckpoints;
        var initial = WithCheckpoints(s.Feed.Frame());
        var outcome = await RunExecutor.ExecuteAsync(run, s.Clock, s.Cleanup, (owner, _, _) =>
        {
            var capture = owner.ArmRunningBoundary();
            return ValueTask.FromResult(capture.Certify(capture.RequestId, s.Clock.Elapsed, initial.Run, "synchronized", true));
        }, (owner, token) => ExploreDriver.ExecuteRunningAsync(owner, new(owner, s.Clock, new Authority(), "run-1", "objective", s.Limits),
            planner, s.Feed, work, s.Definitions, s.Limits, initial, _ => ValueTask.FromResult(true), s.Cleanup, token, record));
        return (outcome, run.Budget.Snapshot);
    }

    [Fact]
    public async Task ScenarioCheckpointCatchesTransientPlannerAndHeldInputUnitsBeforeRelease()
    {
        var s = new Setup(definitions: CheckpointDefinitions(true));
        var timed = JsonNode.Parse("""{"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":100,"maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,"inputs":[{"offsetMilliseconds":0,"kind":1,"operation":1,"target":"attack"},{"offsetMilliseconds":50,"kind":1,"operation":3,"target":"attack"}]}}""")!.AsObject();
        var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var planner = new Planner(i => i == 1 ? timed : Finish()) { BeforeReply = token => new(reply.Task.WaitAsync(token)) };
        bool thinking = false, held = false;
        int waits = 0;
        s.Feed.WaitOverride = token =>
        {
            if (++waits == 1) { s.Clock.At(10); thinking = true; return ValueTask.CompletedTask; }
            if (waits == 2) { s.Clock.At(20); thinking = false; return ValueTask.CompletedTask; }
            reply.TrySetResult();
            return new(Task.Delay(Timeout.Infinite, token));
        };
        CheckpointObservation Sample()
        {
            if (held) seenHeld.TrySetResult();
            return new([new("hidden-id", Unit(thinking || held), ["state-" + s.Clock.Elapsed.Ticks]),
                new("review-id", Unit(held))]);
        }
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); held = true; s.Clock.At(30); return new ExploreSend<bool>(true, true); }, token);
            await seenHeld.Task.WaitAsync(token);
            await calls.SendAsync(1, before => { before(); held = false; s.Clock.At(80); return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        var progress = new List<ProgressSummary>();
        var (outcome, budget) = await ExploreCheckpoints(s, planner, work, Sample, progress.Add).WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(ResultStatus.Unverified, outcome.Primary.Status);
        Assert.Equal(2, budget.Actions); Assert.Equal(0, budget.RecoveryDecisions);
        Assert.False(held); Assert.Equal(1, work.Calls); Assert.Equal(2, planner.Inputs.Count);
        Assert.Collection(outcome.Checkpoints[0].Reaches,
            first => { Assert.Equal(TimeSpan.FromMilliseconds(10), first.RunElapsed); Assert.Null(first.PreviousActionNumber); },
            again => { Assert.Equal(TimeSpan.FromMilliseconds(30), again.RunElapsed); Assert.Equal(1, again.PreviousActionNumber); });
        Assert.Single(outcome.Checkpoints[1].Reaches);
        Assert.Single(progress, entry => entry.Improved);
    }

    [Theory]
    [InlineData(false, false, 0, 0)]
    [InlineData(true, false, 1, 2)]
    [InlineData(true, true, 0, 3)]
    [InlineData(true, null, 0, 3)]
    public async Task ScenarioCheckpointProgressIsOptInOnceAndPrivateThroughRecovery(bool selected, bool? initial,
        int improvements, int recoveries)
    {
        var s = new Setup(limits: Limits(stagnation: 1, repeats: 99, recovery: 5), definitions: CheckpointDefinitions(selected));
        var planner = new Planner(i => i <= 3 ? Action() : Finish());
        int sent = 0;
        CheckpointObservation Sample() => new([new("hidden-id", sent == 0
            ? initial.HasValue ? Unit(initial.Value) : new ConditionObservationUnit([]) : Unit(sent != 2)),
            new("review-id", Unit(sent == 2))]);
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before =>
            {
                before(); s.Clock.At(++sent * 10); return new ExploreSend<bool>(true, true);
            }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        var progress = new List<ProgressSummary>();
        var (outcome, budget) = await ExploreCheckpoints(s, planner, work, Sample, progress.Add);
        Assert.Equal(ResultStatus.Unverified, outcome.Primary.Status);
        Assert.Equal(improvements, progress.Count(p => p.Improved));
        Assert.Equal(recoveries, budget.RecoveryDecisions);
        Assert.Equal(initial == true ? 1 : 2, outcome.Checkpoints[0].ReachCount);
        Assert.Equal(3, outcome.Checkpoints[0].Reaches[^1].PreviousActionNumber);
        Assert.Equal(2, Assert.Single(outcome.Checkpoints[1].Reaches).PreviousActionNumber);
        Assert.All(planner.Inputs, input =>
        {
            var wire = ContractJson.Serialize(input);
            Assert.DoesNotContain("hidden-", wire); Assert.DoesNotContain("review-", wire);
            Assert.DoesNotContain("checkpoints", wire); Assert.DoesNotContain("useForStagnation", wire);
        });
    }
    [Fact]
    public async Task LostPublicBaselineIsRebuiltBeforeReplanningAndDoesNotGrantAnAction()
    {
        var s = new Setup();
        var planner = new Planner(i => i == 1 ? Action() : Finish());
        planner.BeforeReply = _ =>
        {
            if (planner.Inputs.Count == 1) s.Authority.RequiresResynchronization = true;
            return ValueTask.CompletedTask;
        };
        var rebuilds = 0;
        s.Feed.FullCapture = token =>
        {
            Assert.Single(planner.Inputs);
            Assert.Equal(1, s.Run.Budget.Snapshot.Decisions);
            s.Authority.RequiresResynchronization = false;
            rebuilds++;
            return s.Feed.CaptureAsync(token);
        };
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        Assert.True(await s.Execute(planner, work));
        Assert.Equal(1, rebuilds);
        Assert.Equal(2, planner.Inputs.Count);
        Assert.NotEqual(planner.Inputs[0].BasedOnObservationId, planner.Inputs[1].BasedOnObservationId);
        Assert.Equal("ResynchronizationRequired", Assert.Single(planner.Inputs[1].Feedback)["code"]!.GetValue<string>());
        Assert.Equal(new BudgetSnapshot(0, 0, 2, 0, 0), s.Run.Budget.Snapshot);
        Assert.Equal(0, work.Calls);
    }

    [Theory]
    [InlineData("same", RunReason.ObservationContractViolation)]
    [InlineData("reused-at-join", RunReason.ObservationContractViolation)]
    [InlineData("lost", RunReason.ExecutionError)]
    [InlineData("timeout", RunReason.WaitExpired)]
    public async Task AFailedResubscriptionHasOneFiniteWindowAndNeverReopensTheOldRequest(string mode, RunReason reason)
    {
        var s = new Setup();
        var planner = new Planner(_ => Action());
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        var stalled = new TaskCompletionSource<ExploreObservation>(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Authority.RequiresResynchronization = true;
        int attempts = 0;
        s.Feed.FullCapture = token =>
        {
            attempts++;
            if (mode == "timeout") return new(stalled.Task);
            if (mode == "same") return new(s.Feed.Frame());
            if (mode == "reused-at-join")
            {
                var old = s.Feed.Frame();
                s.Authority.RequiresResynchronization = false;
                var rebuilt = s.Feed.CaptureAsync(token);
                s.Feed.TransformCapture = _ => old;
                return rebuilt;
            }
            return s.Feed.CaptureAsync(token);
        };
        var running = s.Execute(planner, work).AsTask();
        if (mode == "timeout") s.Clock.At(2000);
        Assert.False(await running.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(reason, s.Run.Primary!.Cause.Reason);
        Assert.Equal(1, attempts);
        stalled.TrySetResult(s.Feed.Frame());
        Assert.Empty(planner.Inputs);
        Assert.Equal(0, s.Run.Budget.Snapshot.Decisions);
        Assert.Equal(0, work.Calls);
    }

    private static JsonObject Scheduled() => JsonNode.Parse("""
        {"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":0,"clock":1,
        "maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,
        "inputs":[{"offsetMilliseconds":0,"kind":2,"operation":4,"target":"KeyJ"},
         {"offsetMilliseconds":0,"kind":1,"operation":1,"target":"attack"},
         {"offsetMilliseconds":0,"kind":2,"operation":5,"target":"KeyJ"}]}}
        """)!.AsObject();

    [Theory]
    [InlineData("approved")]
    [InlineData("late")]
    [InlineData("unsent")]
    [InlineData("partial")]
    [InlineData("goal")]
    public async Task GuaSchedulerRunsOnlyTheApprovedSegmentWithNeutralCleanup(string mode)
    {
        var s = new Setup(success: mode == "goal");
        var host = new ReplayTests.SimulationHost();
        var timing = s.Authority.Timing = new GuaTimedExplore(host, new(1000, 0, 1000, GuaSegmentClock.Simulation, false, false));
        var proposal = Scheduled();
        if (mode == "late") host.BeforeSend = () => host.SimulationMilliseconds = 1;
        if (mode == "unsent") host.BeforeSend = () => s.Authority.CurrentTarget = false;
        if (mode == "partial") host.OnSend = () => s.Authority.CurrentTarget = false;
        if (mode == "goal")
        {
            host.OnSend = () => s.Feed.Goal = true;
            proposal["segment"]!["durationMilliseconds"] = 500;
            proposal["segment"]!["inputs"]![1]!["offsetMilliseconds"] = 500;
            proposal["segment"]!["inputs"]![2]!["offsetMilliseconds"] = 500;
        }
        var planner = new Planner(i =>
        {
            if (i == 1) return proposal;
            s.Authority.CurrentTarget = true;
            return Finish();
        });
        var done = await s.Execute(planner, new TimedExploreWork(timing.PlayAsync)).AsTask().WaitAsync(TimeSpan.FromSeconds(6));
        Assert.Equal(1, host.Begins);
        Assert.Equal(1, host.Ends);
        Assert.NotNull(timing.LastResult);
        Assert.True(timing.LastResult.NeutralConfirmed); Assert.True(timing.LastResult.CleanupSucceeded);
        Assert.Equal(mode switch { "approved" => 3, "goal" or "partial" => 1, _ => 0 }, host.Sends);
        Assert.Equal(new BudgetSnapshot(host.Sends, 0, mode is "approved" or "unsent" ? 2 : 1, 1, 0), s.Run.Budget.Snapshot);
        switch (mode)
        {
            case "approved":
                Assert.True(done); Assert.Equal(GuaSegmentOutcome.Succeeded, timing.LastResult.Outcome);
                Assert.Equal(3, host.OrdinaryReceipts); Assert.Null(s.Run.Primary);
                Assert.Equal("Confirmed", planner.Inputs[1].Feedback[^1]["code"]!.GetValue<string>());
                break;
            case "late":
                Assert.False(done); Assert.Equal(GuaSegmentOutcome.Late, timing.LastResult.Outcome);
                Assert.Equal(RunReason.ActionFailed, s.Run.Primary!.Cause.Reason);
                break;
            case "unsent":
                Assert.True(done); Assert.Null(s.Run.Primary);
                Assert.Equal("NotSent", planner.Inputs[1].Feedback[^1]["code"]!.GetValue<string>());
                break;
            case "partial":
                Assert.False(done); Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Primary!.Cause.Reason);
                AssertPartialCleanup(host);
                Assert.Equal(PlannerFeedbackCode.PartialExecution, s.Gate.Feedback[^1].Code);
                break;
            case "goal":
                Assert.False(done); Assert.Equal(RunReason.GoalSatisfied, s.Run.Primary!.Cause.Reason);
                Assert.Equal(1, host.Releases); Assert.Equal(1, host.CleanupReceipts);
                break;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task TimedAcknowledgementWithoutGuardRemainsUnconfirmedAfterCleanup(int guardedPrefix)
    {
        var s = new Setup();
        var host = new ReplayTests.SimulationHost { OmitBoundaryAt = guardedPrefix };
        var timing = s.Authority.Timing = new GuaTimedExplore(host, new(1000, 0, 1000, GuaSegmentClock.Simulation, false, false));
        var proposal = Scheduled();
        var attack = proposal["segment"]!["inputs"]![1]!;
        var attempts = guardedPrefix + 1;
        proposal["segment"]!["inputs"] = new JsonArray(Enumerable.Range(0, attempts).Select(_ => attack.DeepClone()).ToArray());
        var planner = new Planner(_ => proposal);
        var done = await s.Execute(planner, new TimedExploreWork(timing.PlayAsync)).AsTask().WaitAsync(TimeSpan.FromSeconds(6));
        Assert.False(done);
        Assert.Single(planner.Inputs);
        Assert.Equal(attempts, host.Sends);
        Assert.Equal(new BudgetSnapshot(attempts, 0, 1, 1, 0), s.Run.Budget.Snapshot);
        Assert.Equal(guardedPrefix, host.OrdinaryReceipts);
        Assert.Equal(1, host.Ends);
        Assert.True(host.Releases > 0);
        Assert.Equal(host.Releases, host.CleanupReceipts);
        Assert.True(timing.LastResult!.CleanupSucceeded && timing.LastResult.NeutralConfirmed);
        Assert.Equal((RunReason.ActionUnconfirmed, RunOrigin.Host, PlannerFeedbackCode.SentUnconfirmed),
            (s.Run.Primary!.Cause.Reason, s.Run.Primary.Cause.Origin, s.Gate.Feedback[^1].Code));
        Assert.DoesNotContain(s.Gate.Feedback, entry => entry.Code == PlannerFeedbackCode.Confirmed);
    }

    private static void AssertPartialCleanup(ReplayTests.SimulationHost host)
    {
        // Gua never polls between same-offset sends. An outstanding ordinary
        // receipt at refusal requires a second neutralization after it settles.
        Assert.Equal(1, host.OrdinaryReceipts);
        Assert.Equal(2, host.Releases);
        Assert.Equal(2, host.CleanupReceipts);
    }

    [Theory]
    [InlineData("receipt")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task RefusedSegmentStillMonitorsTheOriginalWindowUntilCleanupOrInterruption(string stop)
    {
        var s = new Setup();
        using var cancel = new CancellationTokenSource();
        var host = new ReplayTests.SimulationHost { OnSend = () => s.Authority.CurrentTarget = false };
        var timing = s.Authority.Timing = new GuaTimedExplore(host, new(1000, 0, 1000, GuaSegmentClock.Simulation, false, false));
        var planner = new Planner(_ => Scheduled());
        var settling = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiptReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async ValueTask<ReplayReceipt> Playback(JsonObject proposal, IReplayCalls calls, CancellationToken token)
        {
            var result = await timing.PlayAsync(proposal, calls, token);
            receiptReady.TrySetResult();
            await deliver.Task;
            return result;
        }
        s.Feed.WaitOverride = token =>
        {
            if (s.Gate.Feedback.LastOrDefault()?.Code == PlannerFeedbackCode.TargetInvalid)
                settling.TrySetResult(s.Run.NextRealEvaluationAt);
            return new(Task.Delay(Timeout.Infinite, token));
        };
        var driver = s.Execute(planner, new TimedExploreWork(Playback), cancel.Token).AsTask();
        try
        {
            var first = await Task.WhenAny(driver, settling.Task).WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Same(settling.Task, first);
            Assert.Equal(TimeSpan.FromMilliseconds(1000), await settling.Task);
            await receiptReady.Task.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.False(driver.IsCompleted);
            Assert.Equal(1, host.Sends); Assert.Equal(1, host.Ends);
            AssertPartialCleanup(host);
            if (stop == "timeout") s.Clock.At(1000);
            else if (stop == "cancel") cancel.Cancel();
            else deliver.TrySetResult();
            Assert.False(await driver.WaitAsync(TimeSpan.FromSeconds(6)));
            Assert.Contains(s.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
            if (stop == "timeout") Assert.Contains(s.Run.Events, e => e.Reason == RunReason.WaitExpired);
            if (stop == "cancel") Assert.Contains(s.Run.Events, e => e.Reason == RunReason.Cancelled);
            Assert.Equal(PlannerFeedbackCode.PartialExecution, s.Gate.Feedback[^1].Code);
            Assert.Single(planner.Inputs);
            Assert.Equal(new BudgetSnapshot(1, 0, 1, 1, 0), s.Run.Budget.Snapshot);
        }
        finally { deliver.TrySetResult(); }
    }

    [Fact]
    public async Task GoalDuringRejectedSuffixCannotConfirmThePartialSegment()
    {
        var s = new Setup(success: true);
        var request = s.Gate.Begin(s.Feed.Frame().Public)!;
        var reply = await new Planner(_ => Scheduled()).DecideAsync(request.CopyInput(), default);
        var decision = Assert.IsType<ApprovedDecision>(s.Gate.Adopt(request, reply.CompletedJson!).Approved);
        Assert.Equal(PlannerFeedbackCode.Approved, decision.BeginDispatch(0));
        decision.ConfirmSent(0);
        s.Authority.CurrentTarget = false;
        Assert.Equal(PlannerFeedbackCode.TargetInvalid, decision.BeginDispatch(1));
        Assert.Equal([DeliveryState.Sent, DeliveryState.NotSent, DeliveryState.NotSent], decision.Deliveries);
        Assert.Null(s.Gate.Begin(s.Feed.Frame().Public));
        s.Authority.CurrentTarget = true;
        Assert.Equal(PlannerFeedbackCode.ResponseClosed, decision.BeginDispatch(1));
        Assert.Null(s.Run.Evaluate(Unit(true), s.Clock.Elapsed));
        Assert.True(decision.DispatchClosedByGoal);
        Assert.False(decision.ConfirmResult());
        Assert.Equal(PlannerFeedbackCode.PartialExecution, decision.Complete());
        Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Evaluate()!.Cause.Reason);
    }

    [Theory]
    [InlineData("missing-up", "InputBoundaryInvalid")]
    [InlineData("short-lease", "InputBoundaryInvalid")]
    [InlineData("other-clock", "ClockUnsupported")]
    [InlineData("same-tick", "ClockUnsupported")]
    [InlineData("application-time", "ClockUnsupported")]
    public async Task GuaRejectsAnOpenHoldOrUnsupportedClockBeforeAnyReservation(string mutation, string rejection)
    {
        var s = new Setup();
        var host = new ReplayTests.SimulationHost();
        var timing = s.Authority.Timing = new GuaTimedExplore(host, new(1000, 0, 1000, GuaSegmentClock.Simulation, false, false));
        var proposal = Scheduled(); var segment = proposal["segment"]!;
        switch (mutation)
        {
            case "missing-up": segment["inputs"]!.AsArray().RemoveAt(2); break;
            case "short-lease": segment["inputs"]![0]!["leaseMilliseconds"] = 1000; break;
            case "other-clock": segment["clock"] = 0; break;
            case "same-tick": segment["requireSameTickApplication"] = true; break;
            case "application-time": segment["requireApplicationTimes"] = true; break;
        }
        var planner = new Planner(i => i == 1 ? proposal : Finish());
        Assert.True(await s.Execute(planner, new TimedExploreWork(timing.PlayAsync)));
        Assert.Equal(rejection, Assert.Single(planner.Inputs[1].Feedback)["code"]!.GetValue<string>());
        Assert.Equal(new BudgetSnapshot(0, 0, 2, 0, 0), s.Run.Budget.Snapshot);
        Assert.Equal(0, host.Begins); Assert.Equal(0, host.Sends); Assert.Null(timing.LastResult);
    }

    [Fact]
    public async Task RefusalAfterPartOfASegmentKeepsTerminalFeedbackAndNeverReplans()
    {
        var s = new Setup();
        var planner = new Planner(_ => JsonNode.Parse("""
            {"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":50,
             "maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,
             "inputs":[{"offsetMilliseconds":0,"kind":1,"operation":1,"target":"attack"},
                       {"offsetMilliseconds":10,"kind":1,"operation":1,"target":"jump"}]}}
            """)!.AsObject());
        int sends = 0;
        var work = new Work(async (_, calls, token) =>
        {
            for (int i = 0; i < 2; i++)
                await calls.SendAsync(i, before =>
                {
                    s.Authority.CurrentTarget = i == 0;
                    before(); sends++;
                    return new ExploreSend<bool>(true, true);
                }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(1, sends);
        Assert.Equal(PlannerFeedbackCode.PartialExecution, s.Gate.Feedback[^1].Code);
        Assert.Equal(Assert.Single(planner.Inputs).DecisionRequestId, s.Gate.Feedback[^1].DecisionRequestId);
        Assert.Equal(new RunEvent(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host), s.Run.Primary!.Cause);
        Assert.Equal(new BudgetSnapshot(1, 0, 1, 1, 0), s.Run.Budget.Snapshot);
    }

    [Fact]
    public async Task DispatchRefusalBeforeAnySideEffectAllowsANewDecisionWithNotSentFeedback()
    {
        var s = new Setup();
        var planner = new Planner(i => i switch { 1 => Action("purchase"), 2 => Action("other"), _ => Finish() });
        var sent = new List<string>();
        var work = new Work(async (proposal, calls, token) =>
        {
            var action = proposal["action"]!["actionId"]!.GetValue<string>();
            await calls.SendAsync(0, before =>
            {
                s.Authority.CurrentTarget = action != "purchase";
                try { before(); }
                finally { s.Authority.CurrentTarget = true; }
                sent.Add(action);
                return new ExploreSend<bool>(true, true);
            }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.True(await s.Execute(planner, work));
        Assert.Equal(["other"], sent);
        Assert.Equal(3, planner.Inputs.Count);
        var feedback = planner.Inputs[1].Feedback;
        Assert.Equal("NotSent", feedback[^1]["code"]!.GetValue<string>());
        Assert.Contains(feedback, item => item["code"]!.GetValue<string>() == "TargetInvalid");
        Assert.All(feedback, item => Assert.Equal(planner.Inputs[0].DecisionRequestId,
            item["relatedDecisionRequestId"]!.GetValue<string>()));
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
    }

    [Theory]
    [InlineData(4700, 400, 200, 0, "adopt")]
    [InlineData(0, 1000, 1000, 0, "adopt")]
    [InlineData(0, 700, 200, 150, "send")]
    [InlineData(0, 700, 200, 10, "allowed")]
    public async Task StepSegmentReservesExecutionAndCleanupOnRealClock(int at, int execution, int cleanup, int lag, string expected)
    {
        var time = new GameTime();
        var s = new Setup(time: time);
        s.Clock.At(at);
        var proposal = JsonNode.Parse("""
            {"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":200,"clock":1,
            "maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,
            "inputs":[{"offsetMilliseconds":0,"kind":1,"operation":2,"target":"right","semanticValueType":1,"value":true,"leaseMilliseconds":5000},
             {"offsetMilliseconds":200,"kind":1,"operation":3,"target":"right"}]}}
            """)!.AsObject();
        proposal["segment"]!["executionTimeoutMilliseconds"] = execution;
        proposal["segment"]!["cleanupTimeoutMilliseconds"] = cleanup;
        var request = s.Gate.Begin(s.Feed.Frame().Public)!;
        var reply = await new Planner(_ => proposal).DecideAsync(request.CopyInput(), default);
        var admission = s.Gate.Adopt(request, reply.CompletedJson!);
        if (expected == "adopt")
        {
            Assert.Equal(PlannerFeedbackCode.BudgetDenied, admission.Code);
            Assert.Null(admission.Approved);
        }
        else
        {
            var decision = Assert.IsType<ApprovedDecision>(admission.Approved);
            s.Clock.At(at + lag);
            Assert.Equal(expected == "allowed" ? PlannerFeedbackCode.Approved : PlannerFeedbackCode.BudgetDenied,
                decision.BeginDispatch(0));
        }
        Assert.Equal(0, time.Ticks);
        Assert.Equal(expected == "allowed" ? 1 : 0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(expected == "allowed" ? 1 : 0, s.Run.Budget.Snapshot.ReservedActions);
    }

    [Fact]
    public async Task StepSingleWithoutAnOwnedSendCannotAdvance()
    {
        var time = new GameTime();
        var s = new Setup(time: time);
        var work = new Work((_, _, _) => ValueTask.FromResult(new ExploreReceipt(ExploreWorkStatus.Completed, true)));
        Assert.False(await s.Execute(new Planner(i => i == 1 ? Action() : Finish()), work));
        Assert.Equal(0, time.Ticks);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
    }

    [Theory]
    [InlineData(399, true)]
    [InlineData(400, false)]
    [InlineData(500, false)]
    public async Task StepInputProtectsCleanupAtReceiptAndAdvance(int receiptAt, bool expected)
    {
        var time = new GameTime();
        var s = new Setup(time: time);
        bool? accepted = null, permitted = null;
        bool cleanup = false;
        var result = await StepInput.ExecuteAsync(s.Run, s.Clock, s.Feed, TimeSpan.FromMilliseconds(600),
            async (window, calls, token) =>
            {
                Assert.Equal(TimeSpan.FromSeconds(1), window);
                try
                {
                    s.Clock.At(150); // preflight and delayed start
                    await calls.SendTimedAsync(0, begin => { begin(() => { }); return new ReplaySend<bool>(true, true); }, token);
                    accepted = (await calls.PollAsync(0, () => { s.Clock.At(receiptAt); return (true, true, true); }, token)).Found;
                    permitted = await calls.ReadAsync(() =>
                    {
                        try { calls.VerifyStepBoundary(); return true; }
                        catch (InvalidOperationException) { return false; }
                    }, token);
                    if (accepted != true || permitted != true) return new(ReplayReceiptStatus.Unconfirmed, 0, false);
                    await time.StepAsync(token);
                    await calls.SendTimedAsync(1, begin => { begin(() => { }); return new ReplaySend<bool>(true, true); }, token);
                    await calls.PollAsync(1, () => (true, true, true), token);
                    return new(ReplayReceiptStatus.Succeeded, 2, true);
                }
                finally { cleanup = true; }
            }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(cleanup);
        Assert.Equal(expected, accepted);
        Assert.Equal(expected, permitted);
        Assert.Equal(expected, result);
        Assert.Equal(expected ? 10 : 0, time.Ticks);
        Assert.Equal(expected ? 2 : 1, s.Run.Budget.Snapshot.Actions);
    }

    [Theory]
    [InlineData(399, true)]
    [InlineData(400, false)]
    public async Task TimedSendRejectionRequiresOwnerAdoption(int receiptAt, bool expected)
    {
        var time = new GameTime();
        var s = new Setup(time: time);
        var confirmed = false;
        var result = await StepInput.ExecuteAsync(s.Run, s.Clock, s.Feed, TimeSpan.FromMilliseconds(600),
            async (_, calls, token) =>
            {
                await calls.SendTimedAsync(0, begin =>
                {
                    begin(() => { });
                    s.Clock.At(receiptAt);
                    return new ReplaySend<bool>(false, false) { ConfirmRejection = () => confirmed = true };
                }, token);
                return new(confirmed ? ReplayReceiptStatus.Failed : ReplayReceiptStatus.Unconfirmed, 0, true);
            }, default).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result);
        Assert.Equal(expected, confirmed);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(0, time.Ticks);
        Assert.Equal(expected ? RunReason.ActionFailed : RunReason.ActionUnconfirmed, s.Run.Primary!.Cause.Reason);
    }

    [Fact]
    public async Task ExploreAdoptsTimedRejectionWithoutReplanningOrCountingTheSuffix()
    {
        var s = new Setup();
        s.Authority.Timing = new GuaTimedExplore(new ReplayTests.SimulationHost(),
            new(1000, 0, 1000, GuaSegmentClock.Simulation, false, false));
        var planner = new Planner(_ => Scheduled());
        var confirmed = false;
        async ValueTask<ReplayReceipt> Playback(JsonObject decision, IReplayCalls calls, CancellationToken token)
        {
            await calls.SendTimedAsync(0, begin =>
            {
                begin(() => { });
                return new ReplaySend<bool>(false, false) { ConfirmRejection = () => confirmed = true };
            }, token);
            return new(confirmed ? ReplayReceiptStatus.Failed : ReplayReceiptStatus.Unconfirmed, 0, false);
        }
        Assert.False(await s.Execute(planner, new TimedExploreWork(Playback)).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(confirmed);
        Assert.Single(planner.Inputs);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(RunReason.ActionFailed, s.Run.Primary!.Cause.Reason);
    }

    private sealed class GameTime : IGameTimeBoundary
    {
        public GameTimeSettings Settings { get; } = new(GameTimeSettings.Step, 10, RequiredScope: ["gameLogic"]);
        public bool Active => true;
        public int? TickUs => 20000;
        public int Ticks { get; private set; }
        public Func<CancellationToken, ValueTask>? OnStep;
        public async ValueTask StepAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (OnStep is not null) await OnStep(token);
            Ticks += Settings.StepTicks!.Value;
        }
    }

    [Theory]
    [InlineData("complete", RunReason.GoalSatisfied)]
    [InlineData("failed", RunReason.ExecutionError)]
    [InlineData("expired", RunReason.WaitExpired)]
    public async Task StepWaitMustSettleBeforeGoal(string result, RunReason expected)
    {
        var time = new GameTime();
        var s = new Setup(success: true, time: time);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.OnStep = token =>
        {
            s.Feed.Goal = true;
            started.TrySetResult();
            return new(finish.Task.WaitAsync(token));
        };
        var afterGoal = false;
        s.Feed.WaitOverride = token =>
        {
            if (!s.Run.GoalVerified) return new(started.Task.WaitAsync(token));
            afterGoal = true;
            if (result == "failed") finish.TrySetException(new IOException("step failed"));
            else if (result == "expired") s.Clock.At(2000);
            else finish.TrySetResult();
            return new(Task.Delay(Timeout.Infinite, token));
        };
        var planner = new Planner(_ => new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = 200 });
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        Assert.False(await s.Execute(planner, work).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(afterGoal);
        Assert.Equal(expected, s.Run.Primary!.Cause.Reason);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(1, s.Run.Budget.Snapshot.Decisions);
        Assert.Equal(result == "complete" ? 10 : 0, time.Ticks);
    }

    [Theory]
    [InlineData(40)]
    [InlineData(720)]
    public async Task StepWaitAndSingleActionIgnorePlannerLatencyAndNeverWaitForThePausedClock(int delay)
    {
        var time = new GameTime();
        var s = new Setup(time: time);
        var boundaries = new List<int>();
        var planner = new Planner(i =>
        {
            boundaries.Add(time.Ticks);
            s.Clock.At(i * delay);
            return i switch
            {
                1 => new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = 200 },
                2 => Action("right"),
                _ => Finish()
            };
        });
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        var passed = await s.Execute(planner, work).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(passed, $"cause={s.Run.Primary} at={s.Clock.Elapsed} ticks={time.Ticks}");
        Assert.Equal([0, 10, 20], boundaries);
        Assert.Equal(1, work.Calls);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(3, s.Run.Budget.Snapshot.Decisions);
        Assert.All(planner.Inputs, input => Assert.DoesNotContain("timeControl", ContractJson.Serialize(input)));
    }

    [Theory]
    [InlineData("duration")]
    [InlineData("clock")]
    [InlineData("override")]
    public async Task TimeControlMismatchCannotReserveInputsOrChangePolicy(string kind)
    {
        var time = new GameTime();
        var s = new Setup(time: time);
        var proposal = kind == "clock" ? Scheduled() :
            new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = kind == "override" ? 200 : 201 };
        if (kind == "override") proposal["timeControl"] = new JsonObject { ["mode"] = "real-time" };
        var planner = new Planner(i => i == 1 ? proposal : Finish());
        Assert.True(await s.Execute(planner, new Work((_, _, _) => throw new InvalidOperationException())));
        var rejection = Assert.Single(planner.Inputs[1].Feedback)["code"]!.GetValue<string>();
        if (kind != "override") Assert.Equal("ClockUnsupported", rejection);
        Assert.Equal(0, time.Ticks);
        Assert.Equal(GameTimeSettings.Step, time.Settings.Mode);
        Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
    }

    [Fact]
    public void TimeControlCliPreservesLegacyDefaultsAndOnlyAllowsBoundedApprovedHolds()
    {
        var goal = new JsonObject
        {
            ["kind"] = "assertion", ["read"] = Read("bool"), ["quantifier"] = "one", ["operator"] = "equals",
            ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true }
        };
        var scenario = new ScenarioDocument("s", "v1", "Test", new("Move", goal, null), new(5000, 2, ["right"]), null);
        var env = new EnvironmentDocument("env", "fixture", new("ws://127.0.0.1:7000", null),
            "Debug", Limits(), new(["right"], false, [Read("bool")]), new("recent", "onFailure"), null);
        Assert.Equal(GameTimeSettings.Real, GameTimeOptions.ResolveRuntime(env, []).Mode);
        var opts = new Dictionary<string, List<string>> { ["--time-mode"] = ["step-based"], ["--step-ticks"] = ["10"],
            ["--time-scope"] = ["gameLogic,timers"], ["--hold-action"] = ["right"] };
        var settings = GameTimeOptions.ResolveRuntime(env, opts);
        Assert.Equal(10, settings.StepTicks);
        Assert.Equal(["gameLogic", "timers"], settings.RequiredScope);
        Assert.Equal(GameInputVerb.Hold, GameInputSequence.Resolve(scenario, env, opts).Verb);
        Assert.Throws<InvalidDataException>(() => GameTimeOptions.ResolveRuntime(env with { TimeControl = settings }, opts));
        var player = env with { Profile = "Player" };
        var automatic = GameTimeOptions.ResolveRuntime(player, opts);
        Assert.Equal(GameTimeSettings.Step, automatic.Mode);
        Assert.Null(automatic.ControlPort); // Allocation belongs to the local launch, never the Scenario.
        Assert.Equal(GameInputVerb.Hold, GameInputSequence.Resolve(scenario, player, opts).Verb);
        opts["--time-control-port"] = ["7001"];
        Assert.Equal(7001, GameTimeOptions.ResolveRuntime(player, opts).ControlPort);
        opts["--time-control-port"] = ["7000"];
        Assert.Equal("TimeControlPortConflict", Assert.Throws<InvalidDataException>(
            () => GameTimeOptions.ResolveRuntime(player, opts)).Message);
        opts.Remove("--time-control-port");
        opts["--network-profile"] = ["device.json"];
        Assert.Equal("TimeControlHostRequired", Assert.Throws<InvalidDataException>(
            () => GameTimeOptions.ResolveRuntime(player, opts)).Message);
        opts[GameTimeOptions.ControlProfile] = ["control.json"];
        Assert.Equal(GameTimeSettings.Step, GameTimeOptions.ResolveRuntime(player, opts).Mode);
        opts["--time-control-port"] = ["7001"];
        Assert.Throws<InvalidDataException>(() => GameTimeOptions.ResolveRuntime(player, opts));
        opts.Remove("--time-control-port");
        opts.Remove(GameTimeOptions.ControlProfile);
        opts.Remove("--network-profile");
        Assert.Throws<InvalidDataException>(() => GameInputSequence.Resolve(scenario, env with { Limits = Limits(actions: 1) }, opts));
        opts["--hold-action"] = ["left"];
        Assert.Throws<InvalidDataException>(() => GameInputSequence.Resolve(scenario, env, opts));
        opts["--time-scale"] = ["0.5"];
        Assert.Throws<InvalidDataException>(() => GameTimeOptions.ResolveRuntime(env, opts));
        opts.Remove("--step-ticks");
        opts["--time-mode"] = ["slow-motion"];
        Assert.Equal(.5, GameTimeOptions.ResolveRuntime(env, opts).Scale);
        opts["--time-scale"] = ["NaN"];
        Assert.Throws<InvalidDataException>(() => GameTimeOptions.ResolveRuntime(env, opts));
    }

    [Fact]
    public async Task SentActionUsesOwnerGateAndNormalConfirmationBeforeNextPlannerDecision()
    {
        var s = new Setup(); int sends = 0;
        var planner = new Planner(i => i == 1 ? Action() : Finish());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); sends++; return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.True(await s.Execute(planner, work));
        Assert.Equal(1, sends); Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(1, work.Confirmations);
        Assert.Contains(planner.Inputs[1].Feedback, x => x["code"]!.GetValue<string>() == "Confirmed");
    }
    [Fact]
    public async Task UnconfirmedSentActionStopsWithoutResendAndPreservesHostOrigin()
    {
        var s = new Setup(); var planner = new Planner(_ => Action()); int sends = 0;
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); sends++; return new ExploreSend<bool>(true, false); }, token);
            return new(ExploreWorkStatus.Unconfirmed, false);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(1, sends); Assert.Single(planner.Inputs);
        Assert.Equal(0, work.Confirmations);
        Assert.Equal(PlannerFeedbackCode.SentUnconfirmed, s.Gate.Feedback[^1].Code);
        Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Primary!.Cause.Reason); Assert.Equal(RunOrigin.Host, s.Run.Primary.Cause.Origin);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_ui_reply_cannot_stop_the_explore_deadline(bool poll)
    {
        var s = new Setup();
        var planner = new Planner(_ => Action());
        await GuaRunArtifactsTests.CheckBlockedClick(s.Run, poll, () => s.Clock.At(1000), (click, progress) =>
        {
            var work = new Work(async (_, calls, token) =>
            {
                await calls.SendGuardedAsync(0, progress.Published, before =>
                {
                    var reply = click.Click("load", before, token);
                    return new ExploreSend<bool>(true, reply.RequestId.HasValue);
                }, token);
                await calls.PollGuardedAsync(click.Poll, token);
                return new(ExploreWorkStatus.Unconfirmed, true);
            });
            return s.Execute(planner, work).AsTask();
        });
        Assert.Single(planner.Inputs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(999)]
    public async Task An_on_time_failed_receipt_is_confirmed_once_and_still_fails_the_run(int receiptAt)
    {
        var s = new Setup();
        var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); return new ExploreSend<bool>(true, true); }, token);
            s.Clock.At(receiptAt);
            return new(ExploreWorkStatus.Failed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Single(planner.Inputs);
        Assert.Equal(1, work.Confirmations);
        Assert.Equal(RunReason.ActionFailed, s.Run.Primary!.Cause.Reason);
        Assert.DoesNotContain(s.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
    }

    [Theory]
    [InlineData(ExploreWorkStatus.Completed)]
    [InlineData(ExploreWorkStatus.Failed)]
    public async Task HostReplyAtTheDeadlineCannotPublishAConfirmedExploreReceipt(ExploreWorkStatus status)
    {
        var s = new Setup();
        var planner = new Planner(i => i == 1 ? Action() : Finish());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); return new ExploreSend<bool>(true, true); }, token);
            s.Clock.At(1000);
            return new(status, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Single(planner.Inputs);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(0, work.Confirmations);
        Assert.Contains(s.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
        Assert.Contains(s.Run.Events, e => e.Reason == RunReason.WaitExpired);
    }
    [Fact]
    public async Task WholeWaitFinishesBeforePlannerReportedRecoveryCanStart()
    {
        var s = new Setup(); var planner = new Planner(i => i == 1
            ? new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = 500 } : Finish("stuck"));
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Clock.TimerRegistered = due => { if (due == TimeSpan.FromMilliseconds(500)) started.TrySetResult(); };
        var task = s.Execute(planner, work).AsTask();
        // The Planner runs independently of the serialized monitor. Advance
        // the test clock only once the actual approved wait has started.
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(planner.Inputs); Assert.False(task.IsCompleted);
        s.Clock.At(499); Assert.Single(planner.Inputs); Assert.False(task.IsCompleted);
        s.Clock.At(500); Assert.False(await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(RunReason.RecoveryExhausted, s.Run.Primary!.Cause.Reason);
        Assert.Equal(4, planner.Inputs.Count); Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
    }
    [Fact]
    public async Task SuccessfulLastAllowedActionKeepsMachineGoalAndFailureOverridesSuccess()
    {
        foreach (bool failure in new[] { false, true })
        {
            var s = new Setup(success: true, failure: true, limits: Limits(actions: 1));
            var planner = new Planner(_ => Action());
            var work = new Work(async (_, calls, token) =>
            {
                await calls.SendAsync(0, before => { before(); s.Feed.Goal = true; s.Feed.Failure = failure; return new ExploreSend<bool>(true, true); }, token);
                return new(ExploreWorkStatus.Completed, true);
            });
            Assert.False(await s.Execute(planner, work));
            Assert.Equal(failure ? RunReason.FailureCondition : RunReason.GoalSatisfied, s.Run.Primary!.Cause.Reason);
            Assert.Equal(1, s.Run.Budget.Snapshot.Actions); Assert.Single(planner.Inputs);
        }
    }
    [Fact]
    public async Task InvalidPlannerProposalsStayFiniteAndDoNotStartHostWork()
    {
        var s = new Setup(limits: Limits(decisions: 2)); var planner = new Planner(_ => new JsonObject { ["kind"] = "restart" });
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        Assert.False(await s.Execute(planner, work)); Assert.Equal(2, planner.Inputs.Count); Assert.Equal(0, work.Calls);
        Assert.Equal(RunReason.PlannerOutputInvalid, s.Run.Primary!.Cause.Reason);
    }
    [Fact]
    public async Task InvalidPublicObservationStopsAsAContractViolationBeforeOpeningARequest()
    {
        var s = new Setup();
        var frame = s.Feed.Frame();
        frame.Public.Observation["profile"] = "Debug";
        var planner = new Planner(_ => Action());
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        Assert.False(await s.Execute(planner, work, initial: frame));
        Assert.Equal(RunReason.ObservationContractViolation, s.Run.Primary!.Cause.Reason);
        Assert.Equal(RunOrigin.Contract, s.Run.Primary.Cause.Origin);
        Assert.Empty(planner.Inputs);
        Assert.Equal(0, s.Run.Budget.Snapshot.Decisions);
        Assert.Equal(0, work.Calls);
    }

    [Fact]
    public async Task AlternateRouteCanImproveButCannotRefundRecoveryForTheNextStall()
    {
        var s = new Setup(limits: Limits(stagnation: 1, repeats: 100, recovery: 2), definitions: Metric());
        s.Feed.PrivateMetric = 100;
        var planner = new Planner(i => Action("route-" + i));
        var routes = new List<string>();
        var work = new Work(async (proposal, calls, token) =>
        {
            await calls.SendAsync(0, before =>
            {
                before();
                routes.Add(proposal["action"]!["actionId"]!.GetValue<string>());
                if (routes.Count == 2) s.Feed.PrivateMetric = 90;
                return new ExploreSend<bool>(true, true);
            }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(["route-1", "route-2", "route-3", "route-4"], routes);
        Assert.Equal([29L, 1L, 27L, 0L], planner.Inputs.Select(i => i.Remaining["decisions"]!.GetValue<long>()));
        Assert.Equal(RunReason.RecoveryExhausted, s.Run.Primary!.Cause.Reason);
        Assert.Equal(RunOrigin.Budget, s.Run.Primary.Cause.Origin);
        Assert.Equal(4, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(4, s.Run.Budget.Snapshot.Decisions);
        Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
    }

    [Fact]
    public async Task PrivateMetricValueAndReadNeverReachPlannerEvenDuringRecovery()
    {
        var s = new Setup(limits: Limits(stagnation: 2), definitions: Metric()); s.Feed.PrivateMetric = 739;
        var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(RunReason.RecoveryExhausted, s.Run.Primary!.Cause.Reason);
        Assert.Equal(2, s.Run.Budget.Snapshot.RecoveryDecisions);
        Assert.All(planner.Inputs, input =>
        {
            AssertPrivateMetricAbsent(JsonNode.Parse(ContractJson.Serialize(input))!);
        });
    }
    [Fact]
    public void PrivateMetricCheckAcceptsUnrelatedCorrelationIdContainingTheSameDigits()
    {
        // The original ARM failure contained these digits only inside the random request ID.
        AssertPrivateMetricAbsent(JsonNode.Parse("""{"decisionRequestId":"decision-739db86c00f74572a18530c44eea65c9-1","observation":{"reads":[]}}""")!);
    }
    [Theory]
    [InlineData("{\"observation\":{\"reads\":[{\"value\":{\"type\":\"number\",\"value\":739}}]}}")]
    [InlineData("{\"feedback\":[{\"value\":\"739\"}]}")]
    [InlineData("{\"observation\":{\"reads\":[{\"read\":{\"name\":\"hp\"}}]}}")]
    [InlineData("{\"feedback\":[{\"minImprovement\":10}]}")]
    public void PrivateMetricCheckStillRejectsLeakedValueReadOrThreshold(string leaked)
        => Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertPrivateMetricAbsent(JsonNode.Parse(leaked)!));

    private static void AssertPrivateMetricAbsent(JsonNode document)
    {
        var json = document.ToJsonString();
        // Correlation IDs are independent random strings, not metric values. Search
        // actual JSON scalar values rather than matching digits inside those IDs.
        Assert.False(ContainsPrivateValue(document), "Private metric value reached Planner input.");
        Assert.DoesNotContain("\"hp\"", json);
        Assert.DoesNotContain("minImprovement", json);

        static bool ContainsPrivateValue(JsonNode? node) => node switch
        {
            JsonObject obj => obj.Any(property => ContainsPrivateValue(property.Value)),
            JsonArray array => array.Any(ContainsPrivateValue),
            JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.Number =>
                value.TryGetValue<double>(out var number) && number == 739,
            JsonValue value when value.GetValueKind() == System.Text.Json.JsonValueKind.String =>
                value.GetValue<string>() == "739",
            _ => false
        };
    }
    [Fact]
    public async Task CancellationBeforeQueuedSendNeverInvokesTransport()
    {
        var s = new Setup(); using var cancellation = new CancellationTokenSource(); int sends = 0;
        var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            var pending = calls.SendAsync(0, before => { before(); sends++; return new ExploreSend<bool>(true, true); }, token);
            cancellation.Cancel(); await pending; return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work, cancellation.Token));
        Assert.Equal(0, sends); Assert.Equal(0, s.Run.Budget.Snapshot.Actions);
        Assert.Equal(RunReason.Cancelled, s.Run.Primary!.Cause.Reason);
    }
    [Fact]
    public async Task HostCallbackFaultRetainsOriginalEvidenceAndDoesNotBecomePlannerRetry()
    {
        var s = new Setup(); var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync<bool>(0, before => { before(); throw new IOException("private-host-failure"); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work)); Assert.Single(planner.Inputs);
        Assert.Contains(s.Run.Exceptions, x => x.Type == typeof(IOException).FullName);
        Assert.Equal(RunOrigin.Host, s.Run.Primary!.Cause.Origin);
        Assert.All(planner.Inputs, x => Assert.DoesNotContain("private-host-failure", ContractJson.Serialize(x)));
    }
    [Fact]
    public void MissingIntermediateSampleCannotJoinTwoComparableActionSequences()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(new([], []), Limits(), clock, Progress(clock, situation: Situation()));
        tracker.ObserveBoundary(Progress(clock, situation: Situation()), Action());
        tracker.ObserveBoundary(Progress(clock, situation: Situation()), Action());
        tracker.ObserveSample(Progress(clock));
        Assert.Equal(StallSignal.None, tracker.ObserveBoundary(Progress(clock, situation: Situation()), Action()).Signal);
    }
    [Fact]
    public void MidOperationMilestoneReachSurvivesLaterFalseButIsNotCountedAgain()
    {
        var clock = new Clock(); var definitions = new ProgressDefinitions([new("milestone", Condition())], []);
        var tracker = new ProgressTracker(definitions, Limits(), clock, Progress(clock, milestone: false));
        Assert.True(tracker.ObserveSample(Progress(clock, milestone: true)).Improved);
        Assert.True(tracker.ObserveBoundary(Progress(clock, milestone: false), Action()).Improved);
        Assert.False(tracker.ObserveBoundary(Progress(clock, milestone: true), Action()).Improved);
    }
    [Fact]
    public void IntermediateMetricImprovementBelongsToTheWholeActionBoundary()
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(), Limits(stagnation: 1), clock, Progress(clock, 100));
        Assert.True(tracker.ObserveSample(Progress(clock, 90)).Improved);
        var boundary = tracker.ObserveBoundary(Progress(clock, 90), Action());
        Assert.True(boundary.Improved); Assert.Equal(ExplorePhase.Exploring, boundary.Phase); Assert.Equal(StallSignal.None, boundary.Signal);
        Assert.Equal(StallSignal.ProgressNotUpdated, tracker.ObserveBoundary(Progress(clock, 90), Action()).Signal);
    }
    [Theory] [InlineData(true, false)] [InlineData(false, false)] [InlineData(true, true)] [InlineData(false, true)]
    public async Task PrivateObservationViolationAndGoalSharePrimaryArbitration(bool duringPlanner, bool milestone)
    {
        var definitions = milestone ? new ProgressDefinitions([new("milestone", Condition())], []) : Metric();
        var s = new Setup(success: true, definitions: definitions); var planner = new Planner(_ => Action());
        var invalid = new ConditionLeafObservation("scope", true, [new("target", "{\"type\":\"number\",\"value\":\"invalid\"}")]);
        s.Feed.TransformCapture = frame =>
        {
            // Inject at or after provider entry. An earlier observation can
            // legitimately close the Run before a queued backend starts.
            if (duringPlanner ? !planner.Started.Task.IsCompleted : !s.Feed.Goal) return frame;
            var progress = milestone
                ? frame.Progress with { Milestones = new Dictionary<string, ConditionObservationUnit> { ["milestone"] = new([KeyValuePair.Create("$", invalid)]) } }
                : frame.Progress with { Metrics = new Dictionary<string, ConditionLeafObservation> { ["hp"] = invalid } };
            return frame with { Run = frame.Run with { Success = Unit(true) }, Progress = progress };
        };
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); s.Feed.Goal = true; return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(RunReason.ObservationContractViolation, s.Run.Primary!.Cause.Reason);
        Assert.NotEqual(ResultStatus.Passed, s.Run.Primary.Status);
        Assert.True(s.Run.GoalVerified); Assert.Single(planner.Inputs);
        Assert.Equal(duringPlanner ? 0 : 1, work.Calls);
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public void MalformedMetricMetadataIsViolationRatherThanUnknown(bool emptyScope)
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(), Limits(), clock, Progress(clock));
        var invalid = emptyScope ? new ConditionLeafObservation("", true, []) : new ConditionLeafObservation("scope", false, [], unavailable: EvaluationCode.None);
        var frame = Progress(clock) with { Metrics = new Dictionary<string, ConditionLeafObservation> { ["hp"] = invalid } };
        Assert.True(tracker.ObserveSample(frame).ObservationViolation);
    }
    [Theory] [InlineData(EvaluationCode.Missing)] [InlineData(EvaluationCode.GetterError)] [InlineData(EvaluationCode.Gap)] [InlineData(EvaluationCode.None)]
    public void MetricTargetUnavailableCodesFollowConditionValidation(EvaluationCode code)
    {
        var clock = new Clock(); var tracker = new ProgressTracker(Metric(), Limits(), clock, Progress(clock));
        var frame = Progress(clock) with { Metrics = new Dictionary<string, ConditionLeafObservation>
            { ["hp"] = new("scope", true, [new("target", Unavailable: code)]) } };
        var sample = tracker.ObserveSample(frame);
        Assert.False(sample.Known); Assert.Equal(code == EvaluationCode.None, sample.ObservationViolation);
    }
    [Fact]
    public void MetricCannotImproveUsingAValueMarkedAsLost()
    {
        var clock = new Clock();
        var tracker = new ProgressTracker(Metric(), Limits(), clock, Progress(clock, 100));
        var frame = Progress(clock, 50);
        var contradictory = Assert.Single(frame.Metrics["hp"].Targets) with { Unavailable = EvaluationCode.Gap };
        var sample = tracker.ObserveSample(frame with { Metrics = new Dictionary<string, ConditionLeafObservation>
            { ["hp"] = new("scope", true, [contradictory]) } });
        Assert.True(sample.ObservationViolation);
        Assert.False(sample.Known);
        Assert.False(sample.Improved);
        Assert.True(tracker.ObserveBoundary(Progress(clock, 90), Action()).Improved);
    }

    [Fact]
    public async Task PrivateMilestoneTimerCapturesAttainmentWithoutInterruptingApprovedWork()
    {
        var held = PreparedCondition.Create(new JsonObject { ["kind"] = "time", ["forMilliseconds"] = 100,
            ["condition"] = new JsonObject { ["kind"] = "assertion", ["read"] = Read("bool"), ["quantifier"] = "one", ["operator"] = "equals",
                ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = true } } }, new(100, 1024));
        var s = new Setup(definitions: new([new("milestone", held)], []));
        static ConditionObservationUnit HeldUnit(bool value) => new([KeyValuePair.Create("$/condition",
            new ConditionLeafObservation("scope", true, [new("target", "{\"type\":\"bool\",\"value\":" + (value ? "true" : "false") + "}")], true))]);
        s.Feed.PrivateMilestone = HeldUnit(false);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timerRegistered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var improvement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Feed.TransformCapture = frame => { if (frame.Run.CapturedAt == TimeSpan.FromMilliseconds(10)) first.TrySetResult();
            if (frame.Run.CapturedAt == TimeSpan.FromMilliseconds(110)) attained.TrySetResult(); return frame; };
        s.Clock.TimerRegistered = due => { if (due == TimeSpan.FromMilliseconds(110)) timerRegistered.TrySetResult(); };
        var summaries = new List<ProgressSummary>(); var planner = new Planner(i => i == 1 ? Action() : Finish());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); s.Clock.At(10); s.Feed.PrivateMilestone = HeldUnit(true); return new ExploreSend<bool>(true, true); }, token);
            await finish.Task.WaitAsync(token); return new(ExploreWorkStatus.Completed, true);
        });
        var pending = s.Execute(planner, work, record: summary => { summaries.Add(summary); if (summary.Improved) improvement.TrySetResult(); }).AsTask();
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Capture notification precedes private evaluation and timer registration.
            // Advance only once the monitor is actually waiting at the hold boundary.
            await timerRegistered.Task.WaitAsync(TimeSpan.FromSeconds(5)); s.Clock.At(110);
            Assert.Same(attained.Task, await Task.WhenAny(attained.Task, Task.Delay(1000)));
            await improvement.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(pending.IsCompleted); Assert.Single(planner.Inputs);
            Assert.Contains(summaries, x => x.Improved);
            s.Clock.At(150); s.Feed.PrivateMilestone = HeldUnit(false); finish.TrySetResult();
            Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(0, s.Run.Budget.Snapshot.RecoveryDecisions); Assert.Equal(1, work.Calls);
        }
        finally { finish.TrySetResult(); if (!pending.IsCompleted) { s.Clock.At(5000); await pending.WaitAsync(TimeSpan.FromSeconds(5)); } }
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task QueueWakeContainsCancellationCallbackFaultAndRetainsLosingProviderFault(bool providerFault)
    {
        var s = new Setup(); var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); bool registered = false;
        s.Feed.WaitOverride = token =>
        {
            if (registered) return new ValueTask(Task.Delay(Timeout.Infinite, token));
            registered = true;
            token.Register(() => { if (providerFault) source.TrySetException(new InvalidDataException("actual-source")); else source.TrySetCanceled(token);
                throw new IOException("callback-diagnostic"); });
            entered.TrySetResult(); return new(source.Task);
        };
        var planner = new Planner(i => i == 1 ? Action() : Finish());
        var work = new Work(async (_, calls, token) =>
        {
            await entered.Task.WaitAsync(token);
            await calls.SendAsync(0, before => { before(); return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        var completed = await s.Execute(planner, work).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Contains(s.Run.Exceptions, x => x.Type == typeof(AggregateException).FullName);
        if (providerFault)
        {
            Assert.False(completed); Assert.Equal(RunOrigin.Host, s.Run.Primary!.Cause.Origin);
            Assert.Contains(s.Run.Exceptions, x => x.Type == typeof(InvalidDataException).FullName);
        }
        else { Assert.True(completed); Assert.Null(s.Run.Primary); Assert.Equal(1, s.Run.Budget.Snapshot.Actions); }
    }
    [Theory] [InlineData(true, true)] [InlineData(true, false)] [InlineData(false, true)] [InlineData(false, false)]
    public async Task PrivateCaptureTimestampViolationRetainsContractCauseAndOriginalException(bool duringPlanner, bool future)
    {
        var s = new Setup(success: true, definitions: Metric()); s.Clock.At(10);
        s.Feed.TransformCapture = frame =>
        {
            if (!duringPlanner && !s.Feed.Goal) return frame;
            var rejected = TimeSpan.FromMilliseconds(future ? 11 : 9);
            return frame with { Run = frame.Run with { CapturedAt = rejected, Success = Unit(true) }, Progress = frame.Progress with { CapturedAt = rejected } };
        };
        var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); s.Feed.Goal = true; return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(new RunEvent(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), s.Run.Primary!.Cause);
        Assert.NotEqual(ResultStatus.Passed, s.Run.Primary.Status);
        Assert.Contains(s.Run.Exceptions, x => x.Type == typeof(ArgumentException).FullName && x.StackTrace is not null);
        Assert.Equal(duringPlanner ? 0 : 1, work.Calls);
    }
    [Fact]
    public async Task HealthyCaptureBurstDoesNotConsumeEvidenceCapacity()
    {
        var s = new Setup(); var started = false;
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        s.Feed.WaitOverride = token => started && s.Feed.Captures < 1100
            ? ValueTask.CompletedTask : new(Task.Delay(Timeout.Infinite, token));
        s.Feed.TransformCapture = frame => { if (s.Feed.Captures >= 1100) captured.TrySetResult(); return frame; };
        var planner = new Planner(i => i == 1 ? Action() : Finish());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); started = true; return new ExploreSend<bool>(true, true); }, token);
            await captured.Task.WaitAsync(token); return new(ExploreWorkStatus.Completed, true);
        });
        Assert.True(await s.Execute(planner, work).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(s.Feed.Captures >= 1100); Assert.Null(s.Run.Primary); Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task OnGoalCancelledSuffixAllowsOnlyActualPrefixSettlement(bool attemptsSuffix)
    {
        var s = new Setup(success: true); int sends = 0;
        var decision = JsonNode.Parse("""{"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":100,"maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,"inputs":[{"offsetMilliseconds":0,"kind":1,"operation":1,"target":"attack"},{"offsetMilliseconds":1,"kind":1,"operation":3,"target":"attack"}]}}""")!.AsObject();
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); sends++; s.Feed.Goal = true; return new ExploreSend<bool>(true, true); }, token);
            while (!await calls.ReadAsync(() => s.Run.GoalVerified, token)) await Task.Yield();
            Assert.True(await calls.ReadAsync(() => s.Run.ActionsClosing, token));
            if (attemptsSuffix)
            {
                var exception = await Record.ExceptionAsync(() => calls.SendAsync(1, before =>
                    { before(); sends++; return new ExploreSend<bool>(true, true); }, token).AsTask());
                Assert.NotNull(exception); Assert.Equal("ExploreDispatchClosedByGoalException", exception.GetType().Name);
            }
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(new Planner(_ => decision), work).AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ResultStatus.Passed, s.Run.Primary!.Status); Assert.Equal(1, sends);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions); Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
        Assert.DoesNotContain(s.Run.Events, x => x.Reason == RunReason.ActionUnconfirmed);
    }
    [Fact]
    public async Task AcknowledgedSendWithoutGuardConsumesUncertainAttempt()
    {
        var s = new Setup(); var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, _ => new ExploreSend<bool>(true, true), token);
            return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(RunReason.ActionUnconfirmed, s.Run.Primary!.Cause.Reason);
        Assert.Equal(1, s.Run.Budget.Snapshot.Actions); Assert.Equal(0, s.Run.Budget.Snapshot.ReservedActions);
        Assert.Single(planner.Inputs); Assert.Equal(1, work.Calls);
    }
    [Theory]
    [InlineData(ExploreWorkStatus.Completed)]
    [InlineData(ExploreWorkStatus.Failed)]
    public async Task AdapterReceiptCannotConfirmAnUnguardedAcknowledgement(ExploreWorkStatus reported)
    {
        var time = new GameTime();
        var s = new Setup(time: time); var planner = new Planner(i => i == 1 ? Action() : Finish());
        var work = new Work(async (_, calls, token) =>
        {
            // An adapter may turn a dispatch exception into its own completion status.
            var failure = await Assert.ThrowsAsync<RunFailureException>(() =>
                calls.SendAsync(0, _ => new ExploreSend<bool>(true, true), token).AsTask());
            Assert.Equal(RunReason.ActionUnconfirmed, failure.Cause.Reason);
            return new(reported, true);
        });
        Assert.False(await s.Execute(planner, work));
        Assert.Equal(0, time.Ticks);
        Assert.Equal((RunReason.ActionUnconfirmed, PlannerFeedbackCode.SentUnconfirmed, 0),
            (s.Run.Primary!.Cause.Reason, s.Gate.Feedback[^1].Code, work.Confirmations));
        Assert.Single(planner.Inputs); Assert.Equal(1, work.Calls);
        Assert.Equal(new BudgetSnapshot(1, 0, 1, 1, 0), s.Run.Budget.Snapshot);
    }
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task UnconfirmedOwnedInputAlwaysReceivesFallbackCleanup(bool released)
    {
        var s = new Setup(); bool held = false; int releases = 0;
        var planner = new Planner(_ => Action());
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); held = true; return new ExploreSend<bool>(true, true); }, token);
            return new(ExploreWorkStatus.Unconfirmed, false);
        });
        Assert.False(await s.Execute(planner, work, release: _ => { releases++; if (released) held = false; return ValueTask.FromResult(released); }));
        var primary = s.Run.Primary;
        var outcome = await s.Cleanup.CompleteAsync(s.Run, s.Clock);
        Assert.Equal(1, releases); Assert.Equal(!released, held); Assert.Equal(primary, s.Run.Primary);
        Assert.Equal(!released, outcome.PostProcessing.Any(x => x.Reason == PostProcessingReason.InputReleaseUnconfirmed));
    }
    [Theory] [InlineData(-1)] [InlineData(1)]
    public async Task InitialPrivateTimestampIsTypedContractFailureBeforePlanner(int milliseconds)
    {
        var s = new Setup(); var frame = s.Feed.Frame(); var invalid = TimeSpan.FromMilliseconds(milliseconds);
        frame = frame with { Run = frame.Run with { CapturedAt = invalid }, Progress = frame.Progress with { CapturedAt = invalid } };
        var planner = new Planner(_ => Finish()); var work = new Work((_, _, _) => throw new InvalidOperationException());
        var failure = await Assert.ThrowsAsync<RunFailureException>(() => s.Execute(planner, work, initial: frame).AsTask());
        Assert.Equal(new RunEvent(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), failure.Cause);
        Assert.IsType<ArgumentException>(failure.InnerException); Assert.NotNull(failure.InnerException!.StackTrace);
        Assert.Empty(planner.Inputs); Assert.Equal(0, work.Calls);
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task InterruptedSendWithoutReceiptStillAttemptsOwnedRelease(bool releaseThrows)
    {
        var s = new Setup(); using var cancel = new CancellationTokenSource(); bool held = false; int releases = 0;
        var work = new Work(async (_, calls, token) =>
        {
            await calls.SendAsync(0, before => { before(); held = true; cancel.Cancel(); return new ExploreSend<bool>(true, true); }, token);
            await Task.Delay(Timeout.Infinite, token); return new(ExploreWorkStatus.Completed, true);
        });
        Assert.False(await s.Execute(new Planner(_ => Action()), work, cancel.Token, release: _ =>
        { releases++; if (releaseThrows) throw new IOException("release-fault"); held = false; return ValueTask.FromResult(true); }));
        var primary = s.Run.Primary; Assert.Equal(1, s.Run.Budget.Snapshot.Actions);
        var outcome = await s.Cleanup.CompleteAsync(s.Run, s.Clock, cancel.Token);
        Assert.Equal(1, releases); Assert.Equal(releaseThrows, held); Assert.Equal(primary, outcome.Primary);
        Assert.Equal(releaseThrows, outcome.PostProcessing.Any(x => x.Reason == PostProcessingReason.InputReleaseUnconfirmed));
    }
    [Theory] [InlineData(-1)] [InlineData(1)]
    public async Task InitialPrivateTimestampRetainsContractCauseThroughRunExecutor(int milliseconds)
    {
        var s = new Setup(); var run = new RunSession(s.Run.Limits, s.Clock, s.Clock);
        var cleanup = new OwnedCleanup(); var planner = new Planner(_ => Finish());
        var work = new Work((_, _, _) => throw new InvalidOperationException());
        var outcome = await RunExecutor.ExecuteAsync(run, s.Clock, cleanup, (_, _) => ValueTask.FromResult(true),
            (owner, token) =>
            {
                var frame = s.Feed.Frame(); var invalid = TimeSpan.FromMilliseconds(milliseconds);
                frame = frame with { Run = frame.Run with { CapturedAt = invalid }, Progress = frame.Progress with { CapturedAt = invalid } };
                return ExploreDriver.ExecuteRunningAsync(owner, new(owner, s.Clock, new Authority(), "run-1", "objective", s.Limits),
                    planner, s.Feed, work, s.Definitions, s.Limits, frame, _ => ValueTask.FromResult(true), cleanup, token);
            });
        Assert.Equal(ResultStatus.Invalid, outcome.Primary.Status);
        Assert.Equal(RunReason.ObservationContractViolation, outcome.Primary.Cause.Reason);
        Assert.Contains(outcome.Exceptions, x => x.Type == typeof(ArgumentException).FullName && x.StackTrace is not null);
        Assert.Empty(planner.Inputs);
    }
}

internal static class ExploreTestJson
{
    public static T Also<T>(this T value, Action<T> action) { action(value); return value; }
}
