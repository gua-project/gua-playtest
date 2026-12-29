using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class ObservationRuntimeTests
{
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
