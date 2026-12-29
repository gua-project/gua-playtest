using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Runtime;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

// Exercise the public NuGet client against the packaged native runtime.
// Forward real replies and inject only the specified fault, never a success.
public sealed class SdkGameTimeTests
{
    private static readonly GameTimeSettings Step = new(GameTimeSettings.Step, 3, RequiredScope: ["gameLogic"]);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static string Start(GuaRuntime host)
    {
        host.EnableGameInput(GuaGameInputCapabilities.Semantic | GuaGameInputCapabilities.Keyboard, () => { });
        host.PublishGameInputActions("game", [new("move", "Move", GuaGameInputValueType.Button, Holdable: true)]);
        host.BindGameTime(new(20000, GuaGameTimeScope.GameLogic, GuaGameTimeControls.All), _ => { }, scale: .75);
        host.BeginFrame("test");
        host.EndFrame();
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        return host.InspectorBridgeUrl;
    }

    private static async Task Pump(GuaRuntime host, Task task, CancellationToken token)
    {
        while (!task.IsCompleted)
        {
            token.ThrowIfCancellationRequested();
            while (host.TryConsumeGameInput(out var input)) host.CompleteGameInput(input, true);
            host.PumpGameTime();
            host.BeginFrame("test");
            host.EndFrame();
            await Task.Delay(2, token);
        }
        await task;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PressAndCleanupUseTheTimeOwner(bool slow)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Timeout, 100, 65536);
        var identity = source.Identify();
        var settings = slow ? new GameTimeSettings(GameTimeSettings.Slow, Scale: .5, RequiredScope: ["gameLogic"]) : Step;
        var requests = new ConcurrentQueue<(int Connection, string Command)>();
        await using var proxy = new GuardedReplyProxy(endpoint, _ => false,
            observed: (connection, command) => requests.Enqueue((connection, command)));
        using var time = GuaGameTime.ForGameInput(settings, new(proxy.Endpoint), Timeout, 65536, () => { });
        Assert.Equal(!slow, time.SupportsTimedSegments);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, Timeout, limit.Token);
        using var input = source.CreateGuardedGameInput("run", 1, ["move"], time: time);
        int sent = 0;
        var press = input.Send("one", GameInputVerb.Press, "move", () => sent++, limit.Token);
        Assert.Equal(ConfirmedActionStage.Enqueued, press.Stage);
        Assert.Equal(ActionAttemptStatus.Pending, input.Poll("one").Status);
        Assert.True(host.TryConsumeGameInput(out var request));
        Assert.Equal(GuaGameInputOperation.Press, request.Operation);
        Assert.Equal(press.RequestId, request.RequestId);
        host.CompleteGameInput(request, true);
        Assert.Equal(ActionAttemptStatus.Succeeded, input.Poll("one").Status);
        Assert.Equal(1, sent);
        if (!slow) await Pump(host, time.StepAsync(limit.Token).AsTask(), limit.Token);
        var release = time.ReleaseAsync(limit.Token).AsTask();
        await Pump(host, release, limit.Token);
        Assert.True(await release);
        // A completed one-shot press leaves no held input and needs no cleanup request.
        // Check the actual connections, including both pending and completed polls.
        var owner = Assert.Single(requests, r => r.Command == "game_time_acquire").Connection;
        Assert.Equal(owner, Assert.Single(requests, r => r.Command == "guarded_press_game_input_action").Connection);
        Assert.Equal(owner, Assert.Single(requests, r => r.Command == (slow ? "game_time_slow" : "game_time_step")).Connection);
        Assert.Equal(owner, Assert.Single(requests, r => r.Command == "game_time_release").Connection);
        Assert.Equal(new[] { owner, owner }, requests.Where(r => r.Command == "guarded_poll_game_input").Select(r => r.Connection));
        var restored = host.GetGameTime();
        Assert.False(restored.Controlled);
        Assert.False(restored.Paused);
        Assert.Equal(.75, restored.Scale);
        Assert.Equal(GuaGameTimeCleanup.Confirmed, restored.Cleanup);
        var report = time.Report(null);
        Assert.Equal("confirmed", report.InputRelease);
        Assert.Equal("confirmed", report.Restoration);
        if (!slow) Assert.Equal(60000UL, report.GameElapsedUs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ContradictoryPressIsNeitherARejectionNorAnAcknowledgement(bool ok)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Timeout, 100, 65536);
        var identity = source.Identify();
        var sent = 0;
        await using var proxy = new GuardedReplyProxy(endpoint, _ => false, (command, bytes) =>
        {
            if (command != "guarded_press_game_input_action") return bytes;
            Interlocked.Increment(ref sent);
            var reply = JsonNode.Parse(bytes)!.AsObject();
            reply["error"] = "invalid_value"; // contradicts the native requestId
            reply["ok"] = ok;
            return JsonSerializer.SerializeToUtf8Bytes(reply);
        });
        using var time = GuaGameTime.ForGameInput(Step, new(proxy.Endpoint), Timeout, 65536, () => { });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, Timeout, limit.Token);
        using var input = source.CreateGuardedGameInput("run", 1, ["move"], time: time);
        Assert.Throws<InvalidDataException>(() => input.Send("one", GameInputVerb.Press, "move", () => { }, limit.Token));
        var attempt = Assert.Single(input.Attempts);
        Assert.Equal(GuaRemoteDispatchState.Uncertain, attempt.State);
        Assert.Equal(ConfirmedActionStage.DispatchAttempted, attempt.Stage);
        Assert.Equal(1, sent);
        var release = time.ReleaseAsync(limit.Token).AsTask();
        await Pump(host, release, limit.Token);
        Assert.False(await release);
        Assert.Equal("confirmed", time.Report(null).Restoration);
    }

    [Fact]
    public async Task DeclinedInputReservationNeverReachesTheHost()
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Timeout, 100, 65536);
        var identity = source.Identify();
        using var time = GuaGameTime.ForGameInput(Step, new(endpoint), Timeout, 65536, () => { });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, Timeout, limit.Token);
        using var input = source.CreateGuardedGameInput("run", 1, ["move"], time: time);
        Assert.Throws<InvalidOperationException>(() => input.Send("denied", GameInputVerb.Press, "move",
            () => throw new InvalidOperationException("reservation declined"), limit.Token));
        Assert.False(Assert.Single(input.Attempts).DispatchBegan);
        Assert.False(host.TryConsumeGameInput(out _));
        await time.ReleaseAsync(limit.Token);
        Assert.Equal("confirmed", time.Report(null).Restoration);
    }

    [Theory]
    [InlineData(GameTimeSettings.Real)]
    [InlineData(GameTimeSettings.Step)]
    [InlineData(GameTimeSettings.Slow)]
    public async Task SdkControlsOnlyTheSelectedClockAndRestoresOriginalScale(string mode)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Timeout, 100, 65536);
        var identity = source.Identify();
        var settings = mode switch
        {
            GameTimeSettings.Real => GameTimeSettings.Default,
            GameTimeSettings.Step => Step,
            _ => new GameTimeSettings(GameTimeSettings.Slow, Scale: .5, RequiredScope: ["gameLogic"])
        };
        using var time = new GuaGameTime(settings, new(endpoint), Timeout, 65536, () => { });
        Assert.False(time.SupportsTimedSegments);
        Assert.Throws<ArgumentException>(() => new GuaGameTime.StepHost(time, ["move"], 100));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, Timeout, limit.Token);
        var applied = host.GetGameTime();
        Assert.Equal(mode != GameTimeSettings.Real, applied.Controlled);
        Assert.Equal(mode == GameTimeSettings.Step, applied.Paused);
        Assert.Equal(mode == GameTimeSettings.Slow ? .5 : .75, applied.Scale);
        if (time.Stepping) await Pump(host, time.StepAsync(limit.Token).AsTask(), limit.Token);
        Assert.True(await time.ReleaseAsync(limit.Token));
        Assert.False(host.GetGameTime().Controlled);
        Assert.Equal(.75, host.GetGameTime().Scale);
        var result = time.Report(null);
        Assert.Equal(mode, result.AppliedMode);
        Assert.Equal(mode == GameTimeSettings.Real ? "not-required" : "confirmed", result.Restoration);
        if (time.Stepping) Assert.Equal(60000UL, result.GameElapsedUs);
    }

    [Fact]
    public async Task LostSdkReleaseReplyCanOnlyBeObservedOnANewConnection()
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Timeout, 100, 65536);
        var identity = source.Identify();
        var requests = new ConcurrentQueue<(int Connection, string Command)>();
        await using var proxy = new GuardedReplyProxy(endpoint, command => command == "game_time_release",
            observed: (connection, command) => requests.Enqueue((connection, command)));
        using var time = new GuaGameTime(Step, new(proxy.Endpoint), Timeout, 65536, () => { });
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, Timeout, limit.Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            time.StepAsync(limit.Token, () => throw new InvalidOperationException("late")).AsTask());
        Assert.DoesNotContain(requests, r => r.Command == "game_time_step");
        Assert.False(await time.ReleaseAsync(limit.Token));
        var owner = Assert.Single(requests, r => r.Command == "game_time_acquire").Connection;
        Assert.Equal(owner, Assert.Single(requests, r => r.Command == "game_time_release").Connection);
        Assert.Contains(requests, r => r.Command == "get_game_time" && r.Connection != owner);
        Assert.DoesNotContain(requests, r => r.Connection != owner && r.Command.StartsWith("game_time_", StringComparison.Ordinal));
        Assert.Equal("confirmed", time.Report(null).InputRelease);
        Assert.Equal("confirmed", time.Report(null).Restoration);
        Assert.False(host.GetGameTime().Controlled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AmbiguousStepEnvelopeStopsOwnerWithoutResending(bool timed)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var source = new BridgeObservations(endpoint, GuaObservationProfile.Debug, Timeout, 100, 65536);
        var identity = source.Identify();
        var steps = 0;
        await using var fault = new GuardedReplyProxy(endpoint, _ => false, (command, bytes) =>
        {
            if (command != "game_time_step") return bytes;
            Interlocked.Increment(ref steps);
            var reply = JsonNode.Parse(bytes)!.AsObject();
            reply.Add("OK", false); // Contradicts the real ok:true. 1.5.5 rejects case aliases.
            return JsonSerializer.SerializeToUtf8Bytes(reply);
        });
        using var time = timed
            ? GuaGameTime.ForGameInput(Step, new(fault.Endpoint), Timeout, 65536, () => { })
            : new GuaGameTime(Step, new(fault.Endpoint), Timeout, 65536, () => { });
        Assert.Equal(timed, time.SupportsTimedSegments);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, Timeout, limit.Token);
        var step = time.StepAsync(limit.Token).AsTask();
        await Assert.ThrowsAsync<InvalidDataException>(() => Pump(host, step, limit.Token));
        Assert.Equal(1, steps);
        var release = time.ReleaseAsync(limit.Token).AsTask();
        await Pump(host, release, limit.Token);
        Assert.False(await release);
        Assert.Null(time.Report(null).GameElapsedUs);
        Assert.Equal("confirmed", time.Report(null).Restoration);
    }
}
