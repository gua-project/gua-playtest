using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

public sealed class RuntimeNetworkProfile
{
    public Guid Device { get; }
    public Uri Endpoint { get; }
    public string Build { get; }
    public string CredentialTarget { get; }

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
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        using var socket = new ClientWebSocket();
        using var http = new HttpMessageInvoker(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false });
        await socket.ConnectAsync(profile.Endpoint, http, ct);
        try
        {
            await socket.SendAsync(key, WebSocketMessageType.Text, true, ct);
            using var ack = await ReceiveAsync(socket, 1024, ct);
            if (ack.RootElement.ValueKind != JsonValueKind.Object ||
                !ack.RootElement.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || !type.ValueEquals("authenticated"))
                throw new InvalidDataException("RuntimeAuthenticationFailed");
        }
        catch (Exception e) when (e is WebSocketException or JsonException || e is InvalidDataException { Message: "InvalidRuntimeFrame" })
        {
            throw new InvalidDataException("RuntimeAuthenticationFailed", e);
        }

        await socket.SendAsync("""{"id":1,"type":"get_ui_tree"}"""u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, ct);
        while (true)
        {
            using var message = await ReceiveAsync(socket, 1024 * 1024, ct);
            var reply = message.RootElement;
            if (!reply.TryGetProperty("id", out var id))
            {
                if (reply.TryGetProperty("type", out var kind) && kind.ValueEquals("snapshot")) continue;
                throw new InvalidDataException("UnexpectedRuntimeMessage");
            }
            if (id.GetInt32() != 1 || !reply.GetProperty("ok").GetBoolean())
                throw new InvalidDataException("RuntimeObservationFailed");
            ConfirmBuild(reply.GetProperty("result"), profile, ct);
            return;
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

    private static async Task<JsonDocument> ReceiveAsync(ClientWebSocket socket, int limit, CancellationToken token)
    {
        var buffer = new byte[Math.Min(limit, 8192)];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > limit)
                throw new InvalidDataException("InvalidRuntimeFrame");
            message.Write(buffer, 0, part.Count);
        } while (!part.EndOfMessage);
        return JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length), new() { AllowDuplicateProperties = false });
    }
}
