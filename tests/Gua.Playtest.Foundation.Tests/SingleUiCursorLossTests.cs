using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;
using Gua.Playtest.Cli;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

[Collection("Preparation owner timing")]
public sealed class SingleUiCursorLossTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WorldGapCannotMaskUiFailureOrDisappearWhenCaptureIsSuperseded(bool monitorWorld, bool supersede)
    {
        using var host = new GuaRuntime();
        void Render(bool value)
        {
            host.BeginFrame("fixture");
            host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: value));
            host.EndFrame();
        }
        Render(false);
        using var owner = host.CreateObserveOwner(GuaObserveSource.World);
        bool found = false;
        using var item = owner.Property("found", () => GuaValue.Bool(found));
        item.Notify();
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        var clock = new MonotonicClock();
        var ui = PreparedCondition.Create(JsonNode.Parse("""
            {"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}
            """)!.AsObject(), new(100, 1024));
        var definitions = CheckpointTests.Definitions(monitorWorld ? ["found"] : []);
        using var discarded = new CancellationTokenSource();
        int gaps = 0;
        var connection = new GuaObservationConnection(new(host.InspectorBridgeUrl), "fixture-build", "Debug", clock,
            null, ui, 100, 100000, TimeSpan.FromSeconds(2), () => { }, (collection, _) =>
            {
                if (collection.Availability != ReadAvailability.Gap) return;
                gaps++;
                if (supersede) discarded.Cancel();
            }) { ScenarioCheckpoints = definitions.Checkpoints };
        try
        {
            var timeout = TimeSpan.FromSeconds(5);
            var run = new RunSession(new(timeout, timeout, timeout, timeout, timeout, timeout, 10, 10, 2, 100),
                clock, clock, failure: ui, scenarioProgress: definitions);
            run.BeginPreparation();
            await connection.IdentifyAsync(default);
            var capture = run.ArmRunningBoundary();
            var first = await connection.SynchronizeAsync(capture.RequestId, default);
            run.BeginRunning(capture.Certify(capture.RequestId, first.RealCapturedAt, first.Observation, "synchronized", true));
            host.SetObserveHistoryLimits(1);
            found = true; item.Notify(); found = false; item.Notify();
            Render(true);
            if (supersede)
            {
                // A synchronized read already inside the gate retains its evidence for the monitor.
                var retained = await connection.CaptureAsync(discarded.Token);
                Assert.True(discarded.IsCancellationRequested);
                Assert.Equal(TruthValue.True, ui.Start(clock, TimeSpan.Zero)
                    .EvaluateAt(retained.Failure, retained.CapturedAt).Evaluation.Truth);
                Assert.Equal(1, retained.Checkpoints!.Units["found"].GapGeneration);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.CaptureAsync(discarded.Token).AsTask());
                Render(false); // Withhold the retained unit to test loss propagation to the next delivery.
            }
            var live = await connection.CaptureAsync(default);
            run.Evaluate(live.Success, live.CapturedAt, failureUnit: live.Failure, checkpoints: live.Checkpoints, executionComplete: true);
            Assert.Equal(supersede ? RunReason.ExplorationFinished : RunReason.FailureCondition, run.Primary!.Cause.Reason);
            if (!monitorWorld) { Assert.Empty(run.CapturePrimary().Checkpoints); return; }
            var point = Assert.Single(run.CapturePrimary().Checkpoints);
            Assert.True(point.HadGap);
            Assert.Equal(1, gaps);
            Assert.True(Assert.Single(point.Losses).Gap);
            Assert.Equal(2, point.Losses[0].ObservationNumber);
            Assert.Equal(CheckpointStatus.Indeterminate, point.Status);
            Assert.Equal(0, point.ReachCount);
            Assert.Equal(supersede ? 0 : 1, point.UnknownSamples);
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
    }

    [Fact]
    public async Task OneLiveReadFeedsIndependentPlanGoalAndScenarioConditionsWithoutRecording()
    {
        using var host = new GuaRuntime();
        void Publish(bool value)
        {
            host.BeginFrame("title");
            host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: value));
            host.EndFrame();
        }
        Publish(false);
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        var clock = new MonotonicClock();
        var json = JsonNode.Parse("""{"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}""")!.AsObject();
        var positive = PreparedCondition.Create(json, new(100, 1024));
        json["expected"]!["value"] = false;
        var negative = PreparedCondition.Create(json, new(100, 1024));
        int reads = 0;
        var connection = new GuaObservationConnection(new(host.InspectorBridgeUrl), "fixture-build", "Debug", clock,
            positive, null, 100, 100000, TimeSpan.FromSeconds(2), () => { }, (_, _) => "read-" + ++reads,
            enableClick: false, precondition: null, scopedSnapshots: false)
        { ReplayInitial = positive, ScenarioCheckpoints = [new("private", negative), new("another", positive)] };
        void Verify(RunObservation capture, ConditionObservationUnit plan, TruthValue expected, int count)
        {
            Assert.Equal(count, reads);
            var points = capture.Checkpoints!;
            Assert.Equal(capture.CapturedAt, points.RealCapturedAt);
            Assert.All(points.Units.Values, unit => Assert.Equal("read-" + count, Assert.Single(unit.TraceObservationIds)));
            foreach (var unit in new[] { capture.Success, plan, points.Units["another"].Condition })
                Assert.Equal(expected, positive.Start(clock, TimeSpan.Zero).EvaluateAt(unit, capture.CapturedAt).Evaluation.Truth);
            Assert.Equal(expected == TruthValue.True ? TruthValue.False : TruthValue.True,
                negative.Start(clock, TimeSpan.Zero).EvaluateAt(points.Units["private"].Condition, capture.CapturedAt).Evaluation.Truth);
        }
        try
        {
            await connection.IdentifyAsync(default);
            var initial = await connection.SynchronizeAsync("fixture-initial", default);
            Verify(initial.Observation, connection.InitialUnit!, TruthValue.False, 1);
            Publish(true);
            var boundary = await connection.CaptureAsync(positive, default);
            Verify(boundary.Run, boundary.Checkpoint, TruthValue.True, 2);
            Assert.Null(connection.Click);
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Strict_synchronization_accepts_an_empty_ui_and_does_not_clear_a_pending_request(bool pending)
    {
        using var host = new GuaRuntime();
        host.BeginFrame("title");
        if (pending) host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10)));
        host.EndFrame();
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start(); int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        using var other = new GuaWebSocketContext(host.InspectorBridgeUrl);
        var epoch = other.GetContextStatus().SessionEpoch;
        var clock = new MonotonicClock();
        var later = PreparedCondition.Create(JsonNode.Parse("""
            {"kind":"targets","target":{"source":"ui","selector":{"id":{"value":"future-boss"}}},"operator":"exists"}
            """)!.AsObject(), new(100, 1024));
        var connection = new GuaObservationConnection(new(host.InspectorBridgeUrl), "fixture-build", "Debug", clock,
            later, null, 100, 65536, TimeSpan.FromSeconds(2), () => { }, (_, _) => { }, true);
        ulong requestId = 0;
        try
        {
            Assert.False((await connection.IdentifyAsync(default)).HasOutstandingRequests);
            if (pending)
            {
                Assert.Equal(GuaActionError.None, other.EnqueueAction(new(GuaActionType.Click, NodeId: "start"), out requestId));
                var error = await Assert.ThrowsAsync<PreparationException>(() => connection.SynchronizeAsync("initial", default).AsTask());
                Assert.Equal(PreparationCode.OutstandingRequests, error.Code);
            }
            else
            {
                var initial = await connection.SynchronizeAsync("initial", default);
                Assert.True(initial.PreconditionsSatisfied);
                Assert.True(initial.Continuous);
                Assert.Equal(TruthValue.False, later.Start(clock, TimeSpan.Zero)
                    .EvaluateAt(initial.Observation.Success, initial.Observation.CapturedAt).Evaluation.Truth);
            }
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
        Assert.Equal(epoch, other.GetContextStatus().SessionEpoch);
        if (pending)
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var original));
            Assert.Equal(requestId, original.RequestId);
            host.EmitActionResult(original, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task A_new_epoch_cannot_supply_a_goal_for_the_prepared_run(bool click, bool scoped, bool longRun = false)
    {
        using var host = new GuaRuntime();
        if (longRun) host.SetObservationProfile(GuaObservationProfile.Player);
        void Publish(bool ready)
        {
            host.BeginFrame("title");
            host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: ready));
            host.EndFrame();
        }
        Publish(false);
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start(); int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        IClock clock = longRun ? new FakeClock() : new MonotonicClock();
        var condition = PreparedCondition.Create(JsonNode.Parse("""
            {"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"start"}}},
              "region":"standard","field":"state.checked","valueType":{"type":"bool"}},
             "quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}
            """)!.AsObject(), new(100, 1024));
        int snapshots = 0;
        var connection = new GuaObservationConnection(new(host.InspectorBridgeUrl), "fixture-build", longRun ? "Player" : "Debug", clock,
            condition, null, 100, 65536, TimeSpan.FromSeconds(2), () => { }, (_, _) => snapshots++, click, null, scoped)
            { LocalPlayer = longRun };
        BridgeObservations Channel() => (BridgeObservations)typeof(GuaObservationConnection)
            .GetField("currentObservations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        try
        {
            var initial = await connection.SynchronizeAsync("first", default);
            Assert.Equal(TruthValue.False, condition.Start(clock, TimeSpan.Zero)
                .EvaluateAt(initial.Observation.Success, initial.Observation.CapturedAt).Evaluation.Truth);
            if (longRun)
            {
                var original = Channel();
                await clock.DelayAsync(TimeSpan.FromSeconds(19), default);
                await connection.CaptureAsync(default);
                Assert.Same(original, Channel());
                await clock.DelayAsync(TimeSpan.FromSeconds(1), default);
                await connection.CaptureAsync(default);
                if (click) Assert.Same(original, Channel());
                else
                {
                    Assert.NotSame(original, Channel());
                    Assert.Throws<ObjectDisposedException>(() => original.Identify());
                }
                await clock.DelayAsync(TimeSpan.FromSeconds(20), default);
            }
            var retained = connection.LastIdentity!;
            Assert.True(initial.CapturedIdentity.Capabilities.SetEquals(retained.Capabilities));
            Assert.Equal(initial.CapturedIdentity with { Capabilities = retained.Capabilities }, retained);
            using var control = new GuaWebSocketContext(host.InspectorBridgeUrl);
            control.Reset();
            Publish(true);
            Assert.NotEqual(initial.CapturedIdentity.Epoch, control.GetContextStatus().SessionEpoch.ToString());
            var error = await Assert.ThrowsAsync<Gua.Playtest.Runner.Execution.RunFailureException>(
                () => connection.CaptureAsync(default).AsTask());
            Assert.Equal(Gua.Playtest.Runner.Execution.RunOrigin.Host, error.Cause.Origin);
            Assert.Same(retained, connection.LastIdentity);
            Assert.Equal(longRun ? 3 : 1, snapshots);
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
    }

    [Theory]
    [InlineData(false, true, TruthValue.True)]
    [InlineData(true, true, TruthValue.True)]
    [InlineData(true, true, TruthValue.True, true)]
    [InlineData(true, false, TruthValue.Unknown)]
    public async Task Private_recording_refusal_and_lost_cursor_do_not_replace_independent_point_goal(
        bool disconnect, bool standardUi, TruthValue expected, bool monitorWorld = false)
    {
        using var host = new GuaRuntime();
        host.BeginFrame("title"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10))); host.EndFrame();
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        var source = new MonotonicClock();
        var json = JsonNode.Parse("""{"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}""")!.AsObject();
        if (!standardUi) { json["read"]!["region"] = "observe"; json["read"]!.AsObject().Remove("field"); json["read"]!["name"] = "not-exposed"; }
        var condition = PreparedCondition.Create(json, new AssertionOptions(100, 1024));
        var connection = new GuaObservationConnection(new(host.InspectorBridgeUrl), "fixture-build", "Debug", source,
            condition, null, 100, 100000, TimeSpan.FromSeconds(2), () => { }, (_, _) => { }, enableClick: true)
        { ScenarioCheckpoints = monitorWorld ? CheckpointTests.Definitions("found").Checkpoints : [] };
        try
        {
            await connection.IdentifyAsync(default);
            var initial = await connection.SynchronizeAsync("fixture-initial", default);
            var click = connection.Click!;
            var recording = new GuardedClickRecording(click, "start", text => !text.Contains("private-marker", StringComparison.Ordinal),
                document => document.Clone(), 65536, 1000, 65536, default);
            var sent = recording.Start(() => { }, TimeSpan.FromSeconds(1), default);
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
            host.BeginFrame("play"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: true)); host.EndFrame();
            host.EmitActionResult(request with { Sensitive = true, Value = "private-marker" }, true);
            var completed = click.Poll(); recording.ObserveReceipt(completed);
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            Assert.True(await recording.ReleaseAsync(release.Token));
            Assert.True(recording.Freeze().CaptureFailed); Assert.Null(recording.Freeze().Recording);
            Assert.True(completed.Succeeded); Assert.Equal(sent.RequestId, completed.RequestId);
            Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));

            if (disconnect)
            {
                // Controlled transport loss, not a claimed reproduction of the CI cause.
                // Dispose this fixture's socket only, preserving host/source/epoch and
                // the SDK context. Its next Identify reconnects; the old cursor cannot.
                var observations = (BridgeObservations)typeof(GuaObservationConnection)
                    .GetField("currentObservations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
                var context = (GuaWebSocketContext)typeof(BridgeObservations)
                    .GetField("context", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(observations)!;
                ((IDisposable)typeof(GuaWebSocketContext).GetField("socket", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(context)!).Dispose();
            }
            var captured = await connection.CaptureAsync(default);
            var evaluation = condition.Start(source, TimeSpan.Zero).EvaluateAt(captured.Success, captured.CapturedAt);
            Assert.Equal(expected, evaluation.Evaluation.Truth);
            if (monitorWorld)
                Assert.Equal(TruthValue.Unknown, connection.ScenarioCheckpoints[0].Condition.Start(source, TimeSpan.Zero)
                    .EvaluateAt(captured.Checkpoints!.Units["found"].Condition, captured.CapturedAt).Evaluation.Truth);
            Assert.Equal(initial.CapturedIdentity.SourceId, connection.LastIdentity!.SourceId);
            Assert.Equal(initial.CapturedIdentity.Epoch, connection.LastIdentity.Epoch);
            Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Fixed_click_point_reads_keep_growth_limits_unknown_and_recover(bool byteLimit)
    {
        using var host = new GuaRuntime();
        void Publish(bool oversized, bool goal)
        {
            host.BeginFrame("fixture");
            host.RegisterNode(new("start", "button", oversized && byteLimit ? new string('x', 8192) : "Start",
                new(0, 0, 10, 10), Checked: goal));
            if (oversized && !byteLimit)
                foreach (var id in new[] { "extra-one", "extra-two" }) host.RegisterNode(new(id, "button", id, new(0, 0, 10, 10)));
            host.EndFrame();
        }
        Publish(false, false);
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        var clock = new MonotonicClock();
        var definition = JsonNode.Parse("""{"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}""")!.AsObject();
        var condition = PreparedCondition.Create(definition, new AssertionOptions(100, 1024));
        BridgeReadCollection? collection = null;
        var connection = new GuaObservationConnection(new(host.InspectorBridgeUrl), "fixture-build", "Debug", clock,
            condition, null, byteLimit ? 100 : 2, byteLimit ? 4096 : 65536, TimeSpan.FromSeconds(2),
            () => { }, (captured, _) => Volatile.Write(ref collection, captured), enableClick: true);
        try
        {
            await connection.IdentifyAsync(default);
            var initial = await connection.SynchronizeAsync("limits-initial", default);
            Assert.Equal(TruthValue.False, condition.Start(clock, TimeSpan.Zero)
                .EvaluateAt(initial.Observation.Success, initial.Observation.CapturedAt).Evaluation.Truth);
            Publish(true, true);
            var oversized = await connection.CaptureAsync(default);
            Assert.Equal(ReadAvailability.Truncated, Volatile.Read(ref collection)!.Availability);
            var limit = Assert.Single(collection!.Reads);
            Assert.Equal(ReadAvailability.Truncated, limit.Availability);
            Assert.Null(limit.Identity); Assert.Null(limit.Value); Assert.Null(limit.EnumCatalog);
            Assert.Equal(TruthValue.Unknown, condition.Start(clock, TimeSpan.Zero)
                .EvaluateAt(oversized.Success, oversized.CapturedAt).Evaluation.Truth);
            Publish(false, true);
            var recovered = await connection.CaptureAsync(default);
            Assert.Equal(ReadAvailability.Available, Volatile.Read(ref collection)!.Availability);
            Assert.Equal(TruthValue.True, condition.Start(clock, TimeSpan.Zero)
                .EvaluateAt(recovered.Success, recovered.CapturedAt).Evaluation.Truth);
            Assert.Equal(initial.CapturedIdentity.SourceId, connection.LastIdentity!.SourceId);
            Assert.Equal(initial.CapturedIdentity.Epoch, connection.LastIdentity.Epoch);
            Assert.Null(connection.Click!.Receipt);
            Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
    }

    [Fact]
    public void MixedUiAndCursorReadsRetainOneAggregateObservationBudget()
    {
        using var host = new GuaRuntime();
        host.BeginFrame("fixture"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10))); host.EndFrame();
        using var owner = host.CreateObserveOwner(GuaObserveSource.World);
        bool value = false;
        using var item = owner.Property("found", () => GuaValue.Bool(value));
        item.Notify();
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        var ui = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}""")!.AsObject();
        var world = JsonNode.Parse("""{"target":{"source":"world"},"region":"property","name":"found","valueType":{"type":"bool"}}""")!.AsObject();
        BridgeObservations Reader(int nodes, int bytes) =>
            new(host.InspectorBridgeUrl, GuaObservationProfile.Debug, TimeSpan.FromSeconds(2), nodes, bytes);
        static void CheckLimit(IReadOnlyList<BridgeReadCollection> batch) => Assert.All(batch, entry =>
        {
            Assert.Equal(ReadAvailability.Truncated, entry.Availability);
            var failure = Assert.Single(entry.Reads);
            Assert.Equal("observation-limit", failure.Reason);
            Assert.Null(failure.Value); Assert.Null(failure.Identity);
        });
        using (var reader = Reader(2, 100000))
        {
            var scope = reader.Identify();
            Assert.All(reader.ReadConditionBatch([world, ui], scope), entry => Assert.Equal(ReadAvailability.Available, entry.Availability));
            value = true; item.Notify(); // Two reads plus one change exceed two nodes.
            CheckLimit(reader.ReadConditionBatch([ui, world], reader.Identify()));
        }
        const int bytes = 8192;
        using var bounded = Reader(100, bytes);
        var identity = bounded.Identify();
        JsonObject[] Group(JsonObject read)
        {
            var single = Assert.Single(bounded.ReadConditionBatch([read], identity));
            Assert.Equal(ReadAvailability.Available, single.Availability);
            var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(single).Length;
            var group = Enumerable.Repeat(read, bytes * 3 / 4 / size).ToArray();
            Assert.NotEmpty(group);
            Assert.All(bounded.ReadConditionBatch(group, identity), entry => Assert.Equal(ReadAvailability.Available, entry.Availability));
            return group;
        }
        CheckLimit(bounded.ReadConditionBatch([.. Group(world), .. Group(ui)], identity));
    }

    [Fact]
    public void Fixed_click_point_batch_counts_aggregate_serialized_metadata()
    {
        using var host = new GuaRuntime();
        host.BeginFrame("fixture"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10), Checked: true)); host.EndFrame();
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        const int maxBytes = 4096;
        using var observations = new BridgeObservations(host.InspectorBridgeUrl, GuaObservationProfile.Debug,
            TimeSpan.FromSeconds(2), 100, maxBytes);
        var read = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}}""")!.AsObject();
        var single = Assert.Single(observations.ReadUiPointBatch([read]));
        Assert.Equal(ReadAvailability.Available, single.Availability);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(single)) < maxBytes);
        var repeated = Enumerable.Range(0, 32).Select(_ => (JsonObject)read.DeepClone()).ToArray();
        var scalarSnapshot = observations.ReadUiSnapshot(repeated);
        Assert.All(scalarSnapshot.Collections, item => Assert.Equal(ReadAvailability.Available, item.Availability));
        Assert.True(scalarSnapshot.Collections.Sum(item => System.Text.Encoding.UTF8.GetByteCount(
            System.Text.Json.JsonSerializer.Serialize(item))) > maxBytes);
        var bounded = observations.ReadUiPointBatch(repeated);
        Assert.Equal(repeated.Length, bounded.Count);
        Assert.All(bounded, item =>
        {
            Assert.Equal(ReadAvailability.Truncated, item.Availability);
            var failure = Assert.Single(item.Reads);
            Assert.Null(failure.Identity); Assert.Null(failure.Value); Assert.Null(failure.EnumCatalog);
        });
        Assert.Equal(ReadAvailability.Available, Assert.Single(observations.ReadUiPointBatch([read])).Availability);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
    }

    private sealed class MonotonicClock : IClock
    {
        private readonly Stopwatch time = Stopwatch.StartNew();
        public TimeSpan Elapsed => time.Elapsed;
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token) => new(Task.Delay(duration, token));
    }
}
