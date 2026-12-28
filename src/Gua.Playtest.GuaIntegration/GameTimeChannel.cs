using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.GuaIntegration;

// game_time_v1 is additive to protocol 2. The pinned SDK does not expose this
// owner yet. Keep all time and held-input commands on ONE non-reconnecting
// loopback connection. No arbitrary command port is exposed to a Planner.
internal interface IGameTimeChannel : IDisposable
{
    ValueTask<JsonElement> ExchangeAsync(JsonObject request, CancellationToken token, Action? beforeSend = null);
    IGameTimeChannel? NewObserver() => null;
}

internal sealed class GameTimeChannel(Uri endpoint, TimeSpan timeout, int maxBytes, Action verify) : IGameTimeChannel
{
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
                if (endpoint.Scheme != "ws" || endpoint.Host != "127.0.0.1" || endpoint.Port <= 0 ||
                    endpoint.AbsolutePath != "/" || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
                    throw new InvalidOperationException("LocalTimeHostRequired");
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
                if (!root.TryGetProperty("id", out var correlation) &&
                    root.TryGetProperty("type", out var type) && type.GetString() == "snapshot")
                {
                    message.SetLength(0);
                    continue;
                }
                if (correlation.GetInt32() != id || !root.GetProperty("ok").GetBoolean() || root.TryGetProperty("error", out _))
                    throw new InvalidDataException("TimeReplyInvalid");
                ct.ThrowIfCancellationRequested();
                return root.GetProperty("result").Clone();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Dispose();
            throw new TimeoutException("TimeRequestTimeout");
        }
        catch { Dispose(); throw; }
    }

    public IGameTimeChannel NewObserver() => new GameTimeChannel(endpoint, timeout, maxBytes, verify);
    public void Dispose() => socket.Dispose();
}
