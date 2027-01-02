using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class NetworkPlaytestTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("restart")]
    [InlineData("bad-key")]
    [InlineData("missing-player-input")]
    [InlineData("interrupt")]
    public async Task IndependentAuthenticatedSocketsBindBeforeMutation(string mode)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var device = Guid.NewGuid();
        var proof = $"network_playtest_v1.{device:N}.approved.{Guid.NewGuid():N}";
        var playerKey = RandomNumberGenerator.GetHexString(64, true);
        var controlKey = RandomNumberGenerator.GetHexString(64, true);
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var mapStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int playerPort = 0, authenticated = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => { k.Listen(IPAddress.Loopback, 0); k.Listen(IPAddress.Loopback, 0); });
        await using var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            var player = context.Connection.LocalPort == playerPort;
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var buffer = new byte[4096];
            async Task Send(object value) => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(),
                WebSocketMessageType.Text, true, ct);
            var first = await socket.ReceiveAsync(buffer.AsMemory(), ct);
            if (Encoding.ASCII.GetString(buffer, 0, first.Count) != (player ? playerKey : controlKey))
            {
                await Send(new { type = "rejected" });
                return;
            }
            Interlocked.Increment(ref authenticated);
            await Send(new { type = "authenticated" });
            var state = JsonNode.Parse("""
                {"schemaVersion":1,"sessionEpoch":7,"gameLogic":true,"timers":false,"physics":false,"tickUs":20000,
                "canPause":true,"canResume":true,"canStep":true,"canScale":true,"maxStepTicks":50,"maxLeaseMs":30000,
                "minScale":0.1,"maxScale":0.9,"controlled":false,"owned":false,"controlId":0,"paused":false,"scale":0.8,
                "tick":20,"gameTimeUs":400000,"stepId":0,"stepState":"idle","requestedTicks":0,"advancedTicks":0,
                "publishedFrame":0,"lastEnd":"none","restored":false,"cleanup":"none","faulted":false}
                """)!.AsObject();
            while (socket.State == WebSocketState.Open)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), ct);
                if (frame.MessageType != WebSocketMessageType.Text) return;
                using var message = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
                var type = message.RootElement.GetProperty("type").GetString()!;
                var id = message.RootElement.GetProperty("id").GetInt32();
                commands.Enqueue((player ? "player/" : "control/") + type);
                if (mode == "interrupt" && type == "get_game_input_actions")
                {
                    mapStarted.SetResult();
                    await socket.ReceiveAsync(buffer.AsMemory(), ct);
                    return;
                }
                if (type == "game_time_acquire")
                {
                    state["owned"] = true; state["controlled"] = true;
                    state["controlId"] = 42;
                }
                if (type == "game_time_slow") state["scale"] = message.RootElement.GetProperty("scale").GetDouble();
                if (type == "game_time_release")
                {
                    state["owned"] = false; state["controlled"] = false; state["restored"] = true;
                    state["lastEnd"] = "released"; state["cleanup"] = "confirmed"; state["scale"] = 0.8;
                }
                object result = type switch
                {
                    "get_version" => new { protocolSchemaVersion = "2", abiVersion = 1,
                        capabilities = player ? new[] { "observe_v1", "guarded_dispatch_v1", proof } :
                            ["observe_v1", "guarded_dispatch_v1", "game_time_v1", "semantic_game_input_v1", "game_input_lease_v1",
                                mode == "restart" ? $"network_playtest_v1.{device:N}.approved.{Guid.NewGuid():N}" : proof] },
                    "get_ui_tree" => new { schemaVersion = 2, frameSequence = 1, revision = 1, screen = "game",
                        nodes = new[] { new { id = "playtest-build.approved", role = "text", visible = true,
                            enabled = true, bounds = new { }, actions = Array.Empty<string>() } } },
                    "get_observe_snapshot" => new { document = new { schemaVersion = 1, kind = "snapshot",
                        profile = player ? "player" : "debug", sourceId = "same", sessionEpoch = 7, revision = 1,
                        sequence = 1, uiFrame = 1, uiRevision = 1, worldFrame = 1, worldRevision = 1, entries = Array.Empty<object>() },
                        catalogs = Array.Empty<object>() },
                    "get_game_input_actions" => new { sessionEpoch = 7, actions = Array.Empty<object>() },
                    "get_context_status" => new { sessionEpoch = 7 },
                    _ => state
                };
                await Send(new { id, ok = true, result });
            }
        });
        await app.StartAsync(ct);
        var profiles = app.Urls.Select(url => new RuntimeNetworkProfile(device, url.Replace("http", "ws"), true, "approved")).ToArray();
        var profile = profiles[0];
        playerPort = profile.Endpoint.Port;
        var pair = profile.BindControl(profiles[1], mode == "bad-key" ? new string('a', 64) : controlKey);
        var timeout = TimeSpan.FromSeconds(5);
        using var player = new BridgeObservations(profile.Endpoint.AbsoluteUri, GuaObservationProfile.Player, timeout,
            100, 8192, new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, playerKey), profile);
        var identity = player.Identify();
        using var time = pair.CreateTime(new(GameTimeSettings.Slow, Scale: .5, RequiredScope: ["gameLogic"]),
            timeout, 8192, () => { }, mode == "missing-player-input", false);
        Task Prepare() => time.PrepareAsync(identity.SourceId, identity.SessionEpoch, timeout, ct).AsTask();
        if (mode == "interrupt")
        {
            var pending = Task.Run(player.PlayerActions, ct);
            await mapStarted.Task.WaitAsync(ct);
            player.Interrupt();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.Equal("player/get_game_input_actions", commands.Last());
            return;
        }
        if (mode == "success")
        {
            Assert.Throws<InvalidOperationException>(() => player.CreateGuardedUiClick());
            var otherProfile = new RuntimeNetworkProfile(device, profile.Endpoint.AbsoluteUri, true, "approved");
            using var other = otherProfile.BindControl(profiles[1], controlKey).CreateTime(time.Settings, timeout, 8192,
                () => { }, false, false);
            Assert.Throws<InvalidOperationException>(() => player.CreateGuardedGameInput("run", 1, ["right"], time: other));
            var actions = player.PlayerActions();
            Assert.Equal("same", actions.SourceId);
            Assert.Single(commands, c => c == "player/get_game_input_actions");
            await Prepare();
            Assert.True(await time.ReleaseAsync(ct));
            Assert.Equal("confirmed", time.Report(0).InputRelease);
            Assert.Equal("confirmed", time.Report(0).Restoration);
            Assert.Single(commands, c => c == "control/game_time_slow");
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(Prepare);
            Assert.Equal(mode switch { "bad-key" => "authentication", "missing-player-input" => "input", _ => "source" },
                time.Report(0).Diagnostic);
            Assert.DoesNotContain("control/game_time_acquire", commands);
        }
        Assert.Equal(mode == "bad-key" ? 1 : mode == "success" ? 3 : 2, authenticated);
        Assert.DoesNotContain(commands, c => c.StartsWith("player/game_time_", StringComparison.Ordinal));
    }
}
