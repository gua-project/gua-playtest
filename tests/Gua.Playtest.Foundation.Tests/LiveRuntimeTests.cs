using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;
using Gua.Playtest.Cli;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

// Real native Player transport, synthetic one-pixel viewport, fake model.
// Separate assertions in fixtures/live-choice cover real game pixels and models.
public sealed partial class LivePlannerTests
{
    private const string Pixel = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
    private sealed class Board(int goal = 2) : IClock, IRunObservationFeed
    {
        private readonly Stopwatch time = Stopwatch.StartNew();
        public volatile bool Expired, Changed;
        public readonly TaskCompletionSource ChangeObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<string> Clicks = [];
        public int Frames;
        public TimeSpan Elapsed => time.Elapsed + (Expired ? TimeSpan.FromSeconds(10) : TimeSpan.Zero);
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token) => new(Task.Delay(delay, token));
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token) =>
            ValueTask.FromResult(new RunObservation(Elapsed, RunTests.Unit(Clicks.Count == goal ? "true" : "false"), new([])));
        public ValueTask WaitForChangeAsync(CancellationToken token) => new(Task.Delay(50, token));
        public void Draw(GuaRuntime host)
        {
            var swap = Changed;
            host.BeginFrame("board");
            host.RegisterNode(new("left", "button", swap ? "MOON" : "STAR", new(0, 0, 10, 10)));
            host.RegisterNode(new("right", "button", swap ? "STAR" : "MOON", new(15, 0, 10, 10)));
            host.EndFrame();
            if (swap) ChangeObserved.TrySetResult();
        }
        public async Task PumpAsync(GuaRuntime host, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                foreach (var id in new[] { "left", "right" })
                {
                    if (!host.TryConsumeAction(GuaActionType.Click, id, out var click)) continue;
                    Clicks.Enqueue(id);
                    host.EmitActionResult(click, true);
                }
                Draw(host);
                if (host.TryConsumeScreenshotRequest(out var request))
                {
                    Interlocked.Increment(ref Frames);
                    host.TryCompleteScreenshot(request, GuaScreenshotAvailability.Available, Pixel, 1, 1);
                }
                await Task.Delay(8);
            }
        }
    }

    private static string StartPlayer(GuaRuntime host, Board board)
    {
        host.SetObservationProfile(GuaObservationProfile.Player);
        host.SetPlayerScreenshotEnabled(true);
        host.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { }, GuaGameInputCapabilities.Semantic);
        host.PublishGameInputActions("board", Array.Empty<GuaGameInputActionDescriptor>());
        board.Draw(host);
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        return host.InspectorBridgeUrl;
    }

    [Theory]
    [InlineData("two")]
    [InlineData("changed")]
    [InlineData("cancel")]
    [InlineData("expired")]
    [InlineData("disconnect")]
    [InlineData("wrong-id")]
    [InlineData("loss-at-commit")]
    public async Task Native_player_admits_only_live_current_proposals_and_machine_goal(string mode)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        var board = new Board(mode == "loss-at-commit" ? 1 : 2);
        using var host = new GuaRuntime();
        var endpoint = new Uri(StartPlayer(host, board));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        var pump = board.PumpAsync(host, stop.Token);
        var max = mode == "two" ? 2 : 1;
        var limits = new ResourceLimits(20000, max, max, 5000, 5000, 7000, 5000, 1000, 0, 100, 65536, 100, 1024,
            8, 3, 1, 100000, 1024, 1024, 100000);
        var run = new RunSession(new(TimeSpan.FromSeconds(20), Bound, Bound, TimeSpan.FromSeconds(7), Bound,
            TimeSpan.FromSeconds(1), max, max, 1, 100), board, board, RunTests.Condition());
        // Inject a disconnect exactly as the committed action becomes visible.
        // Before commit we can still refuse for free. Afterwards no provider
        // may veto an input already charged to the Runner as attempted.
        if (mode == "loss-at-commit") peer.IsLost = () => run.Budget.Snapshot.Actions != 0;
        var connection = new GuaObservationConnection(endpoint, "fixture", "Player", board, null, null,
            100, 65536, Bound, () => { }, (_, _) => { });
        var confirmed = new ConcurrentQueue<string>();
        var explore = new PlayerUiExplore(endpoint, () => connection, board, ["left", "right"], 100, 65536,
            Bound, () => { }, run.PostException, r =>
            {
                connection.Dispatch.Click.Take();
                if (r.Status == "Succeeded") confirmed.Enqueue(r.ActionExecutionId!);
            }, _ => throw new InvalidOperationException("Unexpected recording"), (_, _) => { }, planner);
        try
        {
            await connection.IdentifyAsync(stop.Token);
            Assert.True(await explore.CheckAsync(stop.Token));
            Assert.Equal(0, peer.Opens);
            run.BeginPreparation();
            run.BeginRunning();
            var initial = await board.CaptureAsync(stop.Token);
            var prepared = new PreparedHost(new(run, board.Elapsed, initial, "test"), board, false);
            var driver = explore.ExecuteAsync(run, prepared, limits, "test-run", "Choose STAR.", null,
                new([], []), true, new OwnedCleanup(), caller.Token).AsTask();
            for (int n = 1; n <= max; n++)
            {
                var requested = peer.RequestedAsync();
                if (await Task.WhenAny(requested, driver) == driver) await driver;
                Assert.False(driver.IsCompleted, JsonSerializer.Serialize(new { run.Events, run.Exceptions, explore.Requests }));
                await requested;
                var payload = peer.Items("message").Last().GetProperty("content")[0].Text("text")!;
                var current = JsonSerializer.Deserialize<LiveInput>(payload, JsonSerializerOptions.Web)!;
                Assert.Equal(explore.DecisionReference!.DecisionRequestId, current.DecisionRequestId);
                Assert.Equal(max - n + 1, current.ActionsRemaining);
                Assert.Equal(max - n, current.DecisionsRemaining);
                if (mode == "changed")
                {
                    board.Changed = true;
                    await board.ChangeObserved.Task.WaitAsync(Bound);
                }
                if (mode == "cancel") caller.Cancel();
                if (mode == "expired") board.Expired = true;
                if (mode == "disconnect") peer.Drop();
                peer.Created(n);
                peer.Call(n, JsonSerializer.Serialize(new
                {
                    runId = current.RunId, decisionRequestId = mode == "wrong-id" ? "wrong" : current.DecisionRequestId,
                    basedOnObservationId = current.BasedOnObservationId, targetId = n == 1 ? "left" : "right"
                }));
                peer.Completed(n);
            }
            await driver.WaitAsync(stop.Token);
            Assert.True(await planner.BeginClose().WaitAsync(Bound));
            Assert.True(board.Frames >= max + 1);
            Assert.Equal(max, run.Budget.Snapshot.Decisions);
            if (mode == "loss-at-commit")
            {
                Assert.Equal(run.Budget.Snapshot.Actions, board.Clicks.Count);
                Assert.Equal(["left"], board.Clicks);
                Assert.Single(confirmed);
                return;
            }
            Assert.Equal(mode == "two" ? 2 : 0, run.Budget.Snapshot.Actions);
            Assert.Equal(mode == "two", run.GoalVerified);
            if (mode == "two")
            {
                Assert.Equal(RunReason.GoalSatisfied, run.Primary!.Cause.Reason);
                Assert.Equal(["left", "right"], board.Clicks);
                Assert.Equal(2, confirmed.Distinct().Count());
                Assert.Equal(["Succeeded", "Succeeded"], peer.Results);
            }
            else
            {
                Assert.Empty(board.Clicks);
                Assert.Empty(confirmed);
                Assert.DoesNotContain("Succeeded", peer.Results);
                if (mode == "expired") Assert.Contains(run.Events, e => e.Reason == RunReason.PlannerTimeout);
                if (mode == "disconnect") Assert.Equal(RunReason.PlannerConnectionFailure, run.Primary!.Cause.Reason);
                if (mode == "wrong-id") Assert.Equal(RunReason.PlannerOutputInvalid, run.Primary!.Cause.Reason);
            }
        }
        finally
        {
            caller.Cancel();
            await planner.BeginClose().WaitAsync(Bound);
            await explore.ReleaseAsync(default);
            await connection.ReleaseAsync(default);
            stop.Cancel();
            await pump;
        }
    }

    [Fact]
    public void Capturing_debug_or_unrelated_player_pixels_fails_before_the_screenshot_request()
    {
        using var host = new GuaRuntime();
        var endpoint = StartPlayer(host, new Board());
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Player, Bound, 100, 65536);
        var basis = source.ReadUiSnapshot(PlayerUiExplore.PublicReads("left")).Identity;
        foreach (var other in new[] { basis with { Profile = "Debug" }, basis with { SourceId = "another" },
            basis with { SessionEpoch = 2 + basis.SessionEpoch }, basis with { Revision = basis.Revision + 1 },
            basis with { FrameSequence = ulong.MaxValue } })
            Assert.Throws<InvalidOperationException>(() => source.CapturePlayerFrame(other, Bound, default));
        using var debug = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Bound, 100, 65536);
        Assert.Throws<InvalidOperationException>(() => debug.CapturePlayerFrame(basis, Bound, default));
        Assert.Throws<InvalidOperationException>(() => debug.CaptureVideoFrame(basis.SourceId, basis.SessionEpoch, 0, Bound, default));
        Assert.Throws<InvalidOperationException>(() => source.CaptureVideoFrame("another", basis.SessionEpoch, 0, Bound, default));
        Assert.Throws<InvalidOperationException>(() => source.CaptureVideoFrame(basis.SourceId, basis.SessionEpoch + 1, 0, Bound, default));
        Assert.Throws<InvalidOperationException>(() => source.CaptureVideoFrame(basis.SourceId, basis.SessionEpoch, ulong.MaxValue, Bound, default));
        Assert.False(host.TryConsumeScreenshotRequest(out _));
    }
}
