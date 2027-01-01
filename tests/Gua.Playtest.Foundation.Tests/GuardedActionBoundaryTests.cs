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
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Runner.Replay;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class GuaRunArtifactsTests
{
    private sealed class ActionClock : IClock, IRunObservationFeed
    {
        private long ticks;
        public readonly TaskCompletionSource Failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeSpan Elapsed => TimeSpan.FromTicks(Volatile.Read(ref ticks));
        private readonly List<(TimeSpan Due, TaskCompletionSource Ready)> timers = [];
        public bool ManualDelays { get; init; }
        public void Reach(TimeSpan time)
        {
            lock (timers)
            {
                Volatile.Write(ref ticks, time.Ticks);
                foreach (var timer in timers)
                    if (timer.Due <= time) timer.Ready.TrySetResult();
                timers.RemoveAll(timer => timer.Ready.Task.IsCompleted);
            }
        }
        public bool Frozen { get; init; }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token)
        {
            if (!ManualDelays || duration <= TimeSpan.Zero)
                return new(Task.Delay(Frozen && duration > TimeSpan.Zero ? Timeout.InfiniteTimeSpan : duration, token));
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (timers) timers.Add((Elapsed + duration, ready));
            return new(ready.Task.WaitAsync(token));
        }
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
            => ValueTask.FromResult(new RunObservation(Elapsed, new([]), RunTests.Unit(Failure.Task.IsCompleted ? "true" : "false", true)));
        public ValueTask WaitForChangeAsync(CancellationToken token) => new(Failure.Task.WaitAsync(token));
        public RunSession Begin(bool watchFailure = false, long maxActions = 4)
        {
            var limit = TimeSpan.FromSeconds(5);
            var run = new RunSession(new(limit, limit, limit, limit, TimeSpan.FromSeconds(3),
                TimeSpan.FromMilliseconds(200), maxActions, 2, 1, 100), this, this, failure: watchFailure ? RunTests.Condition(true) : null);
            run.BeginPreparation();
            run.BeginRunning();
            return run;
        }
    }

    private static string Serve(GuaRuntime host)
    {
        host.BeginFrame("title");
        host.RegisterNode(new("load", "button", "Load", new(0, 0, 10, 10)));
        host.EndFrame();
        host.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { });
        host.PublishGameInputActions("test", [new("move", "Move", GuaGameInputValueType.Button)]);
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        return host.InspectorBridgeUrl;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_failed_tcp_handshake_can_recover_only_before_dispatch_and_while_authorized(bool cancel)
    {
        using var host = new GuaRuntime();
        host.BeginFrame("title");
        host.RegisterNode(new("load", "button", "Load", new(0, 0, 10, 10)));
        host.EndFrame();
        // A bound, non-listening socket can leave connect pending on macOS.
        // Refuse the initial connection on a fully closed loopback endpoint.
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        using var source = new BridgeObservations($"ws://127.0.0.1:{number}/", GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var stop = new CancellationTokenSource();
        int diagnostics = 0, verified = 0, sends = 0;
        GuardedUiClick Acquire() => PlayerUiExplore.AcquireClick(source, null, () => verified++, error =>
        {
            var failure = Assert.IsType<System.Net.WebSockets.WebSocketException>(error);
            var http = Assert.IsType<HttpRequestException>(failure.InnerException);
            Assert.Equal(HttpRequestError.ConnectionError, http.HttpRequestError);
            Assert.Equal(SocketError.ConnectionRefused, Assert.IsType<SocketException>(http.InnerException).SocketErrorCode);
            diagnostics++;
            Assert.True(host.StartInspectorBridge(number));
            if (cancel) stop.Cancel();
        }, stop.Token);
        if (cancel) Assert.Equal(stop.Token, Assert.Throws<OperationCanceledException>(Acquire).CancellationToken);
        else
        {
            using var click = Acquire();
            Assert.Null(click.Receipt);
            var receipt = click.Click("load", () => sends++, stop.Token);
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
            Assert.Equal(request.RequestId, receipt.RequestId);
            host.EmitActionResult(request, true);
            Assert.True(click.Poll().Succeeded);
        }
        Assert.Equal(1, diagnostics);
        Assert.Equal(cancel ? 0 : 1, verified);
        Assert.Equal(cancel ? 0 : 1, sends);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
    }

    [Fact]
    public async Task A_stalled_websocket_handshake_cannot_open_a_second_connection()
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var source = new BridgeObservations($"ws://{port.LocalEndpoint}/", GuaObservationProfile.Debug,
            TimeSpan.FromSeconds(2), 100, 65536);
        int retries = 0, verified = 0;
        var pending = Task.Run(() => PlayerUiExplore.AcquireClick(source, null, () => verified++, _ => retries++, stop.Token));
        using var peer = await port.AcceptTcpClientAsync(stop.Token);
        // TCP connected and the HTTP upgrade arrived. Do not answer it.
        var prefix = new byte[4];
        await peer.GetStream().ReadExactlyAsync(prefix, stop.Token);
        Assert.Equal("GET "u8.ToArray(), prefix);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var unexpected = await pending.WaitAsync(stop.Token);
        });
        Assert.False(stop.IsCancellationRequested);
        Assert.Equal(0, retries);
        Assert.Equal(0, verified);
        Assert.False(port.Pending());
    }

    [Fact]
    public async Task An_epoch_mismatch_during_click_acquisition_cannot_open_another_owner()
    {
        using var host = new GuaRuntime();
        int reads = 0, retries = 0;
        await using var proxy = new GuardedReplyProxy(Serve(host), _ => false, (type, bytes) =>
        {
            if (type != "get_context_status") return bytes;
            reads++;
            var reply = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
            var status = reply["result"]!;
            status["sessionEpoch"] = status["sessionEpoch"]!.GetValue<ulong>() + 1;
            return System.Text.Encoding.UTF8.GetBytes(reply.ToJsonString());
        });
        using var source = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var error = Assert.Throws<InvalidOperationException>(() =>
            PlayerUiExplore.AcquireClick(source, null, () => { }, _ => retries++, default));
        Assert.Equal("ObservationEpochChanged", error.Message);
        Assert.Equal(1, reads);
        Assert.Equal(0, retries);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
    }

    [Theory]
    [InlineData("setup", 1999, 1)]
    [InlineData("setup", 2000, 0)]
    [InlineData("operation", 2000, 0)]
    [InlineData("preparation", 2000, 0)]
    public async Task An_attached_load_must_recheck_the_original_deadline_at_dispatch(string boundary, int now, int expected)
    {
        using var host = new GuaRuntime();
        var endpoint = Serve(host);
        var clock = new ActionClock();
        int armed = 0, checkedAtSend = 0, sends = 0;
        await using var proxy = new GuardedReplyProxy(endpoint, _ => false, afterNativeReply: type =>
        {
            if (type == "get_ui_tree") Volatile.Write(ref armed, 1);
            if (type == "guarded_click_node")
            {
                Interlocked.Increment(ref sends);
                Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
                host.EmitActionResult(request, true);
            }
            return Task.CompletedTask;
        });
        void VerifyOwner()
        {
            // Time advances while resolving the target. The timer continuation
            // is deliberately not signalled until after the dispatch decision.
            if (Interlocked.Exchange(ref armed, 0) == 0) return;
            Interlocked.Increment(ref checkedAtSend);
            clock.Reach(TimeSpan.FromMilliseconds(now));
        }
        var longLimit = TimeSpan.FromSeconds(8);
        TimeSpan Limit(string name) => boundary == name ? TimeSpan.FromSeconds(2) : longLimit;
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        var connector = new RuntimeRunConnector(uri => new(uri, "fixture", "Debug", clock, null, null, 100,
            65536, longLimit, VerifyOwner, (_, _) => { }) { Dispatch = capture.Dispatch });
        var launcher = new SystemProcessLauncher();
        var prepare = new HostPreparation(new(HostMode.Attach, PlayMode.Replay, new(proxy.Endpoint), "fixture", "2", "Debug",
            "real", ["observe_v1"], true, true, null, Limit("operation"), TimeSpan.FromMilliseconds(25), 1, longLimit)
            { RequiredFixtureId = "room" }, clock, launcher, connector, capture);
        var run = new RunSession(new(longLimit, Limit("preparation"), longLimit, longLimit, longLimit, longLimit, 1, 1, 1, 100), clock, clock);
        var approval = new ApprovedUiSetup("room", "load", HostMode.Attach, Limit("setup"));
        var cleanup = new OwnedCleanup();
        cleanup.Register(CleanupStage.InputRelease, connector.Pending.ReleaseAsync);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var outcome = await RunExecutor.ExecuteAsync(run, clock, cleanup,
            async (session, owned, token) => (await prepare.PrepareAsync(session, owned, approval.Bind(capture.RecordSetup), null, token)).Boundary,
            (_, _) => ValueTask.FromResult(true), timeout.Token);
        Assert.Equal(1, Volatile.Read(ref checkedAtSend));
        Assert.Equal(expected, Volatile.Read(ref sends));
        Assert.Null(launcher.Process);
        if (expected == 0)
        {
            Assert.Equal(RunReason.PreparationTimeout, outcome.Primary.Cause.Reason);
            Assert.Null(prepare.AcceptedSetup);
            Assert.Null(capture.Dispatch.Setup.Take());
        }
        else
        {
            Assert.Equal(SetupReceipt.Confirmed, prepare.AcceptedSetup?.Receipt);
            Assert.True(capture.SetupResult?.Succeeded);
        }
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
        using var survivor = new GuaWebSocketContext(endpoint, longLimit);
        Assert.True(survivor.GetContextStatus().IsClean);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_blocked_load_reply_preserves_the_attempt_without_inventing_a_request_id(bool aborted)
    {
        using var host = new GuaRuntime();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = new GuardedReplyProxy(Serve(host), _ => false, afterNativeReply: type =>
        {
            if (type != "guarded_click_node") return Task.CompletedTask;
            accepted.TrySetResult();
            return release.Task;
        });
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        var connection = new GuaObservationConnection(new(proxy.Endpoint), "fixture", "Debug", new ActionClock(),
            null, null, 100, 65536, TimeSpan.FromSeconds(5), () => { }, (_, _) => { }) { Dispatch = capture.Dispatch };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var primary = new PrimaryResult(aborted ? ResultStatus.Aborted : ResultStatus.Failed,
            new(aborted ? RunReason.Cancelled : RunReason.PreparationTimeout, RunPhase.Preparation, RunOrigin.Runner));
        try
        {
            await connection.IdentifyAsync(stop.Token);
            var load = connection.LoadAsync("load", capture.RecordSetup, () => { }, stop.Token).AsTask();
            try
            {
                await accepted.Task.WaitAsync(stop.Token);
                Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
                host.EmitActionResult(request, true);
                GuardedUiReceipt? playing = null;
                capture.CloseActionWaits(new(primary, [], []), ref playing);
            }
            finally { release.TrySetResult(); }
            Assert.Equal(SetupReceipt.Confirmed, await load);
            var receipt = Assert.IsType<GuardedUiReceipt>(capture.SetupResult);
            Assert.Equal(aborted ? "Aborted" : "TimedOut", receipt.Status);
            Assert.Equal("DispatchAttempted", receipt.Stage);
            Assert.Equal("load", receipt.NodeId);
            Assert.Null(receipt.RequestId);
            Assert.Null(receipt.Succeeded);
            Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
            await Confirm(capture, primary);
            await capture.CompleteAsync(Outcome(primary), DateTimeOffset.UtcNow);
            var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
            var end = Assert.Single(events, e => e.Type == "runner.action-unconfirmed");
            Assert.NotNull(receipt.ActionExecutionId);
            Assert.Equal(receipt.ActionExecutionId, end.Data.GetProperty("ActionExecutionId").GetString());
            Assert.Equal(capture.RunId, end.Data.GetProperty("RunId").GetString());
        }
        finally { Assert.True(await connection.ReleaseAsync(default)); }
    }

    [Fact]
    public async Task A_blocked_game_input_send_is_frozen_as_one_unknown_attempt()
    {
        using var host = new GuaRuntime();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = new GuardedReplyProxy(Serve(host), _ => false, afterNativeReply: type =>
        {
            if (type != "guarded_press_game_input_action") return Task.CompletedTask;
            accepted.TrySetResult();
            return release.Task;
        });
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var source = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var input = source.CreateGuardedGameInput(capture.RunId, 1, ["move"]);
        var primary = new PrimaryResult(ResultStatus.Aborted, new(RunReason.Cancelled, RunPhase.Execution, RunOrigin.Runner));
        var inputs = new Dictionary<string, GuardedInputReceipt>();
        var send = Task.Run(() => input.Send("move-1", GameInputVerb.Press, "move", () => { }, progress: capture.Dispatch.Input));
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(8));
            Assert.True(host.TryConsumeGameInput(out var request));
            host.CompleteGameInput(request, true);
            GuardedUiReceipt? playing = null;
            capture.CloseActionWaits(new(primary, [], []), ref playing, inputs);
        }
        finally { release.TrySetResult(); }
        Assert.NotNull((await send).RequestId);
        var frozen = Assert.Single(inputs).Value;
        Assert.Equal(ActionAttemptStatus.Aborted, frozen.Status);
        Assert.Equal(ConfirmedActionStage.DispatchAttempted, frozen.Stage);
        Assert.Null(frozen.RequestId);
        Assert.Null(frozen.Succeeded);
        Assert.Equal("move-1", frozen.ActionExecutionId);
        Assert.False(host.TryConsumeGameInput(out _));
        await Confirm(capture, primary);
        await capture.CompleteAsync(Outcome(primary), DateTimeOffset.UtcNow);
        var end = Assert.Single(GuaTraceReader.Read(capture.Trace.ArtifactPath).Events, e => e.Type == "runner.action-unconfirmed");
        Assert.Equal("move-1", end.Data.GetProperty("ActionExecutionId").GetString());
        Assert.Equal(capture.RunId, end.Data.GetProperty("RunId").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_ui_reply_cannot_stop_the_single_click_deadline(bool poll)
    {
        var clock = new ActionClock();
        var run = clock.Begin();
        await CheckBlockedClick(run, poll, () => clock.Reach(run.Limits.ActionTimeout),
            (click, progress) => GuardedActionDriver.ExecuteAsync(run, clock, clock, progress,
                before => click.Click("load", before, default), click.Poll, _ => { }, () => { }, default, true, click.Dispose).AsTask());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false, 1)]
    [InlineData(true, false, 1)]
    public async Task OnlyTheConfirmedFinalDispatchIsRetiredWhileGoalMonitoringContinues(bool poll, bool final, int maxActions = 4)
    {
        var clock = new ActionClock();
        var run = clock.Begin(watchFailure: true, maxActions: maxActions);
        GuardedUiReceipt? saved = null;
        var released = new TaskCompletionSource<GuardedUiReceipt?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Retire()
        {
            released.TrySetResult(saved);
            clock.Failure.TrySetResult();
        }
        var done = new GuardedUiReceipt(GuaRemoteDispatchState.Completed, true, 1, true, "host-completed",
            "fixture", 1, "Player", 1, "load");
        var pending = done with { State = GuaRemoteDispatchState.Enqueued, Succeeded = null, Reason = "enqueued" };
        var executing = GuardedActionDriver.ExecuteAsync(run, clock, clock, new GuardedDispatchProgress<GuardedUiReceipt>(),
            before => { before(); return poll ? pending : done; }, () => done, item => saved = item, () => { }, default, final, Retire)
            .AsTask();
        bool shouldRetire = final || maxActions == 1;
        if (shouldRetire)
        {
            // A missing early release must fail this assertion, not a later fixture timeout.
            await Task.WhenAny(released.Task, executing, Task.Delay(TimeSpan.FromSeconds(2)));
            if (!released.Task.IsCompleted) clock.Failure.TrySetResult();
        }
        Assert.True(await executing.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(shouldRetire, released.Task.IsCompleted);
        if (shouldRetire)
        {
            Assert.Same(done, await released.Task);
            Assert.Equal(RunReason.FailureCondition, run.Primary?.Cause.Reason);
        }
        else Assert.Null(run.Primary);
        Assert.Equal(1, run.Budget.Snapshot.Actions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_blocked_ui_reply_cannot_stop_the_replay_deadline(bool poll)
    {
        var clock = new ActionClock();
        var run = clock.Begin();
        var operation = run.ApproveReplay(1, run.Limits.WaitTimeout, default)!;
        int dispatches = 0;
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => dispatches++);
        var feed = new ReplayDriver.PumpFeed(clock, calls, run, () => { });
        await CheckBlockedClick(run, poll, () => clock.Reach(operation.ResultDeadline), (click, progress) =>
        {
            var batch = new ReplayBatch(0, 1,
                """{"schemaVersion":1,"steps":[{"action":"click","target":{"id":"load"},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false}]}""",
                "conditionSynchronized", 0, TimeSpan.FromSeconds(5));
            var playback = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
                _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5));
            Assert.Equal(ReplayCheck.Approved, playback.Check(batch));
            return RunMonitor.AwaitAsync(run, clock, clock, feed, token => playback.PlayAsync(batch, calls, token), _ => []).AsTask();
        });
        Assert.Equal(1, dispatches);
        Assert.Equal(0, calls.ConfirmedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cancellation_at_replay_progress_preserves_the_accepted_receipt(bool success)
    {
        using var host = new GuaRuntime();
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = source.CreateGuardedUiClick(capture.Dispatch.Click);
        var clock = new ActionClock();
        var run = clock.Begin();
        var operation = run.ApproveReplay(1, run.Limits.WaitTimeout, default)!;
        GuardedUiReceipt? latest = null, atProgress = null;
        using var stop = new CancellationTokenSource();
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => { }, count =>
        {
            atProgress = latest;
            stop.Cancel();
        });
        var batch = new ReplayBatch(0, 1,
            """{"schemaVersion":1,"steps":[{"action":"click","target":{"id":"load"},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false}]}""",
            "conditionSynchronized", 0, TimeSpan.FromSeconds(5));
        ulong? consumed = null;
        var playback = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { }, (_, receipt) =>
            {
                capture.RetainClick(receipt, ref latest);
                if (receipt.State != GuaRemoteDispatchState.Enqueued) return;
                Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
                consumed = request.RequestId;
                host.EmitActionResult(request, success, success ? GuaActionError.None : GuaActionError.InvalidArgument);
            }, TimeSpan.FromMilliseconds(5));
        Assert.Equal(ReplayCheck.Approved, playback.Check(batch));
        var task = playback.PlayAsync(batch, calls, stop.Token).AsTask();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!task.IsCompleted)
        {
            var pending = calls.WaitAsync(timeout.Token).AsTask();
            if (await Task.WhenAny(pending, task) == task) break;
            await pending;
            calls.Pump(timeout.Token);
            await calls.ObservationReady.WaitAsync(timeout.Token);
        }
        try { await task; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(1, calls.ConfirmedCount);
        run.Evaluate(cancelled: true);
        var snapshot = run.CapturePrimary();
        Assert.DoesNotContain(snapshot.Events, e => e.Reason == RunReason.ActionUnconfirmed);
        capture.CloseActionWaits(snapshot, ref latest);
        Assert.NotNull(consumed);
        Assert.Equal(consumed, latest!.RequestId);
        Assert.Equal(success, latest.Succeeded);
        Assert.Equal("HostCompleted", latest.Stage);
        Assert.Equal(success ? "Succeeded" : "Failed", latest.Status);
        Assert.Equal(latest, atProgress);
        await ConfirmCore(capture, snapshot);
        await capture.CompleteAsync(Outcome(snapshot.Primary), DateTimeOffset.UtcNow);
        Assert.DoesNotContain(GuaTraceReader.Read(capture.Trace.ArtifactPath).Events, e => e.Type == "runner.action-unconfirmed");
    }

    internal static async Task CheckBlockedClick(RunSession run, bool poll, Action expire,
        Func<GuardedUiClick, GuardedDispatchProgress<GuardedUiReceipt>, Task> execute)
    {
        using var host = new GuaRuntime();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sends = 0, polls = 0;
        await using var proxy = new GuardedReplyProxy(Serve(host), _ => false, afterNativeReply: type =>
        {
            if (type == "guarded_click_node")
            {
                Interlocked.Increment(ref sends);
                Assert.True(host.TryConsumeAction(GuaActionType.Click, "load", out var request));
                host.EmitActionResult(request, true);
            }
            if (type == "guarded_poll_action") Interlocked.Increment(ref polls);
            if (type != (poll ? "guarded_poll_action" : "guarded_click_node")) return Task.CompletedTask;
            accepted.TrySetResult();
            return release.Task;
        });
        using var source = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(8), 100, 65536);
        var progress = new GuardedDispatchProgress<GuardedUiReceipt>();
        using var click = source.CreateGuardedUiClick(progress);
        var driver = Task.Run(() => execute(click, progress));
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            expire();
            Assert.Same(driver, await Task.WhenAny(driver, Task.Delay(TimeSpan.FromSeconds(2))));
            await driver;
            Assert.Contains(run.Events, e => e.Reason == RunReason.WaitExpired);
            Assert.Contains(run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
            var attempt = Assert.IsType<GuardedUiReceipt>(progress.Take());
            Assert.Equal("DispatchAttempted", attempt.Stage);
            Assert.Null(attempt.RequestId);
        }
        finally
        {
            release.TrySetResult();
            await driver.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.NotNull(click.Receipt!.RequestId);
        Assert.Equal(1, Volatile.Read(ref sends));
        Assert.Equal(poll ? 1 : 0, Volatile.Read(ref polls));
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
    }

    [Fact]
    public async Task A_blocked_send_cannot_stop_the_original_result_deadline() => await MonitorBlockedSend(false);

    [Fact]
    public async Task A_blocked_send_cannot_mask_a_failure_condition() => await MonitorBlockedSend(true);

    private async Task MonitorBlockedSend(bool failure)
    {
        using var host = new GuaRuntime();
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<GuardedInputReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var proxy = new GuardedReplyProxy(Serve(host), _ => false, afterNativeReply: type =>
        {
            if (type != "guarded_press_game_input_action") return Task.CompletedTask;
            accepted.TrySetResult();
            return release.Task;
        });
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        using var source = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(8), 100, 65536);
        using var input = source.CreateGuardedGameInput(capture.RunId, 1, ["move"]);
        var clock = new ActionClock();
        var run = clock.Begin(failure);
        var inputs = new Dictionary<string, GuardedInputReceipt>();
        var driver = Task.Run(async () => await GuardedActionDriver.ExecuteAsync(run, clock, clock, capture.Dispatch.Input, before =>
        {
            var reply = input.Send("move-1", GameInputVerb.Press, "move", before, progress: capture.Dispatch.Input);
            late.TrySetResult(reply);
            return reply;
        }, () => input.Poll("move-1"), r => inputs[r.ActionExecutionId] = r, () => { }, default, true));
        try
        {
            await accepted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(host.TryConsumeGameInput(out var request));
            host.CompleteGameInput(request, true);
            if (failure) clock.Failure.TrySetResult();
            else clock.Reach(run.Limits.ActionTimeout);
            Assert.Same(driver, await Task.WhenAny(driver, Task.Delay(TimeSpan.FromSeconds(2))));
            Assert.False(await driver);
            Assert.False(late.Task.IsCompleted);
            var snapshot = run.CapturePrimary();
            Assert.Contains(snapshot.Events, e => e.Reason == RunReason.ActionUnconfirmed);
            Assert.Contains(snapshot.Events, e => e.Reason == (failure ? RunReason.FailureCondition : RunReason.WaitExpired));
            Assert.Equal(1, run.Budget.Snapshot.Actions);
            GuardedUiReceipt? playing = null;
            capture.CloseActionWaits(snapshot, ref playing, inputs);
        }
        finally
        {
            release.TrySetResult();
            await driver.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.NotNull((await late.Task.WaitAsync(TimeSpan.FromSeconds(8))).RequestId);
        var frozen = Assert.Single(inputs).Value;
        Assert.Equal(failure ? ActionAttemptStatus.Aborted : ActionAttemptStatus.TimedOut, frozen.Status);
        Assert.Equal(ConfirmedActionStage.DispatchAttempted, frozen.Stage);
        Assert.Null(frozen.RequestId);
        Assert.Null(frozen.Succeeded);
        Assert.Equal("move-1", frozen.ActionExecutionId);
        Assert.False(host.TryConsumeGameInput(out _));
    }

    [Fact]
    public async Task A_staged_scripted_proposal_without_dispatch_has_no_approval()
    {
        var store = Store();
        await using var capture = new GuaRunArtifacts(store, Metadata, Limits, Options(), Redactor);
        capture.Observe("basis", ObservationBoundary.Before, capture.Trace.Mark("public"),
            "planner-public", "Player UI point snapshot", "snapshot", new("host", "1"));
        capture.Dispatch.ClickProposal = new(capture.RunId, "rejected", "basis");
        GuardedUiReceipt? latest = null;
        var primary = Primary(false);
        capture.CloseActionWaits(new(primary, [], []), ref latest);
        Assert.Null(latest);
        await Confirm(capture, primary);
        await capture.CompleteAsync(Outcome(primary), DateTimeOffset.UtcNow);
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(store.DirectoryPath, "primary.json")));
        Assert.Empty(document.RootElement.GetProperty("decisions").EnumerateArray());
        Assert.DoesNotContain(GuaTraceReader.Read(capture.Trace.ArtifactPath).Events, e => e.Type == "planner.reference");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_blocked_scripted_send_freezes_the_approved_public_observation(bool updateUnrelatedNode)
        => ReplayProfileTests.WithProfileAsync("Player", updateUnrelatedNode ? "scripted-ui-click-host-refresh" : "scripted-ui-click-host-no-result",
            async (profile, endpoint, pid) =>
        {
            Assert.Equal("player", profile);
            var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var proxy = new GuardedReplyProxy(endpoint, _ => false, afterNativeReply: type =>
            {
                if (type != "guarded_click_node") return Task.CompletedTask;
                accepted.TrySetResult();
                return release.Task;
            }, maxConnections: 24);
            // The proxy blocks until the game consumes the click. Neither the
            // clock nor its timers may advance with wall time during that wait.
            var clock = new ActionClock { ManualDelays = true };
            var run = clock.Begin();
            var store = Store();
            await using var capture = new GuaRunArtifacts(store, Metadata, Limits, Options(), Redactor);
            var timeout = TimeSpan.FromSeconds(8);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var connection = new GuaObservationConnection(new(endpoint), "fixture", "Player", clock,
                null, null, 100, 65536, timeout, () => { }, (_, _) => { }) { Dispatch = capture.Dispatch };
            var observations = new Dictionary<string, (string TraceId, ulong Revision)>();
            GuardedClickRecording? recording = null;
            GuardedUiReceipt? latest = null;
            var explore = new PlayerUiExplore(new(proxy.Endpoint), () => connection, clock, ["start"], 100, 65536,
                timeout, () => { }, run.PostException, r => capture.RetainClick(r, ref latest),
                click => recording = new(click, "start", _ => true, data => data, 65536, 100, 1024, deadline.Token),
                (id, snapshot) => observations.Add(id, (capture.Observe(id, ObservationBoundary.Before, capture.Trace.Mark("public"),
                    "planner-public", "Player UI point snapshot", "snapshot", new(snapshot.Identity.SourceId,
                        snapshot.Identity.SessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture))), snapshot.Identity.Revision)));
            try
            {
                await connection.IdentifyAsync(deadline.Token);
                Assert.True(await explore.CheckAsync(deadline.Token));
                if (updateUnrelatedNode)
                {
                    await File.WriteAllTextAsync(pid + ".refresh", "", deadline.Token);
                    while (!File.Exists(pid + ".refreshed")) await Task.Delay(5, deadline.Token);
                }
                var initial = await clock.CaptureAsync(deadline.Token);
                var prepared = new PreparedHost(new(run, clock.Elapsed, initial, "test"), clock, false);
                var limits = new ResourceLimits(5000, 4, 2, 5000, 5000, 5000, 3000, 1000, 0, 100, 65536, 100, 1024,
                    8, 3, 1, 100000, 1024, 1024, 100000);
                var driver = explore.ExecuteAsync(run, prepared, limits, capture.RunId, "Start", null, new([], []), false,
                    new OwnedCleanup(), deadline.Token).AsTask();
                await Task.WhenAny(accepted.Task, driver).WaitAsync(deadline.Token);
                if (driver.IsCompleted) await driver;
                Assert.True(accepted.Task.IsCompleted, JsonSerializer.Serialize(new { run.Events, run.Exceptions, explore.Requests }));
                while (!File.Exists(pid + ".consumed")) await Task.Delay(5, deadline.Token);
                clock.Reach(run.NextRealEvaluationAt);
                Assert.False(await driver.WaitAsync(TimeSpan.FromSeconds(3)));
                var snapshot = run.CapturePrimary();
                Assert.Contains(snapshot.Events, e => e.Reason == RunReason.ActionUnconfirmed);
                capture.CloseActionWaits(snapshot, ref latest);
                Assert.Equal("DispatchAttempted", latest!.Stage);
                Assert.Equal("TimedOut", latest.Status);
                Assert.Null(latest.RequestId);
                await ConfirmCore(capture, snapshot);
                release.TrySetResult();
                await recording!.ReleaseAsync(deadline.Token);
                await explore.ReleaseAsync(deadline.Token);
                Assert.Equal("TimedOut", latest.Status);
                Assert.Null(latest.RequestId);
                await capture.CompleteAsync(Outcome(snapshot.Primary), DateTimeOffset.UtcNow);
                var proposal = Assert.IsType<PlayerUiExplore.ProposalReference>(explore.DecisionReference);
                var basis = observations[proposal.BasedOnObservationId];
                if (updateUnrelatedNode) Assert.True(latest.Revision > basis.Revision);
                Assert.Equal(observations.Values.Max(x => x.Revision), latest.Revision);
                using var primary = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(store.DirectoryPath, "primary.json")));
                var decision = Assert.Single(primary.RootElement.GetProperty("decisions").EnumerateArray());
                Assert.Equal(proposal.DecisionRequestId, decision.GetProperty("decisionId").GetString());
                Assert.Equal(basis.TraceId, decision.GetProperty("observationId").GetString());
                Assert.Equal("Approved", decision.GetProperty("reasonCode").GetString());
                Assert.Equal("click", decision.GetProperty("actionId").GetString());
                var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
                var reference = Assert.Single(events, e => e.Type == "planner.reference");
                Assert.Equal(proposal.DecisionRequestId, reference.Data.GetProperty("decisionId").GetString());
                Assert.Equal(basis.TraceId, reference.Data.GetProperty("observationId").GetString());
                var click = Assert.Single(events, e => e.Type == "runner.explore-ui-click");
                Assert.Equal(proposal.BasedOnObservationId, click.Data.GetProperty("decisionReference").GetProperty("BasedOnObservationId").GetString());
                Assert.Single(events, e => e.Type == "runner.action-unconfirmed");
                Assert.Equal("1", await File.ReadAllTextAsync(pid + ".clicks"));
            }
            finally
            {
                release.TrySetResult();
                if (recording is not null) await recording.ReleaseAsync(deadline.Token);
                await explore.ReleaseAsync(default);
                await connection.ReleaseAsync(default);
            }
        });

    [Fact]
    public async Task An_unaccepted_explore_failure_retains_the_negative_reply_without_claiming_its_deadline()
    {
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        GuardedUiReceipt? click = null;
        var evidence = new PlayerUiExplore.ClickEvidence(value => click = value);
        var reply = new GuardedUiReceipt(GuaRemoteDispatchState.Completed, true, 12, false, "host-completed",
            "fixture", 1, "Player", 3, "buy", (int)GuaActionError.InvalidArgument) { ActionExecutionId = "purchase-1" };
        evidence.Receive(reply);
        Assert.Equal("Pending", click!.Status);
        var primary = new PrimaryResult(ResultStatus.Failed, new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host));
        capture.CloseActionWaits(new(primary, [new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Host)], []), ref click);
        Assert.Equal("TimedOut", click!.Status);
        Assert.Equal("HostCompleted", click.Stage);
        Assert.False(click.Succeeded);
        Assert.Equal(reply.RequestId, click.RequestId);
        Assert.Equal(reply.GuaErrorCode, click.GuaErrorCode);
        await Confirm(capture, primary);
        await capture.CompleteAsync(Outcome(primary), DateTimeOffset.UtcNow);
        var end = Assert.Single(GuaTraceReader.Read(capture.Trace.ArtifactPath).Events, e => e.Type == "runner.action-unconfirmed");
        Assert.Equal("purchase-1", end.Data.GetProperty("ActionExecutionId").GetString());
        Assert.False(end.Data.GetProperty("Succeeded").GetBoolean());
        Assert.Equal(reply.GuaErrorCode, end.Data.GetProperty("GuaErrorCode").GetInt32());
    }

    [Fact]
    public async Task A_host_completion_alone_cannot_prove_that_setup_met_its_deadline()
    {
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        var primary = new PrimaryResult(ResultStatus.Failed, new(RunReason.PreparationTimeout, RunPhase.Preparation, RunOrigin.Runner));
        capture.RecordSetup(new(GuaRemoteDispatchState.Completed, true, 12, true, "host-completed",
            "fixture", 1, "Player", 3, "load") { ActionExecutionId = "load-1" });
        capture.Record(new(PreparationStage.Setup, PreparationCode.Timeout));
        GuardedUiReceipt? playing = null;
        capture.CloseActionWaits(new(primary, [], []), ref playing);
        capture.Record(new(PreparationStage.Setup, PreparationCode.Completed));
        var receipt = Assert.IsType<GuardedUiReceipt>(capture.SetupResult);
        Assert.Equal("TimedOut", receipt.Status);
        Assert.Equal("HostCompleted", receipt.Stage);
        Assert.True(receipt.Succeeded);
        Assert.Equal(12UL, receipt.RequestId);
        await Confirm(capture, primary);
        await capture.CompleteAsync(Outcome(primary), DateTimeOffset.UtcNow);
        var events = GuaTraceReader.Read(capture.Trace.ArtifactPath).Events;
        Assert.DoesNotContain(events, e => e.Type == "runner.setup-click");
        var end = Assert.Single(events, e => e.Type == "runner.action-unconfirmed");
        Assert.Equal("TimedOut", end.Data.GetProperty("Status").GetString());
        Assert.True(end.Data.GetProperty("Succeeded").GetBoolean());
    }

    [Fact]
    public async Task A_result_at_the_action_deadline_does_not_promote_the_enqueued_attempt_to_success()
    {
        var clock = new ActionClock();
        var run = clock.Begin();
        await using var capture = new GuaRunArtifacts(Store(), Metadata, Limits, Options(), Redactor);
        GuardedUiReceipt? current = null;
        var sent = new GuardedUiReceipt(GuaRemoteDispatchState.Enqueued, true, 18, null, "enqueued",
            "fixture", 1, "Player", 3, "buy") { ActionExecutionId = "intent", RunId = capture.RunId };
        await GuardedActionDriver.ExecuteAsync(run, clock, clock, capture.Dispatch.Click, before => { before(); return sent; },
            () =>
            {
                clock.Reach(run.Limits.ActionTimeout);
                return sent with { State = GuaRemoteDispatchState.Completed, Succeeded = true };
            }, r => current = r, () => { }, default, false);
        var snapshot = run.CapturePrimary();
        Assert.Contains(snapshot.Events, e => e.Reason == RunReason.ActionUnconfirmed);
        Assert.Contains(snapshot.Events, e => e.Reason == RunReason.WaitExpired);
        capture.CloseActionWaits(snapshot, ref current);
        Assert.Equal("TimedOut", current!.Status);
        Assert.Equal(18UL, current.RequestId);
        await ConfirmCore(capture, snapshot);
        await capture.CompleteAsync(new(snapshot.Primary, snapshot.Events, [], snapshot.Exceptions), DateTimeOffset.UtcNow);
        var end = Assert.Single(GuaTraceReader.Read(capture.Trace.ArtifactPath).Events, e => e.Type == "runner.action-unconfirmed");
        Assert.Equal("TimedOut", end.Data.GetProperty("Status").GetString());
    }

    [Fact]
    public async Task Cancellation_at_the_input_commit_point_cannot_refund_a_started_dispatch()
    {
        using var host = new GuaRuntime();
        using var source = new BridgeObservations(Serve(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(3), 100, 65536);
        using var input = source.CreateGuardedGameInput("run", 1, ["move"]);
        using var stop = new CancellationTokenSource();
        var clock = new ActionClock();
        var run = clock.Begin();
        var progress = new GuardedDispatchProgress<GuardedInputReceipt>();
        GuardedInputReceipt? observed = null;
        await GuardedActionDriver.ExecuteAsync(run, clock, clock, progress,
            before => input.Send("send", GameInputVerb.Press, "move", () => { before(); stop.Cancel(); }, stop.Token, progress),
            () => input.Poll("send"), r => observed = r, () => { }, stop.Token, false);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        // Cancellation may close the monitor before the SDK returns to the
        // owner. Check both the frozen attempt and the actual transport reply.
        var sent = Assert.Single(input.Attempts);
        Assert.True((observed ?? progress.Take())!.DispatchBegan);
        Assert.True(sent.DispatchBegan);
        Assert.Equal(ConfirmedActionStage.Enqueued, sent.Stage);
        Assert.True(host.TryConsumeGameInput(out var request));
        Assert.Equal(request.RequestId, sent.RequestId);
        host.CompleteGameInput(request, true);
        Assert.False(host.TryConsumeGameInput(out _));
    }
}
