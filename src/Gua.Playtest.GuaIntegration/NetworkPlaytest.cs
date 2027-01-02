using System.Net.WebSockets;
using Gua.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

// One binding per Run, shared by every fresh Player scope and the read-only
// recovery connection. Only the authenticated Player may establish it.
public sealed class NetworkPlaytest
{
    private readonly RuntimeNetworkProfile player;
    internal GuaNetworkBridgeEndpoint Control { get; }
    private sealed record Session(Guid Instance, string Source, ulong Epoch, Inputs Available);
    private Session? bound;
    private sealed record Inputs(bool Buttons, bool Keyboard);
    private Inputs? requirements;

    internal NetworkPlaytest(RuntimeNetworkProfile player, GuaNetworkBridgeEndpoint control)
    {
        this.player = player;
        Control = control;
    }

    private Guid Instance(GuaVersion version)
    {
        const string prefix = "network_playtest_v1.";
        var proofs = version.Capabilities.Where(c => c.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (proofs.Length == 0 || version.Capabilities.Contains("local_playtest_v1"))
            throw new InvalidDataException("NetworkPlaytestUnsupported");
        if (proofs.Length != 1 || proofs[0].Split('.') is not [_, var device, var build, var boot] ||
            device != player.Device.ToString("N") || build != player.Build ||
            !Guid.TryParseExact(boot, "N", out var instance) || instance == Guid.Empty || boot != instance.ToString("N"))
            throw new InvalidDataException("NetworkPlaytestIdentity");
        return instance;
    }

    internal void BindPlayer(GuaVersion version, string profile, string? source, ulong epoch)
    {
        if (profile != "player" || version.Capabilities.Contains("game_time_v1") ||
            string.IsNullOrWhiteSpace(source) || epoch is 0 or > 9007199254740991)
            throw new InvalidDataException("NetworkPlaytestIdentity");
        bool guarded = version.Capabilities.Contains("game_input_lease_v1") &&
            version.Capabilities.Contains("guarded_dispatch_v1");
        var available = new Inputs(guarded && version.Capabilities.Contains("semantic_game_input_v1"),
            guarded && version.Capabilities.Contains("raw_keyboard_input_v1"));
        RequireInputs(available);
        var identity = new Session(Instance(version), source, epoch, available);
        if (Interlocked.CompareExchange(ref bound, identity, null) is { } previous && previous != identity)
            throw new InvalidDataException("NetworkPlaytestIdentity");
    }

    private void RequireInputs(Inputs available)
    {
        var required = Volatile.Read(ref requirements);
        if (required?.Buttons == true && !available.Buttons || required?.Keyboard == true && !available.Keyboard)
            throw new InvalidDataException("TimeInputUnavailable");
    }

    internal void VerifyControl(GuaVersion version)
    {
        if (Volatile.Read(ref bound) is not { } session || session.Instance != Instance(version))
            throw new InvalidDataException("NetworkPlaytestIdentity");
        // A consumer may have identified Player before specifying the requested inputs.
        RequireInputs(session.Available);
    }

    internal void VerifySession(string? source, ulong epoch)
    {
        if (Volatile.Read(ref bound) is not { } playerSession || playerSession.Source != source)
            throw new InvalidDataException("NetworkPlaytestIdentity");
        if (playerSession.Epoch != epoch) throw new InvalidDataException("NetworkPlaytestEpoch");
    }

    // The SDK guarded session opens another socket and only checks sourceId.
    // Bind the map to this Run before exposing definitions or deriving a guard.
    internal async Task<string> ReadMapAsync(GuaNetworkBridgeEndpoint endpoint, CancellationToken token)
    {
        using var socket = new ClientWebSocket();
        await endpoint.ConnectAsync(socket, token).ConfigureAwait(false);
        Task<string> Query(int id, string type)
        {
            token.ThrowIfCancellationRequested();
            return CatalogInspection.QueryAsync(socket, id, type, token);
        }
        var version = GuaVersion.Parse(await Query(1, "get_version").ConfigureAwait(false));
        version.EnsureCompatible("2", 1, ["observe_v1", "guarded_dispatch_v1"]);
        void Check(string json)
        {
            var document = CatalogInspection.Snapshot(json).GetProperty("document");
            BindPlayer(version, "player", document.GetProperty("sourceId").GetString(),
                document.GetProperty("sessionEpoch").GetUInt64());
        }
        Check(await Query(2, "get_observe_snapshot").ConfigureAwait(false));
        var map = await Query(3, "get_game_input_actions").ConfigureAwait(false);
        Check(await Query(4, "get_observe_snapshot").ConfigureAwait(false));
        return map;
    }

    public GuaGameTime CreateTime(GameTimeSettings settings, TimeSpan timeout, int maxBytes, Action verify,
        bool buttons, bool keyboard)
    {
        if (Interlocked.CompareExchange(ref requirements, new(buttons, keyboard), null) is not null)
            throw new InvalidOperationException("NetworkControlAlreadyCreated");
        var wire = new GameTimeChannel(() => throw new InvalidOperationException("NetworkControlRequired"),
            timeout, maxBytes, verify, null, this);
        return new(settings, new GameInputTimeOwner(wire, buttons, keyboard), timeout);
    }
}
