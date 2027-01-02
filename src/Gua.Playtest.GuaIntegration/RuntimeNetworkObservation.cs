using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Execution;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public sealed class RuntimeNetworkProfile
{
    internal NetworkPlaytest? Pair { get; private set; }

    public NetworkPlaytest BindControl(RuntimeNetworkProfile control, string controlKey)
    {
        if (Pair is not null || control.Device != Device || control.Build != Build ||
            control.Endpoint.Host != Endpoint.Host || control.Endpoint.Scheme != Endpoint.Scheme ||
            control.Endpoint.Port == Endpoint.Port)
            throw new InvalidDataException("InvalidRuntimeProfile");
        return Pair = new(this, new GuaNetworkBridgeEndpoint(control.Endpoint.AbsoluteUri, controlKey));
    }

    public Guid Device { get; }
    public Uri Endpoint { get; }
    public string Build { get; }
    public string CredentialTarget { get; }
    public RuntimeDevice Runtime { get; }

    public RuntimeNetworkProfile(Guid device, string endpoint, bool trustedIsolatedLan, string build)
    {
        if (device == Guid.Empty || endpoint is null || endpoint.Length > 512 ||
            !Regex.IsMatch(endpoint, @"\Awss?://(?:[A-Za-z0-9.-]+|\[[a-fA-F0-9:]+\]):[0-9]+/?\z") ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Port <= 0 ||
            (uri.Scheme == "ws" && !trustedIsolatedLan) || build is null ||
            !Regex.IsMatch(build, @"\A[A-Za-z0-9_-]{1,80}\z"))
            throw new ArgumentException("InvalidRuntimeProfile");
        Device = device;
        Endpoint = uri;
        Build = build;
        var binding = Encoding.UTF8.GetBytes($"{device:D}/{uri.AbsoluteUri}");
        CredentialTarget = "Gua.Playtest/RuntimeNetwork/" + Convert.ToHexString(SHA256.HashData(binding));
        Runtime = new(device, endpoint, trustedIsolatedLan, build, CredentialTarget);
    }
}

/// <summary>One authenticated observation on a fresh connection. No implicit reconnect or redirects.</summary>
public static class RuntimeNetworkObservation
{
    public static bool ValidKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 64) return false;
        foreach (var digit in key)
            if (!(digit is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f')) return false;
        return true;
    }

    public static async Task ObserveAsync(RuntimeNetworkProfile profile, ReadOnlyMemory<byte> key, CancellationToken token)
    {
        if (!ValidKey(key.Span)) throw new InvalidDataException("InvalidRuntimeKey");
        var keys = new RuntimeKey(profile.CredentialTarget, key);
        await ProbeAsync(keys, async () =>
        {
            using var connection = await RuntimeConnection.ConnectAsync(profile.Runtime, keys, token);
            token.ThrowIfCancellationRequested();
        }, registration: false);
    }

    // Registration and observation use the same authenticated QA transport. The Running
    // bridge still validates the complete Gua tree on every capture and before dispatch.
    public static async Task RegisterAsync(string directory, string name, RuntimeDevice device, bool update,
        ReadOnlyMemory<byte> key, CancellationToken token)
    {
        if (!ValidKey(key.Span)) throw new InvalidDataException("InvalidRuntimeKey");
        var keys = new RuntimeKey(device.RuntimeKeyReference, key);
        await ProbeAsync(keys, () => new DeviceRegistry(directory, keys).RegisterAsync(name, device, update, token), registration: true);
    }

    private sealed class RuntimeKey(string account, ReadOnlyMemory<byte> key) : IRuntimeKeyStore
    {
        internal bool Requested { get; private set; }
        public Task<byte[]> ReadAsync(string reference, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (reference != account || Requested) throw new InvalidDataException("InvalidRuntimeKey");
            Requested = true;
            return Task.FromResult(key.ToArray()); // Gua.Execution clears its private copy.
        }
    }

    private static async Task ProbeAsync(RuntimeKey keys, Func<Task> probe, bool registration)
    {
        try { await probe(); }
        catch (InvalidDataException e) when (e.Message == "Unexpected runtime build.")
        { throw new InvalidDataException("RuntimeBuildMismatch", e); }
        catch (InvalidDataException e) when (e.Message == "Runtime authentication failed.")
        { throw new InvalidDataException("RuntimeAuthenticationFailed", e); }
        catch (Exception e) when (keys.Requested && (e is JsonException or KeyNotFoundException or FormatException
            or InvalidOperationException or InvalidDataException { Message: "Runtime build query failed." }))
        { throw new InvalidDataException("RuntimeResponseInvalid", e); }
        catch (Exception e) when (keys.Requested && e is WebSocketException or InvalidDataException { Message: "Invalid runtime frame." })
        {
            // The native bridge closes a bad-key connection without a reply. QA 1.0
            // does not expose which read failed. Preserve ObserveAsync's public
            // rejection code, but don't diagnose a key error during registration.
            throw new InvalidDataException(registration ? "RuntimeHandshakeInterrupted" : "RuntimeAuthenticationFailed", e);
        }
    }

    internal static void ConfirmBuild(JsonElement tree, RuntimeNetworkProfile profile, CancellationToken token)
    {
        if (!GuaDistribution.ValidateJson("ui-tree.schema.json", tree.GetRawText()))
            throw new InvalidDataException("InvalidRuntimeTree");
        // The approved development fixture publishes its compiled build identifier as a UI node.
        var markers = tree.GetProperty("nodes").EnumerateArray().Select(node => node.GetProperty("id").GetString())
            .Where(name => name?.StartsWith("playtest-build.", StringComparison.Ordinal) == true).ToArray();
        if (markers.Length != 1 || markers[0] != "playtest-build." + profile.Build)
            throw new InvalidDataException("RuntimeBuildMismatch");
        token.ThrowIfCancellationRequested();
    }
}
