using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;
using Gua.Playtest.Bridge.Tests;
using Gua.Playtest.Cli;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Runner.Replay;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class GuaRunArtifactsTests
{
    [Fact]
    public async Task TimedEdgesAndFollowingPressKeepDistinctVideoAndDecisionReferences()
    {
        using var host = new GuaRuntime();
        var endpoint = Serve(host);
        host.PublishGameInputActions("test", [new("move", "Move", GuaGameInputValueType.Button, Holdable: true)]);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var input = source.CreateGuardedGameInput(capture.RunId, 3, ["move"]);
        foreach (var verb in new[] { GameInputVerb.Hold, GameInputVerb.Release, GameInputVerb.Press })
        {
            capture.Dispatch.InputDecisionId = verb == GameInputVerb.Press ? "next" : "interval";
            var id = verb.ToString();
            var sent = input.Send(id, verb, "move", () => { }, progress: capture.Dispatch.Input);
            Assert.Equal(GuaRemoteDispatchState.Enqueued, sent.State);
            Assert.Equal(id, capture.TakeInputAttempt()!.ActionExecutionId);
            Assert.True(host.TryConsumeGameInput(out var request));
            host.CompleteGameInput(request, true);
            Assert.True(input.Poll(id).Succeeded);
            Assert.Null(capture.TakeInputAttempt());
        }
        Assert.Equal([1L, 2L, 3L], capture.Dispatches.Select(d => d.Number));
        Assert.Equal(["Hold", "Release", "Press"], capture.Dispatches.Select(d => d.ActionExecutionId));
        Assert.Equal(["interval", "interval", "next"], capture.Dispatches.Select(d => d.DecisionId));
    }

    private sealed class GoalBeforeReceipt(ActionClock clock, ManualResetEventSlim observed) : IRunObservationFeed
    {
        internal GuardedUiReceipt? Latest;
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
            => ValueTask.FromResult(new RunObservation(clock.Elapsed, RunTests.Unit(Latest is null ? "false" : "true"), new([])));
        public ValueTask WaitForChangeAsync(CancellationToken token)
        {
            if (Latest?.Stage == "Enqueued") observed.Set();
            return clock.WaitForChangeAsync(token);
        }
    }

    // CI observed the Goal while a private completion was still enqueued.
    // Keep the exact original result boundary independent of host scheduling.
    [Theory]
    [InlineData(999, RunReason.GoalSatisfied)]
    [InlineData(1000, RunReason.ActionUnconfirmed)]
    public async Task Private_click_needs_a_timely_completion_even_after_goal(int resultAt, RunReason expected)
    {
        using var host = new GuaRuntime();
        var wait = TimeSpan.FromSeconds(5);
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, wait, 100, 65536);
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var click = source.CreateGuardedUiClick(capture.Dispatch.Click);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var recording = new GuardedClickRecording(click, "load", t => !t.Contains("private-completion-marker", StringComparison.Ordinal),
            document => document.Clone(), 65536, 1000, 65536, deadline.Token);
        var clock = new ActionClock { Frozen = true };
        var run = new RunSession(new(TimeSpan.FromSeconds(2), wait, wait, wait, wait,
            TimeSpan.FromMilliseconds(1000), 2, 2, 1, 100), clock, clock, RunTests.Condition());
        run.BeginPreparation();
        run.BeginRunning();
        using var observed = new ManualResetEventSlim();
        var feed = new GoalBeforeReceipt(clock, observed);
        ulong? requestId = null;
        await GuardedActionDriver.ExecuteAsync(run, clock, feed, capture.Dispatch.Click, before =>
        {
            var sent = recording.Start(before, wait, deadline.Token);
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
            requestId = request.RequestId;
            host.EmitActionResult(request with { Sensitive = true, Value = "private-completion-marker" }, true);
            return sent;
        }, () =>
        {
            observed.Wait(deadline.Token);
            var reply = click.Poll();
            clock.Reach(TimeSpan.FromMilliseconds(resultAt));
            return reply;
        }, receipt =>
        {
            capture.RetainClick(receipt, ref feed.Latest);
            recording.ObserveReceipt(receipt);
        }, () => { }, deadline.Token, waitForGoal: true);
        var snapshot = run.CapturePrimary();
        capture.CloseActionWaits(snapshot, ref feed.Latest);
        Assert.True(await recording.ReleaseAsync(deadline.Token));
        Assert.True(observed.IsSet);
        Assert.True(run.GoalVerified);
        Assert.Equal(expected, snapshot.Primary.Cause.Reason);
        Assert.Equal(resultAt == 1000, snapshot.Events.Any(e => e.Reason == RunReason.WaitExpired));
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.NotNull(requestId);
        Assert.Equal(requestId, feed.Latest!.RequestId);
        Assert.True(feed.Latest.Succeeded);
        Assert.Equal("HostCompleted", feed.Latest.Stage);
        Assert.Equal(resultAt == 1000 ? "TimedOut" : "Succeeded", feed.Latest.Status);
        Assert.True(recording.Freeze().CaptureFailed);
        Assert.Null(recording.Freeze().Recording);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
    }

    // Hold the result until the monitor is watching the enqueued request.
    // Only a confirmed response can arm the final observation opportunity.
    private sealed class InputWindow(ActionClock clock, int goalAt, ManualResetEventSlim polling) : IRunObservationFeed
    {
        internal GuardedInputReceipt? Latest;
        private bool goal;
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
            => ValueTask.FromResult(new RunObservation(clock.Elapsed, RunTests.Unit(goal ? "true" : "false"), new([])));
        public ValueTask WaitForChangeAsync(CancellationToken token)
        {
            if (Latest?.Stage == ConfirmedActionStage.Enqueued) polling.Set();
            if (Latest?.Status != ActionAttemptStatus.Succeeded || goal) return clock.WaitForChangeAsync(token);
            goal = true;
            clock.Reach(TimeSpan.FromMilliseconds(goalAt));
            return ValueTask.CompletedTask;
        }
    }

    [Theory]
    [InlineData(999, 1499, RunReason.GoalSatisfied)]
    [InlineData(999, 1500, RunReason.ActionsExhausted)]
    [InlineData(1000, 1499, RunReason.ActionUnconfirmed)]
    public async Task A_final_input_keeps_both_original_deadlines(int resultAt, int goalAt, RunReason expected)
    {
        using var host = new GuaRuntime();
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var input = source.CreateGuardedGameInput(capture.RunId, 2, ["move"]);
        var clock = new ActionClock();
        var limit = TimeSpan.FromSeconds(5);
        var run = new RunSession(new(limit, limit, limit, limit, TimeSpan.FromMilliseconds(1500),
            TimeSpan.FromMilliseconds(1000), 1, 2, 1, 100), clock, clock, RunTests.Condition());
        run.BeginPreparation();
        run.BeginRunning();
        using var polling = new ManualResetEventSlim();
        var feed = new InputWindow(clock, goalAt, polling);
        var receipts = new Dictionary<string, GuardedInputReceipt>();
        ulong? requestId = null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await GuardedActionDriver.ExecuteAsync(run, clock, feed, capture.Dispatch.Input, before =>
        {
            var sent = input.Send("first", GameInputVerb.Press, "move", before, progress: capture.Dispatch.Input);
            Assert.True(host.TryConsumeGameInput(out var request));
            requestId = request.RequestId;
            host.CompleteGameInput(request, true);
            return sent;
        }, () =>
        {
            polling.Wait(deadline.Token);
            var result = input.Poll("first");
            clock.Reach(TimeSpan.FromMilliseconds(resultAt));
            return result;
        }, receipt =>
        {
            capture.Dispatch.Input.Take();
            receipts[receipt.ActionExecutionId] = feed.Latest = receipt;
        }, () => { }, deadline.Token, waitForGoal: false);
        var snapshot = run.CapturePrimary();
        GuardedUiReceipt? click = null;
        capture.CloseActionWaits(snapshot, ref click, receipts);
        var receipt = Assert.Single(receipts.Values);
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.Equal(requestId, receipt.RequestId);
        Assert.Equal(ConfirmedActionStage.HostCompleted, receipt.Stage);
        Assert.True(receipt.Succeeded);
        Assert.Equal(resultAt == 1000 ? ActionAttemptStatus.TimedOut : ActionAttemptStatus.Succeeded, receipt.Status);
        Assert.Equal(expected, snapshot.Primary.Cause.Reason);
        Assert.Equal(expected != RunReason.GoalSatisfied, snapshot.Events.Any(e => e.Reason == RunReason.WaitExpired));
        Assert.Equal(resultAt == 1000 ? resultAt : goalAt, clock.Elapsed.TotalMilliseconds);
        Assert.False(host.TryConsumeGameInput(out _));
    }

    private sealed class LostStep : IGameTimeBoundary
    {
        public GameTimeSettings Settings { get; } = new(GameTimeSettings.Step, 10, RequiredScope: ["gameLogic"]);
        public bool Active => true;
        public int? TickUs => 20000;
        public int Calls;
        public ValueTask StepAsync(CancellationToken token)
        {
            Calls++;
            throw new InvalidDataException("LostStep");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_failed_step_preserves_the_host_result_without_confirming_the_action(bool input)
    {
        using var host = new GuaRuntime();
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        var time = new LostStep();
        var clock = new ActionClock();
        var limit = TimeSpan.FromSeconds(5);
        var run = new RunSession(new(limit, limit, limit, limit, limit, limit, 2, 2, 1, 100), clock, clock,
            RunTests.Condition(), gameTime: time);
        run.BeginPreparation();
        run.BeginRunning();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var inputs = new Dictionary<string, GuardedInputReceipt>();
        GuardedUiReceipt? click = null;
        ulong? requestId = null;
        if (input)
        {
            using var owner = source.CreateGuardedGameInput(capture.RunId, 1, ["move"]);
            await GuardedActionDriver.ExecuteAsync(run, clock, clock, capture.Dispatch.Input, before =>
            {
                var sent = owner.Send("first", GameInputVerb.Press, "move", before, progress: capture.Dispatch.Input);
                Assert.True(host.TryConsumeGameInput(out var request));
                requestId = request.RequestId;
                host.CompleteGameInput(request, true);
                return sent;
            }, () => owner.Poll("first"), receipt =>
            {
                capture.Dispatch.Input.Take();
                inputs[receipt.ActionExecutionId] = receipt;
            }, () => { }, deadline.Token, false);
        }
        else
        {
            using var owner = source.CreateGuardedUiClick(capture.Dispatch.Click);
            await GuardedActionDriver.ExecuteAsync(run, clock, clock, capture.Dispatch.Click, before =>
            {
                var sent = owner.Click("load", before, deadline.Token);
                Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
                requestId = request.RequestId;
                host.EmitActionResult(request, true);
                return sent;
            }, owner.Poll, receipt => capture.RetainClick(receipt, ref click), () => { }, deadline.Token, false);
        }
        var snapshot = run.CapturePrimary();
        capture.CloseActionWaits(snapshot, ref click, inputs);
        Assert.Equal(1, time.Calls);
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.NotNull(requestId);
        Assert.Equal(requestId, input ? inputs["first"].RequestId : click!.RequestId);
        Assert.Equal("HostCompleted", input ? inputs["first"].Stage.ToString() : click!.Stage);
        Assert.True(input ? inputs["first"].Succeeded : click!.Succeeded);
        Assert.Equal("Aborted", input ? inputs["first"].Status.ToString() : click!.Status);
        Assert.NotEqual(RunReason.GoalSatisfied, snapshot.Primary.Cause.Reason);
    }

    // An enqueue reply supersedes the first observation. Keep the actual
    // synchronous read in flight until the monitor cancels just its waiter.
    private sealed class OverlapFeed(GuaObservationConnection connection, Task sent, Action<bool> publish,
        ManualResetEventSlim cancelled) : IRunObservationFeed
    {
        private int captures;
        public async ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            if (Interlocked.Increment(ref captures) != 1) return await connection.CaptureAsync(token);
            await sent.WaitAsync(TimeSpan.FromSeconds(5), token);
            publish(true);
            using var registration = token.Register(cancelled.Set);
            try { return await connection.CaptureAsync(token); }
            finally { publish(false); }
        }
        public ValueTask WaitForChangeAsync(CancellationToken token) => connection.WaitForChangeAsync(token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Superseded_input_capture_preserves_a_transient_build_mismatch_or_failure(bool mismatch)
    {
        // The send/capture handshake drives this race. Wall time must not fire a timer at Elapsed == 0.
        var clock = new ActionClock { Frozen = true };
        var run = clock.Begin(watchFailure: !mismatch);
        using var host = new GuaRuntime();
        host.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { });
        host.PublishGameInputActions("test", [new("move", "Move", GuaGameInputValueType.Button)]);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var key = System.Security.Cryptography.RandomNumberGenerator.GetHexString(64, lowercase: true);
        var profile = new RuntimeNetworkProfile(Guid.NewGuid(), $"ws://127.0.0.1:{port}", true, "approved");
        var endpoint = new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, key);
        using var started = new ManualResetEventSlim();
        using var cancelled = new ManualResetEventSlim();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int armed = 0;
        void Publish(bool transient)
        {
            host.BeginFrame("play");
            var build = transient && mismatch ? "other" : "approved";
            host.RegisterNode(new("playtest-build." + build, "text", "Build", new(0, 0, 10, 10)));
            host.RegisterNode(new("stop", "button", "Stop", new(20, 0, 10, 10), Visible: transient));
            host.EndFrame();
            if (transient) Interlocked.Exchange(ref armed, 1);
        }
        void Verify()
        {
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            started.Set();
            Assert.True(cancelled.Wait(TimeSpan.FromSeconds(5)));
        }
        Publish(false);
        Assert.True(host.StartNetworkInspectorBridge(IPAddress.Loopback, key, port));
        var connector = new RuntimeRunConnector(address => new GuaObservationConnection(address, "approved", "Debug",
            clock, null, mismatch ? null : RunTests.Condition(true), 100, 65536, TimeSpan.FromSeconds(3), Verify,
            (_, _) => { }, false, null, false, endpoint, profile)
        {
            CreateInput = source => source.CreateGuardedGameInput("run", 2, ["move"])
        });
        var acquired = await connector.ConnectAsync(profile.Endpoint, default);
        try
        {
            var connection = connector.Connection!;
            await connection.SynchronizeAsync("initial", default);
            var input = connection.Input!;
            var feed = new OverlapFeed(connection, sent.Task, Publish, cancelled);
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await GuardedActionDriver.ExecuteAsync(run, clock, feed, connection.Dispatch.Input, before =>
            {
                var result = input.Send("move-1", GameInputVerb.Press, "move", before, progress: connection.Dispatch.Input);
                Assert.True(host.TryConsumeGameInput(out var request));
                host.CompleteGameInput(request, true);
                sent.TrySetResult();
                Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
                return result;
            }, () => input.Poll("move-1"), _ => { }, () => connection.VerifyInputDispatch(input), watchdog.Token, false);
            Assert.False(watchdog.IsCancellationRequested);
            Assert.True(cancelled.IsSet);
            Assert.DoesNotContain(run.Events, e => e.Origin == RunOrigin.Clock);
            Assert.Equal(mismatch ? "build_mismatch" : "ready", connector.Status(RunReason.ExecutionError));
            Assert.Contains(run.Events, e => e.Reason == (mismatch ? RunReason.ExecutionError : RunReason.FailureCondition));
            Assert.Equal(ResultStatus.Failed, run.Primary?.Status);
            Assert.Equal(1, run.Budget.Snapshot.Actions);
            Assert.False(host.TryConsumeGameInput(out _));
        }
        finally { Assert.True(await acquired.ReleaseAsync(default)); }
    }

    private sealed class UntilReply(ActionClock clock, ManualResetEventSlim observing) : IRunObservationFeed
    {
        public async ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            if (!observing.IsSet)
            {
                observing.Set();
                await Task.Delay(Timeout.Infinite, token);
            }
            return await clock.CaptureAsync(token);
        }
        public ValueTask WaitForChangeAsync(CancellationToken token) => clock.WaitForChangeAsync(token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_guard_rejection_is_final_only_if_adopted_before_the_deadline(bool input, bool late)
    {
        using var host = new GuaRuntime();
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var clock = new ActionClock();
        var run = clock.Begin();
        using var observing = new ManualResetEventSlim();
        var feed = new UntilReply(clock, observing);
        GuardedUiReceipt? click = null;
        var inputs = new Dictionary<string, GuardedInputReceipt>();
        string? originalError = null;
        void Reply()
        {
            Assert.True(observing.Wait(TimeSpan.FromSeconds(5)));
            clock.Reach(run.Limits.ActionTimeout - (late ? TimeSpan.Zero : TimeSpan.FromMilliseconds(1)));
        }
        if (input)
        {
            using var owner = source.CreateGuardedGameInput(capture.RunId, 1, ["move"]);
            await GuardedActionDriver.ExecuteAsync(run, clock, feed, capture.Dispatch.Input, before =>
            {
                var reply = owner.Send("move-1", GameInputVerb.Press, "move", () =>
                {
                    before();
                    host.PublishGameInputActions("next", [new("move", "Changed", GuaGameInputValueType.Button)]);
                }, progress: capture.Dispatch.Input);
                Reply();
                originalError = reply.DispatchError;
                return reply;
            }, () => throw new InvalidOperationException("UnexpectedPoll"), receipt =>
            {
                capture.Dispatch.Input.Take();
                inputs.Add(receipt.ActionExecutionId, receipt);
            }, () => { }, default, false);
            Assert.False(host.TryConsumeGameInput(out _));
        }
        else
        {
            using var owner = source.CreateGuardedUiClick(capture.Dispatch.Click);
            await GuardedActionDriver.ExecuteAsync(run, clock, feed, capture.Dispatch.Click, before =>
            {
                var reply = owner.Click("load", () =>
                {
                    before();
                    host.BeginFrame("other");
                    host.RegisterNode(new("load", "button", "Changed", new(0, 0, 10, 10)));
                    host.EndFrame();
                }, default);
                Reply();
                originalError = reply.DispatchError;
                return reply;
            }, () => throw new InvalidOperationException("UnexpectedPoll"), receipt =>
            {
                capture.RetainClick(receipt, ref click);
            }, () => { }, default, false);
            Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
        }
        var snapshot = run.CapturePrimary();
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.Equal(late, snapshot.Events.Any(e => e.Reason == RunReason.ActionUnconfirmed));
        Assert.Equal(late, snapshot.Events.Any(e => e.Reason == RunReason.WaitExpired));
        capture.CloseActionWaits(snapshot, ref click, inputs);
        var state = input ? inputs["move-1"].State : click!.State;
        Assert.Equal(GuaRemoteDispatchState.Rejected, state);
        Assert.Equal("DispatchAttempted", input ? inputs["move-1"].Stage.ToString() : click!.Stage);
        Assert.Null(input ? inputs["move-1"].RequestId : click!.RequestId);
        Assert.Equal(originalError, input ? inputs["move-1"].DispatchError : click!.DispatchError);
        Assert.Equal(late ? "TimedOut" : "Rejected", input ? inputs["move-1"].Status.ToString() : click!.Status);
        await ConfirmCore(capture, snapshot);
        await capture.CompleteAsync(Outcome(snapshot.Primary), DateTimeOffset.UtcNow);
        var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
        if (!late) Assert.DoesNotContain(events, e => e.Type == "runner.action-unconfirmed");
        else
        {
            var ended = Assert.Single(events, e => e.Type == "runner.action-unconfirmed");
            Assert.Equal("TimedOut", ended.Data.GetProperty("Status").GetString());
            Assert.Equal(originalError, ended.Data.GetProperty("DispatchError").GetString());
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task Only_an_adopted_remote_rejection_settles_setup_or_explore(bool setup, bool accepted)
    {
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        var reply = new GuardedUiReceipt(GuaRemoteDispatchState.Rejected, true, null, null, "host-rejected",
            "host", 1, "Player", 3, "load", DispatchError: "stale-revision") { ActionExecutionId = "attempt" };
        var preflight = (reply with { DispatchBegan = false }).AwaitConfirmation();
        Assert.Equal("Rejected", preflight.Status);
        Assert.Equal("NotSent", preflight.Stage);
        GuardedUiReceipt? playing = null;
        if (setup) capture.RecordSetup(reply);
        else
        {
            var evidence = new PlayerUiExplore.ClickEvidence(receipt => playing = receipt);
            evidence.Receive(reply);
            if (accepted) evidence.Confirm();
        }
        var primary = Primary(false);
        var snapshot = new RunSnapshot(primary, [], []);
        capture.CloseActionWaits(snapshot, ref playing, acceptedSetup: setup && accepted ? new(0, SetupReceipt.Failed) : null);
        var saved = Assert.IsType<GuardedUiReceipt>(setup ? capture.SetupResult : playing);
        Assert.Equal(GuaRemoteDispatchState.Rejected, saved.State);
        Assert.Equal("DispatchAttempted", saved.Stage);
        Assert.Equal("stale-revision", saved.DispatchError);
        Assert.Equal(accepted ? "Rejected" : "Aborted", saved.Status);
        await Confirm(capture, primary);
        await capture.CompleteAsync(Outcome(primary), DateTimeOffset.UtcNow);
        var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
        Assert.Equal(!accepted, events.Any(e => e.Type == "runner.action-unconfirmed"));
        if (setup) Assert.Equal(accepted, events.Any(e => e.Type == "runner.setup-click"));
    }

    private const string ReplayClick = """{"action":"click","target":{"id":"load"},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rejected_replay_send_keeps_the_attempt_but_completes_no_step(bool late)
    {
        using var host = new GuaRuntime();
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = source.CreateGuardedUiClick(capture.Dispatch.Click);
        var clock = new ActionClock();
        var run = clock.Begin();
        var operation = run.ApproveReplay(1, run.Limits.WaitTimeout, default)!;
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => { });
        GuardedUiReceipt? latest = null;
        var replayTrace = new ReplayTraceSource(new string('a', 64), new string('b', 64));
        var playback = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ =>
            {
                host.BeginFrame("changed");
                host.RegisterNode(new("load", "button", "Changed", new(0, 0, 10, 10)));
                host.EndFrame();
            }, (index, receipt) =>
            {
                if (capture.RetainClick(receipt, ref latest) is { } saved) replayTrace.Record(capture, index, saved);
                if (late) clock.Reach(operation.ResultDeadline);
            }, TimeSpan.FromMilliseconds(5));
        var batch = new ReplayBatch(0, 1, $$"""{"schemaVersion":1,"steps":[{{ReplayClick}}]}""", "conditionSynchronized", 0, TimeSpan.FromSeconds(5));
        Assert.Equal(ReplayCheck.Approved, playback.Check(batch));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = playback.PlayAsync(batch, calls, timeout.Token).AsTask();
        while (!task.IsCompleted)
        {
            var pending = calls.WaitAsync(timeout.Token).AsTask();
            if (await Task.WhenAny(pending, task) == task) break;
            await pending;
            calls.Pump(timeout.Token);
            await calls.ObservationReady.WaitAsync(timeout.Token);
        }
        var receipt = await task;
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status);
        Assert.Equal(0, receipt.CompletedSteps);
        Assert.Equal(0, calls.ConfirmedCount);
        run.Evaluate(candidates: [new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host)]);
        var snapshot = run.CapturePrimary();
        capture.CloseActionWaits(snapshot, ref latest, replay: replayTrace);
        Assert.True(latest!.DispatchBegan);
        Assert.Null(latest.RequestId);
        Assert.Equal(GuaRemoteDispatchState.Rejected, latest.State);
        Assert.Equal(late ? "TimedOut" : "Rejected", latest.Status);
        Assert.Equal(late, snapshot.Events.Any(e => e.Reason == RunReason.ActionUnconfirmed));
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
        await ConfirmCore(capture, snapshot);
        await capture.CompleteAsync(Outcome(snapshot.Primary), DateTimeOffset.UtcNow);
        var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
        var step = Assert.Single(events, e => e.Type == "runner.ui-replay");
        Assert.Equal(0, step.Data.GetProperty("beforeStep").GetInt32());
        Assert.Equal(replayTrace.PlanSha256, step.Data.GetProperty("planSha256").GetString());
        Assert.Equal(latest.ActionExecutionId, step.Data.GetProperty("receipt").GetProperty("ActionExecutionId").GetString());
        Assert.Equal(late, events.Any(e => e.Type == "runner.action-unconfirmed"));
    }

    [Fact]
    public async Task A_blocked_replay_enqueue_keeps_the_absolute_step_and_both_source_hashes()
    {
        using var host = new GuaRuntime();
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        var plan = new string('a', 64);
        var recording = new string('b', 64);
        var replayTrace = new ReplayTraceSource(plan, recording);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sends = 0;
        await using var proxy = new GuardedReplyProxy(Serve(host), _ => false, afterNativeReply: type =>
        {
            if (type != "guarded_click_node") return Task.CompletedTask;
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
            host.EmitActionResult(request, true);
            if (Interlocked.Increment(ref sends) == 1) return Task.CompletedTask;
            accepted.TrySetResult();
            return release.Task;
        });
        using var source = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(8), 100, 65536);
        using var first = source.CreateGuardedUiClick(capture.Dispatch.Click);
        using var second = source.CreateGuardedUiClick(capture.Dispatch.Click);
        var active = first;
        var clock = new ActionClock();
        var run = clock.Begin();
        var operation = run.ApproveReplay(2, run.Limits.WaitTimeout, default)!;
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => { });
        var feed = new ReplayDriver.PumpFeed(clock, calls, run, () => { });
        GuardedUiReceipt? latest = null;
        var playback = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => active,
            _ => active = second, () => { }, _ => { }, (beforeStep, receipt) =>
            {
                if (capture.RetainClick(receipt, ref latest) is { } saved)
                    Assert.True(replayTrace.Record(capture, beforeStep, saved));
            }, TimeSpan.FromMilliseconds(5));
        var batch = new ReplayBatch(0, 2, $$"""{"schemaVersion":1,"steps":[{{ReplayClick}},{{ReplayClick}}]}""",
            "conditionSynchronized", 0, TimeSpan.FromSeconds(5));
        Assert.Equal(ReplayCheck.Approved, playback.Check(batch));
        var driver = RunMonitor.AwaitAsync(run, clock, clock, feed, token => playback.PlayAsync(batch, calls, token), _ => []).AsTask();
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            clock.Reach(operation.ResultDeadline);
            Assert.False((await driver.WaitAsync(TimeSpan.FromSeconds(3))).Completed);
            Assert.Equal(1, calls.ConfirmedCount);
            Assert.Equal(2, run.Budget.Snapshot.Actions);
            var snapshot = run.CapturePrimary();
            capture.CloseActionWaits(snapshot, ref latest, replay: replayTrace);
            Assert.Equal("TimedOut", latest!.Status);
            Assert.Equal("DispatchAttempted", latest.Stage);
            Assert.Null(latest.RequestId);
            await ConfirmCore(capture, snapshot);
            release.TrySetResult();
            Assert.NotNull(second.Receipt!.RequestId);
            Assert.Equal("TimedOut", latest.Status);
            Assert.Null(latest.RequestId);
            await capture.CompleteAsync(Outcome(snapshot.Primary), DateTimeOffset.UtcNow);
            var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
            var ended = Assert.Single(events, e => e.Type == "runner.action-unconfirmed");
            var replay = Assert.Single(events, e => e.Type == "runner.ui-replay" && e.Data.GetProperty("beforeStep").GetInt32() == 1);
            Assert.Equal(plan, replay.Data.GetProperty("planSha256").GetString());
            Assert.Equal(recording, replay.Data.GetProperty("recordingSha256").GetString());
            var evidence = replay.Data.GetProperty("receipt");
            Assert.Equal(JsonValueKind.Null, evidence.GetProperty("RequestId").ValueKind);
            Assert.Equal(ended.Data.GetProperty("ActionExecutionId").GetString(), evidence.GetProperty("ActionExecutionId").GetString());
            Assert.Equal(2, Volatile.Read(ref sends));
            Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
        }
        finally
        {
            release.TrySetResult();
            await driver.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
