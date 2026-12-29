using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace Gua.Playtest.Bridge.Tests;

/// <summary>Real upstream connections, no synthetic successful response. Drops only after native receipt.</summary>
internal sealed class GuardedReplyProxy : IAsyncDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource stop = new(TimeSpan.FromSeconds(15));
    private readonly Task serving;
    public string Endpoint { get; }
    public GuardedReplyProxy(string upstream, Func<string, bool> drop, Func<string,byte[],byte[]>? rewrite = null,
        Func<string, Task>? afterNativeReply = null, int maxConnections = 4, Action<int, string>? observed = null)
    {
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); int number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Endpoint = $"ws://127.0.0.1:{number}/"; listener.Prefixes.Add($"http://127.0.0.1:{number}/"); listener.Start();
        serving = Task.Run(async () =>
        {
            var workers = new List<Task>();
            try
            {
                while (workers.Count < maxConnections)
                {
                    var request = await listener.GetContextAsync().WaitAsync(stop.Token);
                    workers.Add(Forward(request, workers.Count));
                }
            }
            catch (Exception error) when (error is OperationCanceledException or HttpListenerException or ObjectDisposedException) { }
            finally { await Task.WhenAll(workers); }
        });
        async Task Forward(HttpListenerContext request, int connection)
        {
            try
            {
                using var downstream = (await request.AcceptWebSocketAsync(null)).WebSocket;
                using var native = new ClientWebSocket(); await native.ConnectAsync(new Uri(upstream), stop.Token);
                while (!stop.IsCancellationRequested)
                {
                    var command = await Read(downstream, stop.Token); using var input = JsonDocument.Parse(command);
                    observed?.Invoke(connection, input.RootElement.GetProperty("type").GetString()!);
                    await native.SendAsync(command, WebSocketMessageType.Text, true, stop.Token);
                    byte[] reply;
                    while (true)
                    {
                        reply = await Read(native, stop.Token); using var result = JsonDocument.Parse(reply);
                        if (result.RootElement.TryGetProperty("id", out var id) && id.GetInt32() == input.RootElement.GetProperty("id").GetInt32()) break;
                    }
                    string type=input.RootElement.GetProperty("type").GetString()!;
                    if (afterNativeReply is not null) await afterNativeReply(type).WaitAsync(stop.Token);
                    if (drop(type)) { downstream.Abort(); return; }
                    if (rewrite is not null) reply=rewrite(type,reply);
                    await downstream.SendAsync(reply, WebSocketMessageType.Text, true, stop.Token);
                }
            }
            catch (Exception error) when (error is OperationCanceledException or WebSocketException or ObjectDisposedException or HttpListenerException) { }
        }
    }
    private static async Task<byte[]> Read(WebSocket socket, CancellationToken token)
    {
        using var message = new MemoryStream(); var buffer = new byte[8192];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, token);
            if (part.MessageType != WebSocketMessageType.Text) throw new WebSocketException();
            message.Write(buffer, 0, part.Count); if (message.Length > 1048576) throw new InvalidDataException();
            if (part.EndOfMessage) return message.ToArray();
        }
    }
    public async ValueTask DisposeAsync()
    {
        // Match BridgeFaultProxy: cancel/join forwarding before listener cleanup.
        stop.Cancel();
        try { await serving; }
        finally { try { listener.Close(); } catch(ObjectDisposedException) { } finally { stop.Dispose(); } }
    }
}
