using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.GuaIntegration;

// A bounded, non-reconnecting loopback owner for controlled Runs.
internal interface IGameTimeChannel : IDisposable
{
    ValueTask<JsonElement> ExchangeAsync(JsonObject request, CancellationToken token, Action? beforeSend = null);
    IGameTimeChannel? NewObserver() => null;
}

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

internal sealed class GameTimeChannel(Uri endpoint, TimeSpan timeout, int maxBytes, Action verify) : IGameTimeChannel
{
    internal static void RequireLocal(Uri endpoint)
    {
        if (endpoint.Scheme != "ws" || endpoint.Host != "127.0.0.1" || endpoint.Port <= 0 ||
            endpoint.AbsolutePath != "/" || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new InvalidOperationException("LocalTimeHostRequired");
    }

    private readonly ClientWebSocket socket = new();
    private readonly byte[] buffer = new byte[16384];
    private int sequence;

    public async ValueTask<JsonElement> ExchangeAsync(JsonObject request, CancellationToken token, Action? beforeSend = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var ct = deadline.Token;
        try
        {
            ct.ThrowIfCancellationRequested();
            verify();
            if (sequence == 0)
            {
                RequireLocal(endpoint);
                socket.Options.Proxy = null;
                await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
                verify();
            }
            var id = checked(++sequence);
            request["id"] = id;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
            ct.ThrowIfCancellationRequested();
            beforeSend?.Invoke();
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
                var result = ParseReply(root, id, request["type"]!.GetValue<string>());
                ct.ThrowIfCancellationRequested();
                return result;
            }
        }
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

    internal static JsonElement ParseReply(JsonElement reply, int id, string command)
    {
        if (reply.GetProperty("id").GetInt32() != id) throw new InvalidDataException("TimeReplyInvalid");
        var accepted = reply.GetProperty("ok").GetBoolean();
        if (reply.TryGetProperty("error", out var error))
        {
            if (accepted || reply.EnumerateObject().Count() != 3 || error.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(error.GetString())) throw new InvalidDataException("TimeReplyInvalid");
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

    public IGameTimeChannel NewObserver() => new GameTimeChannel(endpoint, timeout, maxBytes, verify);
    public void Dispose() => socket.Dispose();
}
