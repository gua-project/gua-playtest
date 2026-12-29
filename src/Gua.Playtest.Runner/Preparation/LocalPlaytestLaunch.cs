using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace Gua.Playtest.Runner.Preparation;

// Per-process overlay. Neither the ephemeral port nor the key belongs in
// LaunchCommand, which is copied into runtime identity and preparation evidence.
internal sealed class LocalPlaytestLaunch(Uri player, int? explicitPort)
{
    internal const string PortVariable = "GUA_PLAYTEST_CONTROL_PORT";
    internal const string KeyVariable = "GUA_PLAYTEST_CONTROL_KEY";
    private readonly string key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    internal string RedactionValue => key;
    private Uri? endpoint;
    internal Uri Endpoint => endpoint ?? throw new InvalidOperationException("LocalPlaytestNotLaunched");
    internal bool Automatic => explicitPort is null;
    internal string? Conflict { get; private set; }

    internal static void Configure(ProcessStartInfo child, LocalPlaytestLaunch? launch)
    {
        // Even a real-time run from a nested shell must never inherit a pair.
        child.Environment.Remove(PortVariable);
        child.Environment.Remove(KeyVariable);
        launch?.Bind(child);
    }

    private void Bind(ProcessStartInfo child)
    {
        if (endpoint is not null || child.Environment["GUA_OBSERVATION_PROFILE"] != "player" ||
            child.Environment["GUA_BRIDGE_PORT"] != player.Port.ToString(CultureInfo.InvariantCulture))
            throw new InvalidOperationException("LocalPlaytestLaunchMismatch");
        using var observation = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        using var control = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        try
        {
            observation.Bind(new IPEndPoint(IPAddress.Loopback, player.Port));
            control.Bind(new IPEndPoint(IPAddress.Loopback, explicitPort ?? 0));
        }
        catch (SocketException)
        {
            Conflict = observation.IsBound ? "control-port-conflict" : "player-port-conflict";
            throw;
        }
        var port = ((IPEndPoint)control.LocalEndPoint!).Port;
        endpoint = new UriBuilder(player) { Port = port }.Uri;
        child.Environment[PortVariable] = port.ToString(CultureInfo.InvariantCulture);
        child.Environment[KeyVariable] = key;
        // The child must bind the sockets itself. The OS listener owner must
        // still be verified after this handoff, including before sending a key.
    }

    internal (Uri Endpoint, string? Key) Control(bool authenticated)
    {
        if (!authenticated && Automatic) throw new InvalidOperationException("LocalPlaytestHostRequired");
        return (Endpoint, authenticated ? key : null);
    }
}
