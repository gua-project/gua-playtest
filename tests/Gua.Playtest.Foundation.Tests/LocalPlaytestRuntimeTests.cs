using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Bridge.Tests;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Execution;
using Gua.Runtime;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class ObservationRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedPlayerIdentityTimeoutDoesNotReportReady(bool controlled)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var host = new GuaRuntime();
        host.SetObservationProfile(GuaObservationProfile.Player);
        host.BeginFrame("course");
        host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10)));
        host.EndFrame();
        Assert.True(host.StartInspectorBridge(Port()));
        // Connect probes one Player snapshot. Stall the new socket used for
        // the following Identity step after the native reply is available.
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = 0;
        var withheld = 0;
        await using var proxy = new GuardedReplyProxy(host.InspectorBridgeUrl, _ => false,
            observed: (index, type) =>
            {
                if (index == 1 && type == "get_version") Interlocked.Increment(ref second);
            },
            afterNativeReply: type =>
            {
                if (type != "get_version" || Volatile.Read(ref second) != 1) return Task.CompletedTask;
                Interlocked.Increment(ref withheld);
                return blocked.Task;
            });
        var endpoint = new Uri(proxy.Endpoint);
        var pair = controlled ? new LocalPlayerTime(endpoint, Port()) : null;
        var connector = new RuntimeRunConnector(uri => new GuaObservationConnection(uri,
            "fixture", "Player", new ObservationRunCommand.Clock(), null, null, 100, 65536,
            TimeSpan.FromSeconds(3), () => { }, (_, _) => { }, false, null, scopedSnapshots: true)
            { LocalPlayer = true, Pair = pair });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var connection = await connector.ConnectAsync(endpoint, deadline.Token);
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connection.IdentifyAsync(deadline.Token).AsTask());
            Assert.False(deadline.IsCancellationRequested);
            Assert.Equal(1, Volatile.Read(ref second));
            Assert.Equal(1, Volatile.Read(ref withheld));
            Assert.Equal("timed_out", connector.Status(RunReason.ExecutionError));
            if (pair is not null)
            {
                var failure = pair.Diagnostic(null, new(RunReason.ExecutionError, RunPhase.Preparation, RunOrigin.Host));
                Assert.Equal("startup-timeout", failure?.Code);
                Assert.Contains("waitTimeoutMilliseconds", failure!.Hint);
            }
        }
        finally
        {
            blocked.TrySetResult();
            Assert.True(await connection.ReleaseAsync(default));
        }
    }

    [Theory]
    [InlineData("pair-no-listeners", "startup-timeout")]
    [InlineData("pair-exit", "game-exited")]
    [InlineData("observation-host", "control-missing")]
    [InlineData("pair-control-only", "player-missing")]
    [InlineData("pair-delayed", "host-required")]
    [InlineData("pair-delayed-explicit", "unsupported")]
    [InlineData("player-conflict", "player-port-conflict")]
    [InlineData("control-conflict", "control-port-conflict")]
    public async Task LocalPlaytestRefusesInvalidLaunchBeforeAnyDecisionOrStep(string mode, string expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var occupied = new TcpListener(IPAddress.Loopback, 0);
        occupied.Start();
        var used = ((IPEndPoint)occupied.LocalEndpoint).Port;
        var player = mode == "player-conflict" ? used : Port();
        var args = await Inputs("success", player, cleanupMilliseconds: 5000);
        var pid = args[^1];
        args[^3] = mode == "pair-delayed-explicit" ? "pair-delayed" : mode;
        var path = Path.Combine(root, "environment.json");
        var environment = JsonNode.Parse(File.ReadAllText(path))!;
        environment["profile"] = "Player";
        environment["limits"]!["prepareTimeoutMilliseconds"] = mode.StartsWith("pair-delayed") ? 10000 : 3000;
        environment["limits"]!["waitTimeoutMilliseconds"] = 3000;
        environment["timeControl"] = new JsonObject
        {
            ["mode"] = "step-based", ["stepTicks"] = 10, ["requiredScope"] = new JsonArray("gameLogic")
        };
        if (mode == "control-conflict") environment["timeControl"]!["controlPort"] = used;
        if (mode == "pair-delayed-explicit")
        {
            int port;
            do { port = Port(); } while (port == player);
            environment["timeControl"]!["controlPort"] = port;
        }
        File.WriteAllText(path, environment.ToJsonString());
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int exit = await CliApplication.ExecuteAsync(args, output, errors, stop.Token);
        var doc = JsonNode.Parse(output.ToString())!;
        Assert.True(exit == 1 && doc["status"]!.GetValue<string>() == "Failed", output.ToString());
        var details = doc["details"]!;
        Assert.Equal("Preparation", details["phase"]!.GetValue<string>());
        if (mode == "pair-exit")
        {
            Assert.Equal("Launch", details["preparation"]!["stage"]!.GetValue<string>());
            Assert.Equal("ProcessExited", details["preparation"]!["code"]!.GetValue<string>());
            Assert.DoesNotContain("Increase prepareTimeoutMilliseconds", errors.ToString());
        }
        Assert.Equal(expected, details["localPlaytest"]!["code"]!.GetValue<string>());
        Assert.Contains(expected, errors.ToString());
        Assert.Contains(details["localPlaytest"]!["hint"]!.GetValue<string>(), errors.ToString());
        Assert.Equal("step-based", details["timeControl"]!["requestedMode"]!.GetValue<string>());
        Assert.Null(details["timeControl"]!["appliedMode"]);
        Assert.Null(details["timeControl"]!["advancedTicks"]);
        Assert.Equal("not-required", details["timeControl"]!["restoration"]!.GetValue<string>());
        Assert.Equal(0, details["actions"]!.GetValue<int>());
        Assert.Equal(0, details["plannerRequests"]!.GetValue<int>());
        if (mode.EndsWith("-conflict"))
        {
            Assert.False(File.Exists(pid));
            Assert.Null(details["ownedProcessId"]);
            Assert.False(occupied.Pending());
        }
        else
        {
            var id = int.Parse(File.ReadAllText(pid));
            Assert.Equal(id, details["ownedProcessId"]!.GetValue<int>());
            Assert.True(IsExited(id));
        }
    }
}
