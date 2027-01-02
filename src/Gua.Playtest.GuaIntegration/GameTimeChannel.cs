using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.GuaIntegration;

// A bounded, non-reconnecting local or authenticated LAN owner for controlled Runs.
internal interface IGameTimeChannel : IDisposable
{
    bool Authenticated => false;
    NetworkPlaytest? Network => null;
    ValueTask<JsonElement> ExchangeAsync(JsonObject request, CancellationToken token, Action? beforeSend = null);
    IGameTimeChannel? NewObserver() => null;
}

// Only an unambiguous, correlated refusal of a paired setup request may
// indicate a tick in progress. A missing reply is never such a refusal.
internal sealed class GameTimeBusyException() : Exception("GameTimeBusy");

internal sealed class GameInputRejectedException(string code) : Exception("GameInputRejected")
{
    internal string Code { get; } = code;

    internal static GameInputRejectedException FromHost(string message)
    {
        const string prefix = "Gua game input rejected: ";
        var code = message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message;
        return new(code is "invalid_argument" or "action_not_found" or "inactive" or
            "unsupported" or "invalid_value" or "invalid_lease" or "confirmation_required" or
            "invalid_request" or "guarded_request_limit" ? code : "unknown");
    }
}

internal sealed class GameTimeChannel(Func<(Uri Endpoint, string? Key)> resolve, TimeSpan timeout, int maxBytes,
    Action verify, Action<int>? verifyPeer, NetworkPlaytest? network = null) : IGameTimeChannel
{
    public NetworkPlaytest? Network => network;
    internal GameTimeChannel(Uri endpoint, TimeSpan timeout, int maxBytes, Action verify)
        : this(() => (endpoint, null), timeout, maxBytes, verify, null) { }

    internal static void RequireLocal(Uri endpoint)
    {
        if (endpoint.Scheme != "ws" || endpoint.Host != "127.0.0.1" || endpoint.Port <= 0 ||
            endpoint.AbsolutePath != "/" || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidOperationException("LocalTimeHostRequired");
    }

    private readonly ClientWebSocket socket = new();
    private HttpMessageInvoker? transport;
    private readonly byte[] buffer = new byte[16384];
    private int sequence;
    public bool Authenticated { get; private set; }

    private async ValueTask ConnectPairAsync(Uri endpoint, string? key, CancellationToken token)
    {
        if (verifyPeer is null) throw new InvalidOperationException("TimeControlPeerRequired");
        // Pin this exact TCP connection. A listener may be replaced between a
        // port check and a WebSocket upgrade. Never follow redirects or proxies.
        int sourcePort = 0;
        transport = new(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ConnectCallback = async (_, ct) =>
            {
                var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await client.ConnectAsync(IPAddress.Loopback, endpoint.Port, ct).ConfigureAwait(false);
                    sourcePort = ((IPEndPoint)client.LocalEndPoint!).Port;
                    return new NetworkStream(client, ownsSocket: true);
                }
                catch { client.Dispose(); throw; }
            }
        });
        await socket.ConnectAsync(endpoint, transport, token).ConfigureAwait(false);
        verify();
        verifyPeer(sourcePort);
        if (key is not null) await AuthenticateAsync(key, token).ConfigureAwait(false);
    }

    private async ValueTask AuthenticateAsync(string key, CancellationToken token)
    {
        if (key.Length != 64 || !key.All(char.IsAsciiHexDigitLower)) throw new InvalidDataException("TimeAuthenticationFailed");
        var bytes = Encoding.ASCII.GetBytes(key);
        try
        {
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            int length = 0;
            while (true)
            {
                var part = await socket.ReceiveAsync(buffer.AsMemory(length, 128 - length), token).ConfigureAwait(false);
                length += part.Count;
                if (part.MessageType != WebSocketMessageType.Text || length >= 128)
                    throw new InvalidDataException("TimeAuthenticationFailed");
                if (part.EndOfMessage) break;
            }
            if (!buffer.AsSpan(0, length).SequenceEqual("{\"type\":\"authenticated\"}"u8))
                throw new InvalidDataException("TimeAuthenticationFailed");
            Authenticated = true;
        }
        catch (WebSocketException) { throw new InvalidDataException("TimeAuthenticationFailed"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public async ValueTask<JsonElement> ExchangeAsync(JsonObject request, CancellationToken token, Action? beforeSend = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var ct = deadline.Token;
        bool checkingBoundary = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            verify();
            if (sequence == 0 && network is not null)
            {
                try { await network.Control.ConnectAsync(socket, ct).ConfigureAwait(false); }
                catch (Exception e) when (e is InvalidDataException or WebSocketException)
                { throw new InvalidDataException("TimeAuthenticationFailed"); }
                Authenticated = true;
                verify();
            }
            else if (sequence == 0)
            {
                var (endpoint, key) = resolve();
                RequireLocal(endpoint);
                if (verifyPeer is null && key is null)
                {
                    socket.Options.Proxy = null;
                    await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                }
                else await ConnectPairAsync(endpoint, key, ct).ConfigureAwait(false);
                verify();
            }
            var id = checked(++sequence);
            request["id"] = id;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
            ct.ThrowIfCancellationRequested();
            checkingBoundary = true;
            beforeSend?.Invoke();
            checkingBoundary = false;
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
            using var message = new MemoryStream();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var part = await socket.ReceiveAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (part.MessageType != WebSocketMessageType.Text || part.Count > maxBytes - message.Length)
                    throw new InvalidDataException("TimeReplyInvalid");
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length),
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                var root = doc.RootElement;
                RequireDistinct(root);
                if (!root.TryGetProperty("id", out var correlation) &&
                    root.TryGetProperty("type", out var type) && type.GetString() == "snapshot")
                {
                    message.SetLength(0);
                    continue;
                }
                var result = ParseReply(root, id, request["type"]!.GetValue<string>(), Authenticated);
                ct.ThrowIfCancellationRequested();
                return result;
            }
        }
        // A local veto happens before any write. Keep the owner available for
        // neutralization and restoration, even if the dispatch budget expired.
        catch when (checkingBoundary) { throw; }
        catch (GameTimeBusyException) { throw; }
        catch (GameInputRejectedException) { throw; } // A correlated refusal leaves the lease connection usable.
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Dispose();
            throw new TimeoutException("TimeRequestTimeout");
        }
        catch { Dispose(); throw; }
    }

    private static void RequireDistinct(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return;
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in value.EnumerateObject())
            if (!keys.Add(field.Name)) throw new InvalidDataException("TimeReplyInvalid");
    }

    internal static JsonElement ParseReply(JsonElement reply, int id, string command, bool authenticated = false)
    {
        if (reply.GetProperty("id").GetInt32() != id) throw new InvalidDataException("TimeReplyInvalid");
        var accepted = reply.GetProperty("ok").GetBoolean();
        if (reply.TryGetProperty("error", out var error))
        {
            if (accepted || reply.EnumerateObject().Count() != 3 || error.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(error.GetString())) throw new InvalidDataException("TimeReplyInvalid");
            if (authenticated && error.GetString() == "busy" &&
                command is "game_time_acquire" or "game_time_pause" or "game_time_resume" or "game_time_slow")
                throw new GameTimeBusyException();
            if (ControlledUiChannel.IsDispatch(command)) throw new ControlledUiChannel.Rejection(error.GetString()!);
            if (command is not ("guarded_press_physical_key" or "guarded_press_game_input_action" or
                    "guarded_set_game_input_action" or "guarded_release_game_input_action"))
                throw new InvalidDataException("TimeReplyInvalid");
            throw GameInputRejectedException.FromHost(error.GetString()!);
        }
        if (!accepted) throw new InvalidDataException("TimeReplyInvalid");
        var result = reply.GetProperty("result");
        RequireDistinct(result);
        return result.Clone();
    }

    public IGameTimeChannel NewObserver() => new GameTimeChannel(resolve, timeout, maxBytes, verify, verifyPeer, network);
    public void Dispose() { socket.Dispose(); transport?.Dispose(); }
}
