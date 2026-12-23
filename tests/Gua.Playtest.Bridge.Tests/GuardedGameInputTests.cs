using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.GuaIntegration;
using Gua.Runtime;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

public sealed class GuardedGameInputTests
{
    private static string Start(GuaRuntime host)
    {
        host.EnableGameInput(GuaGameInputCapabilities.Semantic | GuaGameInputCapabilities.Keyboard, () => { });
        host.PublishGameInputActions("training", [
            new("move", "Move", GuaGameInputValueType.Button, Holdable: true),
            new("attack", "Attack", GuaGameInputValueType.Button),
            new("save", "Save", GuaGameInputValueType.Button, RequiresConfirmation: true),
            new("pause", "Pause", GuaGameInputValueType.Button, Active: false),
            new("text", "Text", GuaGameInputValueType.Text),
            new("aim", "Aim in the current direction", GuaGameInputValueType.Vector2)
        ]);
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        int number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        return host.InspectorBridgeUrl;
    }

    private static BridgeObservations Observe(string endpoint) =>
        new(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(2), 100, 65536);

    [Fact]
    public void Discovery_preserves_the_original_action_map_including_non_button_definitions()
    {
        using var host = new GuaRuntime();
        using var source = Observe(Start(host));
        using var metadata = source.CreateGuardedUiClick();
        var map = JsonNode.Parse(metadata.GetGameInputActionsJson())!;
        var original = map["schemaVersion"]!.GetValue<int>() switch
        {
            1 => host.GetGameInputActionsJson(),
            2 => host.GetGameInputActionsJsonV2(),
            _ => throw new InvalidDataException("UnexpectedActionMap")
        };
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(original), map));
        var aim = Assert.Single(map["actions"]!.AsArray(), item => item!["id"]!.GetValue<string>() == "aim")!;
        Assert.Equal("Aim in the current direction", aim["description"]!.GetValue<string>());
        Assert.Equal("vector2", aim["valueType"]!.GetValue<string>());
        Assert.False(host.TryConsumeGameInput(out _));
    }

    [Fact]
    public void A_version_match_does_not_supply_missing_game_input_capabilities()
    {
        using var host = new GuaRuntime();
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start(); int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        using var source = Observe(host.InspectorBridgeUrl);
        Assert.Throws<GuaCompatibilityException>(() => source.CreateGuardedGameInput("run", 1, ["attack"]));
        Assert.Throws<GuaCompatibilityException>(() => source.CreateGuardedGameInput("run", 1, [], ["KeyJ"]));
        Assert.False(host.TryConsumeGameInput(out _));
    }

    [Fact]
    public void A_repeated_semantic_input_gets_distinct_receipts_and_runs_do_not_share_decisions()
    {
        using var host = new GuaRuntime();
        using var source = Observe(Start(host));
        using var first = source.CreateGuardedGameInput("first", 2, ["move"]);
        using var second = source.CreateGuardedGameInput("second", 1, ["move"]);
        int sends = 0;
        GuardedInputReceipt Move(GuardedGameInput session, string execution)
        {
            var sent = session.Send(execution, GameInputVerb.Press, "move", () => sends++);
            Assert.Equal(ConfirmedActionStage.Enqueued, sent.Stage);
            Assert.True(host.TryConsumeGameInput(out var input));
            Assert.Equal(input.RequestId, sent.RequestId);
            Assert.Equal("move", sent.ActionId);
            Assert.Equal(sent.Guard.SourceId, source.Identify().SourceId);
            host.CompleteGameInput(input, session == first, session == first ? 0 : -17);
            var ended = session.Poll(execution);
            Assert.Equal(ConfirmedActionStage.HostCompleted, ended.Stage);
            Assert.Equal(ended, session.Send(execution, GameInputVerb.Press, "move", () => sends++));
            return ended;
        }
        var a = Move(first, "one");
        var b = Move(first, "two");
        var c = Move(second, "one");
        Assert.NotEqual(a.RequestId, b.RequestId);
        Assert.NotEqual(a.ActionExecutionId, b.ActionExecutionId);
        Assert.Equal(a.ActionExecutionId, c.ActionExecutionId);
        Assert.NotEqual(a.RunId, c.RunId);
        Assert.Equal(ActionAttemptStatus.Succeeded, a.Status);
        Assert.Equal(ActionAttemptStatus.Failed, c.Status);
        Assert.Equal(-17, c.GuaErrorCode);
        Assert.Equal(3, sends);
        Assert.Equal([a, b], first.Attempts);
        Assert.Throws<InvalidOperationException>(() => first.Send("three", GameInputVerb.Press, "move", () => sends++));
        Assert.False(host.TryConsumeGameInput(out _));
    }

    [Fact]
    public void Only_explicit_buttons_or_authorized_physical_keys_cross_the_boundary()
    {
        using var host = new GuaRuntime();
        using var source = Observe(Start(host));
        using var session = source.CreateGuardedGameInput("run", 20, ["attack", "save", "pause", "text", "missing"], ["KeyW"]);
        int sends = 0;
        foreach (var (operation, target) in new[]
        {
            (GameInputVerb.Press, "move"), (GameInputVerb.Press, "save"), (GameInputVerb.Press, "text"),
            (GameInputVerb.Press, "pause"), (GameInputVerb.Press, "missing"), (GameInputVerb.Release, "attack"),
            (GameInputVerb.Hold, "attack"), (GameInputVerb.PhysicalKey, "KeyA"), ((GameInputVerb)99, "attack")
        })
        {
            var refusal = session.Send(Guid.NewGuid().ToString("N"), operation, target, () => sends++);
            Assert.Equal(ConfirmedActionStage.NotSent, refusal.Stage);
            Assert.Equal(ActionAttemptStatus.Rejected, refusal.Status);
            Assert.Null(refusal.RequestId);
        }
        Assert.Equal(0, sends);
        var cancelled = session.Send("stop", GameInputVerb.Press, "attack", () => sends++, new(true));
        Assert.Equal(ActionAttemptStatus.Aborted, cancelled.Status);
        var revoked = session.Send("revoked", GameInputVerb.Press, "attack", () => throw new InvalidOperationException("private-marker"));
        Assert.False(revoked.DispatchBegan);
        Assert.Equal("pre-dispatch-rejected", revoked.DispatchError);
        Assert.False(host.TryConsumeGameInput(out _));
        var key = session.Send("key", GameInputVerb.PhysicalKey, "KeyW", () => sends++);
        Assert.Equal(ConfirmedActionStage.Enqueued, key.Stage);
        Assert.True(host.TryConsumeGameInput(out var input));
        Assert.Equal(GuaGameInputKind.Keyboard, input.Kind);
        Assert.Equal("KeyW", input.Target);
        host.CompleteGameInput(input, true);
        Assert.Equal(ActionAttemptStatus.Succeeded, session.Poll("key").Status);
        Assert.Equal(1, sends);
    }

    [Fact]
    public void Replaced_map_at_enqueue_and_a_later_epoch_are_not_retargeted()
    {
        using var host = new GuaRuntime();
        using var source = Observe(Start(host));
        using var session = source.CreateGuardedGameInput("run", 2, ["move"]);
        var stale = session.Send("old-map", GameInputVerb.Press, "move", () =>
            host.PublishGameInputActions("changed", [new("move", "Changed", GuaGameInputValueType.Button)]));
        Assert.True(stale.DispatchBegan);
        Assert.Equal(GuaRemoteDispatchState.Rejected, stale.State);
        Assert.Null(stale.RequestId);
        using var control = new GuaWebSocketContext(host.InspectorBridgeUrl);
        control.Reset();
        var changed = session.Send("old-epoch", GameInputVerb.Press, "move", () => Assert.Fail("old epoch"));
        Assert.Equal("identity-mismatch", changed.Reason);
        Assert.False(changed.DispatchBegan);
        Assert.False(host.TryConsumeGameInput(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_input_receipt_or_consumed_result_cannot_be_resent_or_repolled(bool result)
    {
        using var host = new GuaRuntime();
        int sends = 0, polls = 0;
        await using var proxy = new GuardedReplyProxy(Start(host), type =>
        {
            if (type == "guarded_set_game_input_action") Interlocked.Increment(ref sends);
            if (type == "guarded_poll_game_input") Interlocked.Increment(ref polls);
            return type == (result ? "guarded_poll_game_input" : "guarded_set_game_input_action");
        });
        using var source = Observe(proxy.Endpoint);
        using var session = source.CreateGuardedGameInput("run", 2, ["move"]);
        var sent = session.Send("one", GameInputVerb.Hold, "move", () => { });
        if (result)
        {
            Assert.True(host.TryConsumeGameInput(out var input));
            host.CompleteGameInput(input, true);
            sent = session.Poll("one");
        }
        Assert.Equal(GuaRemoteDispatchState.Uncertain, sent.State);
        Assert.Equal(result ? ConfirmedActionStage.Enqueued : ConfirmedActionStage.DispatchAttempted, sent.Stage);
        Assert.Equal(sent, session.Poll("one"));
        Assert.Equal(sent, session.Send("one", GameInputVerb.Hold, "move", () => { }));
        var timeout = session.EndWait("one", cancelled: !result);
        Assert.Equal(result ? ActionAttemptStatus.TimedOut : ActionAttemptStatus.Aborted, timeout.Status);
        Assert.Equal(sent.Stage, timeout.Stage);
        Assert.Equal(timeout, session.Poll("one"));
        Assert.False(session.Send("two", GameInputVerb.Hold, "move", () => { }).DispatchBegan);
        session.Dispose();
        Assert.Equal(["move"], session.UnconfirmedReleases);
        Assert.Equal(1, sends);
        Assert.Equal(result ? 1 : 0, polls);
    }
}
