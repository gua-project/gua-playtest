using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CheckpointTests
{
    private sealed class Clock(int milliseconds = 0) : IClock
    {
        public TimeSpan Elapsed { get; set; } = Ms(milliseconds);
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No wait expected");
    }
    private static TimeSpan Ms(int n) => TimeSpan.FromMilliseconds(n);
    private static readonly ConditionObservationUnit Empty = new([]);
    private static readonly AssertionOptions Options = new(100, 1024);
    private static JsonObject Condition() => JsonNode.Parse("""
        {"kind":"assertion","read":{"target":{"source":"world"},"region":"property","name":"found","valueType":{"type":"bool"}},
         "operator":"equals","expected":{"type":"bool","value":true},"quantifier":"one"}
        """)!.AsObject();
    private static ConditionObservationUnit Unit(bool value, string path = "$") => new([KeyValuePair.Create(path,
        new ConditionLeafObservation("scope", true, [new("chest", value ? """{"type":"bool","value":true}""" :
            """{"type":"bool","value":false}""")], true))]);
    private static ConditionObservationUnit Lost(EvaluationCode code, string path = "$") => new([KeyValuePair.Create(path,
        new ConditionLeafObservation("scope", false, [], unavailable: code))]);
    private static CheckpointObservation Sample(params CheckpointUnit[] items) => new(items);
    internal static ProgressDefinitions Definitions(params string[] ids) =>
        ProgressDefinitions.FromScenarioCheckpoints(new ScenarioDocument("collect", "v1", "Collect", new("Explore", null, null),
            new(5000, 10, null), null) { Checkpoints = ids.Select(id => new ScenarioCheckpointDefinition(id, "Chest", Condition())).ToArray() }, Options);

    internal static JsonObject SlowComparison() => JsonNode.Parse("""
        {"kind":"assertion","read":{"target":{"source":"world"},"region":"property","name":"text","valueType":{"type":"string"}},
         "operator":"matches","expected":{"type":"string","value":"^(a+)+$"},"quantifier":"one"}
        """)!.AsObject();

    internal static ConditionObservationUnit SlowValue() => new([KeyValuePair.Create("$", new ConditionLeafObservation("scope", true,
        [new("text", "{\"type\":\"string\",\"value\":\"" + new string('a', 20000) + "!\"}")]))]);

    private static RunSession Create(Clock real, ProgressDefinitions definitions, Clock? condition = null, bool goal = false)
        => new(new(Ms(5000), Ms(2000), Ms(1000), Ms(1000), Ms(1000), Ms(1000), 10, 10, 2, 32),
            real, condition ?? real, goal ? PreparedCondition.Create(Condition(), Options) : null, scenarioProgress: definitions);

    private static void Begin(RunSession run, Clock real, CheckpointObservation? points, Clock? condition = null)
    {
        run.BeginPreparation();
        var capture = run.ArmRunningBoundary();
        var initial = new RunObservation((condition ?? real).Elapsed, Unit(false), Empty) { Checkpoints = points };
        run.BeginRunning(capture.Certify(capture.RequestId, real.Elapsed, initial, "synchronized", true));
    }

    [Theory]
    [InlineData("AC")]
    [InlineData("CA")]
    public async Task TreasureKeepsDefinitionOrderAndActualReachOrderWithoutVideo(string order)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../fixtures/contracts"));
        var validation = await new StaticContractValidator([root]).ValidateFileAsync(Path.Combine(root, "treasure.yaml"));
        var scenario = Assert.IsType<ScenarioDocument>(validation.Document);
        var definitions = ProgressDefinitions.FromScenarioCheckpoints(scenario, Options);
        var clock = new Clock(910);
        var run = Create(clock, definitions);
        CheckpointObservation Chests(string collected, string observation)
        {
            var leaf = new ConditionLeafObservation("world", true, [new("collection",
                JsonSerializer.Serialize(new { type = "set", elementType = "string", value = collected.Select(c => c.ToString()) }))]);
            var unit = new ConditionObservationUnit([KeyValuePair.Create("$", leaf)]);
            return new(definitions.Checkpoints.Select(p => new CheckpointUnit(p.Id, unit, [observation])));
        }
        Begin(run, clock, Chests("", "state-0"));
        for (int i = 1; i <= 2; i++)
        {
            var action = run.ApproveOperation(1, Ms(1000))!;
            action.BeginDispatch(0); action.Actions!.ConfirmSent(0);
            clock.Elapsed += Ms(10);
            run.Evaluate(Empty, clock.Elapsed, checkpoints: Chests(order[..i], $"state-{i}"));
            Assert.True(action.ConfirmResult()); action.Complete();
        }
        Assert.Equal(ResultStatus.Unverified, run.Evaluate(executionComplete: true)!.Status);
        var results = run.CapturePrimary().Checkpoints;
        Assert.Equal(["chest-A", "chest-B", "chest-C"], results.Select(r => r.Id));
        Assert.Equal(CheckpointStatus.NotReached, results[1].Status);
        for (int i = 1; i <= 2; i++)
        {
            var point = results.Single(r => r.Id == "chest-" + order[i - 1]);
            Assert.Equal(CheckpointStatus.Reached, point.Status);
            var reach = Assert.Single(point.Reaches);
            Assert.Equal(Ms(10 * i), reach.RunElapsed);
            Assert.Equal(i, reach.PreviousActionNumber);
            Assert.Equal(i + 1, reach.ObservationNumber);
            Assert.Equal($"state-{i}", Assert.Single(reach.TraceObservationIds));
            Assert.False(reach.TraceReferencesIncomplete);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReacquisitionRequiresKnownFalseEvenAcrossLossAndCancellation(bool initiallyOwned)
    {
        var clock = new Clock(500);
        var run = Create(clock, Definitions("A", "B", "C", "D"));
        Begin(run, clock, Sample(new("A", Unit(initiallyOwned)), new("B", Unit(false)), new("C", Empty)));
        void Read(ConditionObservationUnit? a, bool cancel = false)
        {
            clock.Elapsed += Ms(10);
            var points = new List<CheckpointUnit> { new("B", Unit(false)), new("C", Unit(false)) };
            if (a is not null) points.Add(new("A", a));
            run.Evaluate(Empty, clock.Elapsed, cancelled: cancel, checkpoints: new(points));
        }
        Read(Unit(true)); Read(Unit(true)); Read(null); Read(Lost(EvaluationCode.Gap)); Read(Unit(true));
        Read(Unit(false)); Read(Lost(EvaluationCode.Stale)); Read(Unit(true)); Read(null, cancel: true);
        var snapshot = run.CapturePrimary();
        Assert.Equal(ResultStatus.Aborted, snapshot.Primary.Status);
        var point = snapshot.Checkpoints[0];
        Assert.Equal(initiallyOwned ? CheckpointStatus.InitiallyReached : CheckpointStatus.Reached, point.Status);
        Assert.Equal(initiallyOwned, point.InitiallyReached);
        Assert.Equal(initiallyOwned ? TimeSpan.Zero : null, point.Initial?.RunElapsed);
        Assert.Equal(initiallyOwned ? 1 : 2, point.ReachCount);
        Assert.Equal(initiallyOwned ? new[] { Ms(80) } : [Ms(10), Ms(80)], point.Reaches.Select(r => r.RunElapsed));
        Assert.Equal(initiallyOwned ? TimeSpan.Zero : Ms(10), point.FirstConfirmedAt);
        Assert.Equal(Ms(80), point.LastConfirmedAt);
        Assert.Equal(2, point.MissingSamples); Assert.Equal(2, point.UnknownSamples);
        Assert.True(point.HadGap); Assert.Equal(EvaluationCode.Stale, point.LastUnknownCode);
        Assert.Equal([Ms(30), Ms(40), Ms(70), Ms(90)], point.Losses.Select(loss => loss.RunElapsed));
        Assert.Equal([4L, 5L, 8L, 10L], point.Losses.Select(loss => loss.ObservationNumber));
        Assert.True(point.Losses[0].Missing); Assert.Null(point.Losses[0].UnknownCode);
        Assert.True(point.Losses[1].Gap); Assert.Equal(EvaluationCode.Gap, point.Losses[1].UnknownCode);
        Assert.False(point.LossHistoryTruncated);
        Assert.All(point.Reaches, reach => { Assert.Null(reach.PreviousActionNumber); Assert.True(reach.TraceReferencesIncomplete); });
        Assert.Equal(CheckpointStatus.NotReached, snapshot.Checkpoints[1].Status);
        Assert.Equal(CheckpointStatus.Indeterminate, snapshot.Checkpoints[2].Status);
        Assert.Equal(CheckpointStatus.NotEvaluated, snapshot.Checkpoints[3].Status);
        // A late delivery cannot add a reach to either the primary hook or the outcome.
        Read(Unit(false)); Read(Unit(true));
        Assert.Same(snapshot.Checkpoints, run.Finish([]).Checkpoints);
    }

    [Fact]
    public void MissingOrGappedObservationBreaksAHoldWithoutForgettingALatchedConfirmation()
    {
        var clock = new Clock();
        var hold = new JsonObject { ["kind"] = "time", ["forMilliseconds"] = 100, ["condition"] = Condition() };
        var definitions = ProgressDefinitions.FromScenarioCheckpoints(new ScenarioDocument("collect", "v1", "Collect",
            new("Explore", null, null), new(5000, 10, null), null)
            { Checkpoints = [new("A", "Hold", hold), new("B", "Hold", hold)] }, Options);
        var run = Create(clock, definitions);
        var held = Unit(true, "$/condition");
        var both = Sample(new("A", held), new("B", held));
        var gap = Sample(new CheckpointUnit("A", Lost(EvaluationCode.Gap, "$/condition")));
        Begin(run, clock, both);
        Assert.Equal(Ms(100), run.NextConditionEvaluationAt);
        void Read(int ms, CheckpointObservation sample)
        {
            clock.Elapsed = Ms(ms);
            run.Evaluate(Empty, clock.Elapsed, checkpoints: sample);
        }
        Read(40, gap);
        Assert.Null(run.NextConditionEvaluationAt);
        Read(80, both); Read(100, both);
        Assert.Equal(Ms(180), run.NextConditionEvaluationAt);
        Read(180, both); Read(200, gap); Read(300, both);
        run.Evaluate(executionComplete: true);
        var results = run.CapturePrimary().Checkpoints;
        Assert.All(results, point => Assert.Equal(Ms(180), Assert.Single(point.Reaches).RunElapsed));
        Assert.True(results[0].HadGap);
        Assert.Equal(2, results[1].MissingSamples);
    }

    [Theory]
    [InlineData(false, true)] [InlineData(false, false)] [InlineData(true, true)]
    public async Task InterruptedComparisonKeepsCompletedTreesWithoutPublishingLateResults(bool initial, bool violation)
    {
        var clock = new Clock();
        var definitions = ProgressDefinitions.FromScenarioCheckpoints(new ScenarioDocument("collect", "v1", "Collect",
            new("Explore", null, null), new(5000, 10, null), null)
            { Checkpoints = [new("A", "First", Condition()), new("B", "Second", Condition()),
                new("C", "Slow", SlowComparison()), new("D", "Last", Condition())] }, new(5, 100));
        var run = Create(clock, definitions);
        if (!initial)
        {
            Begin(run, clock, Sample(new("A", Unit(false)), new("B", Unit(false)), new("D", Unit(false))));
            clock.Elapsed = Ms(50);
        }
        var points = Sample(new("A", violation ? Lost(EvaluationCode.TypeMismatch) : Unit(true)),
            new("B", Unit(true), ["completed"]), new("C", SlowValue()), new("D", Unit(true)));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var owner = Task.Factory.StartNew(() =>
        {
            var thread = Thread.CurrentThread;
            // Suspend only this evaluation inside the real regex timeout, after A and B.
            void Pause(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                if (Thread.CurrentThread == thread && e.Exception is System.Text.RegularExpressions.RegexMatchTimeoutException)
                {
                    entered.TrySetResult();
                    resume.Wait(TimeSpan.FromSeconds(5));
                }
            }
            AppDomain.CurrentDomain.FirstChanceException += Pause;
            try
            {
                if (initial) Begin(run, clock, points);
                else run.Evaluate(Empty, clock.Elapsed, checkpoints: points);
            }
            finally { AppDomain.CurrentDomain.FirstChanceException -= Pause; }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            run.Evaluate(cancelled: true);
            Assert.False(owner.IsCompleted);
            var snapshot = run.CapturePrimary();
            Assert.Equal(violation ? RunReason.ObservationContractViolation : RunReason.Cancelled, run.Primary!.Cause.Reason);
            Assert.Contains(run.Events, item => item.Reason == RunReason.Cancelled);
            Assert.Equal(violation ? 1 : 0, run.Events.Count(item => item.Reason == RunReason.ObservationContractViolation));
            var completed = snapshot.Checkpoints[1];
            var reached = initial ? Assert.IsType<CheckpointReach>(completed.Initial) : Assert.Single(completed.Reaches);
            Assert.Equal(initial ? 1 : 2, reached.ObservationNumber);
            Assert.Equal(clock.Elapsed, reached.RunElapsed);
            Assert.Equal("completed", Assert.Single(reached.TraceObservationIds));
            if (!violation) Assert.Equal(reached.ObservationNumber, Assert.Single(snapshot.Checkpoints[0].Reaches).ObservationNumber);
            resume.Set();
            await owner.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Same(snapshot.Checkpoints, run.CapturePrimary().Checkpoints);
            Assert.Equal(0, snapshot.Checkpoints[2].UnknownSamples);
            Assert.Equal(initial ? CheckpointStatus.NotEvaluated : CheckpointStatus.NotReached, snapshot.Checkpoints[3].Status);
        }
        finally { resume.Set(); await owner.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [Fact]
    public void LossEvidenceHasASeparateBoundAndReportsOmissionsInLocalOutput()
    {
        var clock = new Clock();
        var run = Create(clock, Definitions("A", "B"));
        Begin(run, clock, null);
        for (int i = 1; i < 20; i++)
        {
            clock.Elapsed = Ms(i);
            run.Evaluate(Empty, clock.Elapsed, checkpoints: Sample(new CheckpointUnit("A", Lost(EvaluationCode.Gap))));
        }
        clock.Elapsed = Ms(20);
        run.Evaluate(Empty, clock.Elapsed, checkpoints: Sample(new("A", Unit(true)), new("B", Unit(true))), cancelled: true);
        var outcome = run.Finish([]);
        var json = JsonNode.Parse(CommandOutput.Serialize("Aborted", "Cancelled",
            CommandOutput.Checkpoints(outcome, new([], []))))!["details"]!.AsArray();
        Assert.All(json, point =>
        {
            Assert.Equal("Reached", point!["status"]!.GetValue<string>());
            Assert.False(point["historyTruncated"]!.GetValue<bool>());
            Assert.Equal(20d, Assert.Single(point["reaches"]!.AsArray())!["runMilliseconds"]!.GetValue<double>());
            Assert.True(point["lossHistoryTruncated"]!.GetValue<bool>());
            Assert.Equal(4, point["omittedLosses"]!.GetValue<int>());
            var losses = point["losses"]!.AsArray();
            Assert.Equal(16, losses.Count);
            Assert.Equal(15d, losses[^1]!["conditionMilliseconds"]!.GetValue<double>());
        });
        Assert.Equal("Gap", json[0]!["losses"]![1]!["unknownCode"]!.GetValue<string>());
        Assert.True(json[1]!["losses"]![1]!["missing"]!.GetValue<bool>());
    }

    [Fact]
    public void BoundedHistoryRetainsAllTotalsAndFinalTimesAcrossDefinitions()
    {
        var clock = new Clock();
        var run = Create(clock, Definitions("A", "B"));
        CheckpointObservation Both(bool value) => Sample(new("A", Unit(value)), new("B", Unit(value)));
        Begin(run, clock, Both(false));
        for (int i = 1; i <= 72; i++)
        {
            clock.Elapsed = Ms(i);
            run.Evaluate(Empty, clock.Elapsed, checkpoints: Both(i % 2 == 1));
        }
        Assert.Equal(ResultStatus.Unverified, run.Evaluate(executionComplete: true)!.Status);
        var points = run.CapturePrimary().Checkpoints;
        Assert.Equal(32, points.Sum(p => p.Reaches.Count));
        Assert.All(points, p =>
        {
            Assert.True(p.HistoryTruncated);
            Assert.Equal(36, p.ReachCount); Assert.Equal(20, p.OmittedReaches);
            Assert.Equal(Ms(1), p.FirstConfirmedAt); Assert.Equal(Ms(71), p.LastConfirmedAt);
            Assert.Equal(Ms(31), p.Reaches[^1].RunElapsed);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RunTimeIsSeparateFromSimulationAndDelayedDelivery(bool paired)
    {
        var real = new Clock(700); var simulation = new Clock(30);
        var run = Create(real, Definitions("A"), simulation, goal: true);
        Begin(run, real, Sample(new CheckpointUnit("A", Unit(false))), simulation);
        real.Elapsed = Ms(950); simulation.Elapsed = Ms(65);
        run.Evaluate(Unit(true), Ms(50), checkpoints: new([new("A", Unit(true))], paired ? Ms(780) : null));
        var point = Assert.Single(run.CapturePrimary().Checkpoints);
        var reach = Assert.Single(point.Reaches);
        Assert.Equal(Ms(paired ? 80 : 250), reach.RunElapsed);
        Assert.Equal(!paired, reach.UsesConfirmationTime);
        Assert.Equal(Ms(20), reach.ConditionElapsed);
    }

    [Fact]
    public void MixedClockDeliveryCannotBackdateAReachOrAcceptRegressingCapturePairs()
    {
        var real = new Clock(500); var simulation = new Clock(40);
        var run = Create(real, Definitions("A"), simulation);
        Begin(run, real, Sample(new CheckpointUnit("A", Unit(false))), simulation);
        void Capture(int delivered, int? captured, bool value)
        {
            real.Elapsed = Ms(delivered); simulation.Elapsed += Ms(10);
            run.Evaluate(Empty, simulation.Elapsed, checkpoints: new([new("A", Unit(value))],
                captured.HasValue ? Ms(captured.Value) : null));
        }
        Capture(600, null, true);
        var action = run.ApproveOperation(1, Ms(1000))!;
        action.BeginDispatch(0); action.Actions!.ConfirmSent(0);
        Assert.True(action.ConfirmResult()); action.Complete();
        Capture(610, 580, false); Capture(620, 590, true);
        Capture(630, 610, false); Capture(700, 650, true);
        Capture(710, 640, false); // The paired clock itself regressed.
        Assert.Equal(RunReason.ObservationContractViolation, run.Primary!.Cause.Reason);
        var point = Assert.Single(run.CapturePrimary().Checkpoints);
        Assert.Equal([Ms(100), Ms(120), Ms(150)], point.Reaches.Select(reach => reach.RunElapsed));
        Assert.Equal([true, true, false], point.Reaches.Select(reach => reach.UsesConfirmationTime));
        // The second arrival uses confirmation time for display but its own real
        // pair still places it before the dispatch at 600 ms.
        Assert.Equal(new long?[] { null, null, 1 }, point.Reaches.Select(reach => reach.PreviousActionNumber));
        Assert.All(point.Reaches, reach => Assert.False(reach.ActionReferenceIncomplete));
    }

    [Theory]
    [InlineData(false, false)] [InlineData(true, false)]
    [InlineData(false, true)] [InlineData(true, true)]
    public void DelayedReachUsesOnlyDispatchesAtOrBeforeTheCapture(bool prior, bool separate)
    {
        var real = new Clock(100);
        var condition = separate ? new Clock(1000) : real;
        var run = Create(real, Definitions("A"), condition);
        Begin(run, real, Sample(new CheckpointUnit("A", Unit(false))), condition);
        void Send(int at)
        {
            real.Elapsed = Ms(at);
            var action = run.ApproveOperation(1, Ms(1000))!;
            action.BeginDispatch(0);
            action.Actions!.ConfirmSent(0);
            Assert.True(action.ConfirmResult());
            action.Complete();
        }
        if (prior) Send(105);
        var evidence = new CheckpointObservation([new("A", Unit(true))], separate ? Ms(110) : null);
        Send(120);
        real.Elapsed = Ms(130);
        if (separate) condition.Elapsed = Ms(1020);
        run.Evaluate(Empty, separate ? Ms(1010) : Ms(110), checkpoints: evidence, executionComplete: true);
        var reach = Assert.Single(Assert.Single(run.CapturePrimary().Checkpoints).Reaches);
        Assert.Equal(Ms(10), reach.RunElapsed);
        Assert.False(reach.UsesConfirmationTime);
        Assert.Equal(prior ? 2 : 1, run.Budget.Snapshot.Actions);
        Assert.False(reach.ActionReferenceIncomplete);
        if (prior) Assert.Equal(1, reach.PreviousActionNumber);
        else Assert.Null(reach.PreviousActionNumber);
    }

    [Fact]
    public void DispatchHistoryIsBoundedAndDoesNotInventAnActionAfterWraparound()
    {
        var clock = new Clock();
        var run = new RunSession(new(Ms(5000), Ms(2000), Ms(1000), Ms(1000), Ms(1000), Ms(1000), 50, 10, 2, 32),
            clock, clock, scenarioProgress: Definitions("early", "middle", "late"));
        Begin(run, clock, Sample(new("early", Unit(false)), new("middle", Unit(false)), new("late", Unit(false))));
        var batch = run.ApproveOperation(36, Ms(1000))!;
        batch.Actions!.ConfirmNotSent(0);
        for (var i = 1; i <= 35; i++)
        {
            clock.Elapsed = Ms(i * 5);
            batch.BeginDispatch(i);
            batch.Actions.ConfirmSent(i);
        }
        Assert.True(batch.ConfirmResult()); batch.Complete();
        Assert.Equal(35, run.Budget.Snapshot.Actions);
        void Read(int at) => run.Evaluate(Empty, Ms(at), checkpoints: Sample(
            new("early", Unit(true)), new("middle", Unit(at >= 20)), new("late", Unit(at >= 175))));
        Read(5); Read(20); Read(175);
        run.Evaluate(executionComplete: true);
        var outcome = run.Finish([]);
        var reaches = outcome.Checkpoints.Select(point => Assert.Single(point.Reaches)).ToArray();
        Assert.Equal(new long?[] { null, 4, 35 }, reaches.Select(reach => reach.PreviousActionNumber));
        Assert.Equal([true, false, false], reaches.Select(reach => reach.ActionReferenceIncomplete));
        var output = JsonNode.Parse(CommandOutput.Serialize("Unverified", "ExplorationFinished",
            CommandOutput.Checkpoints(outcome, new([], []))))!["details"]!.AsArray();
        Assert.True(output[0]!["reaches"]![0]!["actionReferenceIncomplete"]!.GetValue<bool>());
        Assert.Null(output[0]!["reaches"]![0]!["previousActionNumber"]);
    }

    [Theory]
    [InlineData(true, true)] [InlineData(true, false)] [InlineData(false, true)]
    public void UncertainDispatchNeedsBothAGuardTimestampAndAPairedCapture(bool guarded, bool paired)
    {
        var real = new Clock();
        var condition = new Clock();
        var run = Create(real, Definitions("A"), condition);
        Begin(run, real, Sample(new CheckpointUnit("A", Unit(false))), condition);
        var action = run.ApproveOperation(1, Ms(1000))!;
        real.Elapsed = Ms(15);
        if (guarded) action.BeginDispatch(0);
        else { action.RecordUnconfirmedSend(0); action.RecordUnconfirmedSend(0); }
        real.Elapsed = Ms(30); condition.Elapsed = Ms(80);
        run.Evaluate(Empty, Ms(50), checkpoints: new([new("A", Unit(true))], paired ? Ms(20) : null), cancelled: true);
        var reach = Assert.Single(Assert.Single(run.CapturePrimary().Checkpoints).Reaches);
        Assert.Equal(RunReason.ActionUnconfirmed, run.Primary!.Cause.Reason);
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.Equal(guarded && paired ? 1L : null, reach.PreviousActionNumber);
        Assert.Equal(!guarded || !paired, reach.ActionReferenceIncomplete);
    }

    [Fact]
    public void PrivateHistoryIsOptInForLocalOutputAndRedactsSensitiveReferences()
    {
        var clock = new Clock();
        var run = Create(clock, Definitions("private-key"));
        var observation = Sample(new CheckpointUnit("private-key", Unit(true), ["state-id", "private-value"]));
        Assert.DoesNotContain("private", JsonSerializer.Serialize(new RunObservation(clock.Elapsed, Empty, Empty)
            { Checkpoints = observation }));
        Begin(run, clock, observation);
        run.Evaluate(executionComplete: true);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(run.CapturePrimary()));
        var outcome = run.Finish([]);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(outcome));
        var json = CommandOutput.Serialize("Unverified", "ExplorationFinished",
            CommandOutput.Checkpoints(outcome, new PersistenceRedactor(["private"], [])));
        Assert.DoesNotContain("private", json);
        var point = JsonNode.Parse(json)!["details"]![0]!;
        Assert.Null(point["id"]);
        Assert.True(point["initial"]!["traceReferencesIncomplete"]!.GetValue<bool>());
        Assert.Equal("state-id", Assert.Single(point["initial"]!["traceObservationIds"]!.AsArray())!.GetValue<string>());
        var hidden = CommandOutput.Serialize("Unverified", "ExplorationFinished",
            CommandOutput.Checkpoints(outcome, new PersistenceRedactor([], ["id", "traceObservationIds"])));
        Assert.DoesNotContain("private", hidden);
        Assert.DoesNotContain("state-id", hidden);
        var capped = new CheckpointUnit("A", Unit(true), Enumerable.Range(0, 17).Select(i => i.ToString()));
        Assert.Equal(16, capped.TraceObservationIds.Count);
        Assert.True(capped.TraceReferencesIncomplete);
    }

    [Fact]
    public async Task ReadPermissionAndNodeLimitCoverSetupAndEachReachedReplayBoundary()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../fixtures/contracts"));
        var validation = await new StaticContractValidator([root]).ValidateFileAsync(Path.Combine(root, "environment.json"));
        var environment = Assert.IsType<EnvironmentDocument>(validation.Document);
        var other = Condition(); other["read"]!["name"] = "other";
        var setup = Condition(); setup["read"]!["name"] = "setup";
        var scenario = new ScenarioDocument("collect", "v1", "Collect", new("Explore", Condition(), null), new(5000, 10, null), null)
        {
            Checkpoints = [new("A", "Private", other), new("B", "Shares", other), new("C", "Goal read", Condition())]
        };
        var plan = new ReplayPlanDocument("test", new("s", "s"), new("r", "r"), "conditionSynchronized", "afterPlan",
            [new(0, setup, 100)], null);
        var permitted = environment with
        {
            Limits = environment.Limits with { MaxObservationNodes = 2 },
            Permissions = new([], false, [Condition()["read"]!.AsObject(), other["read"]!.AsObject(), setup["read"]!.AsObject()])
        };
        Assert.True(RuntimeConditionReads.Permitted(scenario, permitted, RuntimeReadLane.Replay));
        Assert.False(RuntimeConditionReads.Permitted(scenario with { Setup = setup }, permitted, RuntimeReadLane.Replay));
        Assert.False(RuntimeConditionReads.Permitted(scenario, permitted, RuntimeReadLane.Replay, plan));
        Assert.False(RuntimeConditionReads.Permitted(scenario, permitted, RuntimeReadLane.Replay, plan with { Initial = setup, Checkpoints = [] }));
        Assert.False(RuntimeConditionReads.Permitted(scenario, permitted with { Permissions = new([], false,
            [Condition()["read"]!.AsObject()]) }, RuntimeReadLane.Observe));
        Assert.True(RuntimeConditionReads.Permitted(scenario with { Setup = setup },
            permitted with { Limits = permitted.Limits with { MaxObservationNodes = 3 } }, RuntimeReadLane.Replay, plan));
        var ui = Condition();
        ui["read"] = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}""");
        var hold = new JsonObject { ["kind"] = "time", ["forMilliseconds"] = 100, ["condition"] = ui };
        var held = scenario with { Checkpoints = [new("A", "Hold", hold)] };
        var granted = permitted with { Permissions = new([], false, [Condition()["read"]!.AsObject(), ui["read"]!.AsObject()]) };
        Assert.False(RuntimeConditionReads.Permitted(held, granted, RuntimeReadLane.Replay));
        hold["forMilliseconds"] = 0;
        Assert.True(RuntimeConditionReads.Permitted(held, granted, RuntimeReadLane.Replay));
    }

    [Fact]
    public void MissingEvidenceAndViolationRemainDistinctInTheGoalUnit()
    {
        var clock = new Clock();
        var run = Create(clock, Definitions("lost", "broken", "valid"), goal: true);
        Begin(run, clock, null);
        run.Evaluate(Unit(true), clock.Elapsed, checkpoints: Sample(new("lost", Lost(EvaluationCode.GetterError)),
            new("broken", Lost(EvaluationCode.TypeMismatch)), new("valid", Unit(true))));
        Assert.True(run.GoalVerified);
        Assert.Equal(RunReason.ObservationContractViolation, run.Primary!.Cause.Reason);
        var points = run.CapturePrimary().Checkpoints;
        Assert.Equal(EvaluationCode.GetterError, points[0].LastUnknownCode);
        Assert.Equal(EvaluationCode.TypeMismatch, points[1].LastUnknownCode);
        Assert.Equal(CheckpointStatus.Reached, points[2].Status);
        Assert.Equal(1, points[2].MissingSamples);
    }

    [Theory]
    [InlineData("gap", false)]
    [InlineData("omitted", false)]
    [InlineData("duplicate", true)]
    [InlineData("ambiguous", true)]
    [InlineData("conflict", true)]
    [InlineData("mismatch", true)]
    [InlineData("clock", true)]
    public void RejectedStartRetainsNestedCheckpointContractOnly(string kind, bool invalid)
    {
        var clock = new Clock();
        var either = new JsonObject { ["kind"] = "any", ["conditions"] = new JsonArray(Condition(), Condition()) };
        var hold = new JsonObject { ["kind"] = "time", ["forMilliseconds"] = 100, ["condition"] = either };
        var definitions = ProgressDefinitions.FromScenarioCheckpoints(new ScenarioDocument("collect", "v1", "Collect",
            new("Explore", null, null), new(5000, 10, null), null) { Checkpoints = [new("A", "Hold", hold)] }, Options);
        var run = Create(clock, definitions);
        run.BeginPreparation();
        var capture = run.ArmRunningBoundary();
        const string value = """{"type":"bool","value":true}""";
        const string path = "$/condition/conditions/";
        var leaves = Unit(true, path + "0").Leaves.ToList();
        if (kind != "omitted")
            leaves.Add(KeyValuePair.Create(path + "1", kind switch
            {
                "duplicate" => new ConditionLeafObservation("scope", true, [new("A", value), new("A", value)]),
                "ambiguous" => new("scope", true, [new("A", value), new("B", value)]),
                "conflict" => new("scope", true, [new("A", value, EvaluationCode.Stale)]),
                "mismatch" => new("scope", false, [], unavailable: EvaluationCode.TypeMismatch),
                _ => new("scope", false, [], unavailable: EvaluationCode.Gap)
            }));
        var points = new CheckpointObservation([new("A", new(leaves))], kind == "clock" ? Ms(1) : null);
        _ = capture.Certify(capture.RequestId, clock.Elapsed,
            new(clock.Elapsed, Empty, Empty) { Checkpoints = points }, "synchronized", true);
        run.Evaluate(cancelled: true);
        Assert.Equal(invalid ? RunReason.ObservationContractViolation : RunReason.Cancelled, run.Primary!.Cause.Reason);
        Assert.Equal(RunPhase.Preparation, run.Primary.Cause.Phase);
        var point = Assert.Single(run.CapturePrimary().Checkpoints);
        Assert.Equal(CheckpointStatus.NotEvaluated, point.Status);
        Assert.Null(point.Initial);
        Assert.Empty(point.Losses);
    }

    [Fact]
    public void InterruptedPreparationYieldsAnEntryForEveryDefinitionWithoutInventingObservations()
    {
        var run = Create(new(), Definitions("A", "B"));
        run.BeginPreparation(); run.Evaluate(cancelled: true);
        var points = run.CapturePrimary().Checkpoints;
        Assert.Equal(["A", "B"], points.Select(p => p.Id));
        Assert.All(points, p => { Assert.Equal(CheckpointStatus.NotEvaluated, p.Status); Assert.Null(p.FirstConfirmedAt); });
    }
}
