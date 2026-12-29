using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class LocalPlaytestTests
{
    private sealed class ProcessIdentity : IOwnedProcessIdentity
    {
        public int ProcessId => 123;
        public bool HasExited { get; set; }
        public ValueTask WaitForExitAsync(CancellationToken token) => throw new NotSupportedException();
        public ValueTask<bool> ShutdownAsync(CancellationToken token) => throw new NotSupportedException();
    }

    private static readonly RunEvent Failure = new(RunReason.PreparationTimeout, RunPhase.Preparation, RunOrigin.Host);
    private static readonly BridgeSessionIdentity Player = new("game", 7, "player", false)
    {
        HasLocalPlaytest = true, HasSemanticInput = true, HasGuardedDispatch = true, HasInputLease = true
    };

    [Fact]
    public void BothListenersAndTheEstablishedPeerMustBelongToTheChild()
    {
        var process = new ProcessIdentity();
        var rows = new List<(int Port, int Pid, int Client, int Address)>();
        const int loopback = 0x0100007f;
        static int Network(int port) => (ushort)IPAddress.HostToNetworkOrder((short)port);
        uint Read(IntPtr buffer, ref int bytes)
        {
            bytes = 4 + 24 * rows.Count;
            if (buffer == IntPtr.Zero) return 122;
            Marshal.WriteInt32(buffer, rows.Count);
            for (var i = 0; i < rows.Count; i++)
            {
                var row = IntPtr.Add(buffer, 4 + 24 * i);
                Marshal.WriteInt32(row, 0, rows[i].Client == 0 ? 2 : 5);
                Marshal.WriteInt32(row, 4, rows[i].Address);
                Marshal.WriteInt32(row, 8, Network(rows[i].Port));
                Marshal.WriteInt32(row, 12, loopback);
                Marshal.WriteInt32(row, 16, Network(rows[i].Client));
                Marshal.WriteInt32(row, 20, rows[i].Pid);
            }
            return 0;
        }
        string? Check() => WindowsBridgeOwner.CheckPair(8765, 50002, process, Read);
        Assert.Equal("startup-timeout", Check());
        rows.Add((8765, 123, 0, loopback));
        Assert.Equal("control-missing", Check());
        rows[0] = (50002, 123, 0, loopback);
        Assert.Equal("player-missing", Check());
        rows.Add((8765, 234, 0, loopback));
        Assert.Equal("different-process", Check());
        rows[1] = (8765, 123, 0, 0);
        Assert.Equal("non-loopback", Check());
        rows[1] = (8765, 123, 0, loopback);
        Assert.Null(Check());
        rows.Add(rows[0]);
        Assert.Equal("port-conflict", Check());
        rows.Clear();
        rows.Add((50002, 123, 50004, loopback));
        rows.Add((50002, 234, 50003, loopback));
        Assert.False(WindowsBridgeOwner.OwnsConnection(50002, 50003, process, Read));
        Assert.True(WindowsBridgeOwner.OwnsConnection(50002, 50004, process, Read));
        process.HasExited = true;
        Assert.False(WindowsBridgeOwner.OwnsConnection(50002, 50004, process, Read));
        Assert.Equal("game-exited", Check());
    }

    private static Uri Endpoint()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return new($"ws://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
    }

    private static ProcessStartInfo Child(Uri endpoint)
    {
        var start = new ProcessStartInfo();
        foreach (var (name, value) in ReplayRunCommand.ChildEnvironment(endpoint.Port, "Player")) start.Environment[name] = value;
        return start;
    }

    [Fact]
    public void AutomaticKeyIsFreshChildOnlyAndNeverUsedAsALegacyCredential()
    {
        var player = Endpoint();
        var child = Child(player);
        child.Environment[LocalPlaytestLaunch.PortVariable] = "1";
        child.Environment[LocalPlaytestLaunch.KeyVariable] = "inherited";
        LocalPlaytestLaunch.Configure(child, null);
        Assert.False(child.Environment.ContainsKey(LocalPlaytestLaunch.PortVariable));
        Assert.False(child.Environment.ContainsKey(LocalPlaytestLaunch.KeyVariable));
        var pair = new LocalPlayerTime(player, null);
        LocalPlaytestLaunch.Configure(child, pair.Launch);
        Assert.Throws<InvalidOperationException>(() => pair.Control());
        pair.Bind(Player);
        var (endpoint, key) = pair.Control();
        Assert.NotEqual(player.Port, endpoint.Port);
        Assert.Equal(endpoint.Port.ToString(), child.Environment[LocalPlaytestLaunch.PortVariable]);
        Assert.Equal(key, child.Environment[LocalPlaytestLaunch.KeyVariable]);
        Assert.Matches("^[a-f0-9]{64}$", key!);
        Assert.DoesNotContain(key!, child.Arguments);
        Assert.NotEqual(key, new LocalPlaytestLaunch(player, null).RedactionValue);
        Assert.Throws<InvalidOperationException>(() => pair.Bind(Player with { HasLocalPlaytest = false }));
        Assert.Equal("authentication", pair.Diagnostic(null, Failure)!.Code);
        var legacy = new LocalPlayerTime(player, endpoint.Port);
        LocalPlaytestLaunch.Configure(child, legacy.Launch);
        legacy.Bind(Player with { HasLocalPlaytest = false });
        Assert.Equal(endpoint, legacy.Control().Endpoint);
        Assert.Null(legacy.Control().Key);
    }

    [Theory]
    [InlineData("debug", "profile")]
    [InlineData("time-on-player", "profile")]
    [InlineData("missing-marker", "host-required")]
    [InlineData("legacy-hold", "host-required")]
    [InlineData("keyboard", "input")]
    [InlineData("semantic", "input")]
    [InlineData("unguarded", "input")]
    [InlineData("no-input-lease", "input")]
    public void PlayerAuthorizationFailsBeforeControlNegotiation(string fault, string expected)
    {
        var pair = new LocalPlayerTime(Endpoint(), fault == "legacy-hold" ? 8766 : null)
        {
            Hold = fault == "legacy-hold", Buttons = true, Keyboard = fault == "keyboard"
        };
        var identity = Player with
        {
            Profile = fault == "debug" ? "debug" : "player",
            HasGameTime = fault == "time-on-player", HasLocalPlaytest = fault is not ("missing-marker" or "legacy-hold"),
            HasSemanticInput = fault != "semantic", HasGuardedDispatch = fault != "unguarded",
            HasInputLease = fault != "no-input-lease"
        };
        Assert.Throws<InvalidOperationException>(() => pair.Bind(identity));
        Assert.Equal(expected, pair.Diagnostic(null, Failure)!.Code);
        Assert.Throws<InvalidOperationException>(() => pair.Control());
    }

    [Fact]
    public void PlayerProjectionContainsOnlyApprovedActionsAndRejectsEchoedCredentials()
    {
        const string map = """
            {"sessionEpoch":7,"actions":[
                {"id":"right","valueType":"button","active":true,"requiresConfirmation":false},
                {"id":"admin","valueType":"button","active":true,"requiresConfirmation":false,"description":"unapproved"}]}
            """;
        var approved = PlayerUiExplore.ProjectDefinitions(map, 7, 2, ["right"]);
        Assert.Equal("right", Assert.Single(approved["actions"]!.AsArray())!["id"]!.GetValue<string>());
        Assert.DoesNotContain("unapproved", approved.ToJsonString());
        Assert.Empty(PlayerUiExplore.ProjectDefinitions(map, 7, 2, [])["actions"]!.AsArray());
        foreach (var rejected in new[] { map.Replace("button", "text"), map.Replace("true", "false"), map.Replace("false", "true") })
            Assert.Empty(PlayerUiExplore.ProjectDefinitions(rejected, 7, 2, ["right"])["actions"]!.AsArray());
        Assert.Throws<InvalidOperationException>(() => PlayerUiExplore.ProjectDefinitions(
            map.Replace("\"admin\"", "\"admin\",\"agentExposure\":\"private\""), 7, 2, ["right"]));
        var key = new LocalPlaytestLaunch(Endpoint(), null).RedactionValue;
        var redactor = new PersistenceRedactor([key], []);
        var observation = new JsonObject { ["profile"] = "Player", ["value"] = "Position 10" };
        PlayerUiExplore.RequirePublic(observation, approved, redactor);
        observation["value"] = key;
        Assert.Throws<InvalidOperationException>(() => PlayerUiExplore.RequirePublic(observation, approved, redactor));
        observation["value"] = "Position 10";
        approved["actions"]![0]!["description"] = key;
        Assert.Throws<InvalidOperationException>(() => PlayerUiExplore.RequirePublic(observation, approved, redactor));
    }
}
