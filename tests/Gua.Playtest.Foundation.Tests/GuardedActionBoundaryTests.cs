using System.Net;
using System.Net.Sockets;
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
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class GuaRunArtifactsTests
{
    private sealed class ActionClock : IClock, IRunObservationFeed
    {
        private long ticks;
        public TimeSpan Elapsed => TimeSpan.FromTicks(Volatile.Read(ref ticks));
        public void Reach(TimeSpan time) => Volatile.Write(ref ticks, time.Ticks);
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token) => new(Task.Delay(duration, token));
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
            => ValueTask.FromResult(new RunObservation(Elapsed, new([]), new([])));
        public ValueTask WaitForChangeAsync(CancellationToken token) => new(Task.Delay(Timeout.Infinite, token));
        public RunSession Begin()
        {
            var limit = TimeSpan.FromSeconds(5);
            var run = new RunSession(new(limit, limit, limit, limit, TimeSpan.FromSeconds(3),
                TimeSpan.FromMilliseconds(200), 4, 2, 1, 100), this, this);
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
        using var port = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        port.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var number = ((IPEndPoint)port.LocalEndPoint!).Port;
        using var source = new BridgeObservations($"ws://127.0.0.1:{number}/", GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var stop = new CancellationTokenSource();
        int diagnostics = 0, verified = 0, sends = 0;
        GuardedUiClick Acquire() => ScriptedUiExplore.AcquireClick(source, null, () => verified++, error =>
        {
            Assert.IsType<System.Net.WebSockets.WebSocketException>(error);
            diagnostics++;
            port.Dispose();
            Assert.True(host.StartInspectorBridge(number));
            if (cancel) stop.Cancel();
        }, stop.Token);
        if (cancel) Assert.Throws<OperationCanceledException>(Acquire);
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
            ScriptedUiExplore.AcquireClick(source, null, () => { }, _ => retries++, default));
        Assert.Equal("ObservationEpochChanged", error.Message);
        Assert.Equal(1, reads);
        Assert.Equal(0, retries);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "load", out _));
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
            var load = connection.LoadAsync("load", capture.RecordSetup, stop.Token).AsTask();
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
        await GuardedActionDriver.ExecuteAsync(run, clock, clock, before => { before(); return sent; },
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
        GuardedInputReceipt? sent = null;
        await GuardedActionDriver.ExecuteAsync(run, clock, clock,
            before => input.Send("send", GameInputVerb.Press, "move", () => { before(); stop.Cancel(); }, stop.Token),
            () => input.Poll("send"), r => sent = r, () => { }, stop.Token, false);
        Assert.True(stop.IsCancellationRequested);
        Assert.Equal(1, run.Budget.Snapshot.Actions);
        Assert.True(sent!.DispatchBegan);
        Assert.Equal(ConfirmedActionStage.Enqueued, sent.Stage);
        Assert.True(host.TryConsumeGameInput(out var request));
        Assert.Equal(request.RequestId, sent.RequestId);
        host.CompleteGameInput(request, true);
        Assert.False(host.TryConsumeGameInput(out _));
    }
}
