using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;

namespace Gua.Playtest.Planners.Live;

internal static class SocketMessage
{
    internal static readonly JsonDocumentOptions Json = new() { AllowDuplicateProperties = false, MaxDepth = 32 };
    internal static async Task<byte[]> ReadAsync(WebSocket socket, int limit, CancellationToken token)
    {
        using var message = new MemoryStream();
        var buffer = new byte[Math.Min(8192, limit)];
        while (true)
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), token);
            if (read.MessageType != WebSocketMessageType.Text || read.Count + message.Length > limit)
                throw new IOException();
            message.Write(buffer, 0, read.Count);
            if (read.EndOfMessage) return message.ToArray();
        }
    }
}

internal interface ILiveConnection
{
    string Stage { get; }
    bool Connected { get; }
    CancellationToken Disconnected { get; }
    ValueTask StopVideoAsync(CancellationToken token);
    Task OpenAsync(object session, CancellationToken token);
    Task<MediaSample> ShowAsync(byte[] png, CancellationToken token);
    Task SendAsync(object command, CancellationToken token);
    Task<JsonElement> ReceiveAsync(CancellationToken token);
    Task<bool> ReleaseAsync(bool closed);
}

internal sealed class LiveQuotaException : Exception;

/// <summary>Authenticated control stays on the .NET side of the WebRTC peer.
/// A Run never retries a session creation or follows a redirect with credentials.</summary>
internal sealed class LiveConnection(string key, HttpMessageHandler? handler = null, BrowserPeer? peer = null) : ILiveConnection
{
    private const string Sessions = "https://api.openai.com/v1/live/sessions";
    private readonly HttpClient client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private readonly BrowserPeer browser = peer ?? new();
    private readonly ClientWebSocket control = new();
    private readonly HttpMessageInvoker invoker = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
    private string? sessionId;
    private bool uncertain;
    public string Stage { get; private set; } = "NotStarted";
    public bool Connected => !browser.Disconnected.IsCancellationRequested && control.State == WebSocketState.Open;
    public CancellationToken Disconnected => browser.Disconnected;
    public ValueTask StopVideoAsync(CancellationToken token) => browser.StopVideoAsync(token);

    public async Task OpenAsync(object session, CancellationToken token)
    {
        Stage = "Browser";
        string offer = await browser.OfferAsync(token);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, browser.Disconnected);
        string sdp = await CreateSessionAsync(session, offer, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        Stage = "Attach";
        control.Options.SetRequestHeader("Authorization", "Bearer " + key);
        await control.ConnectAsync(new Uri($"wss://api.openai.com/v1/live/sessions/{sessionId}/attach"), invoker, linked.Token);
        Stage = "WebRTC";
        await browser.AnswerAsync(sdp, linked.Token);
        Stage = "Running";
    }

    internal async Task<string> CreateSessionAsync(object session, string offer, CancellationToken token)
    {
        Stage = "Create";
        using var request = new HttpRequestMessage(HttpMethod.Post, Sessions)
        {
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", key) },
            Content = JsonContent.Create(new { session, transport = new { type = "webrtc", sdp = offer } })
        };
        // No media can be used after cancellation. Release our local peer
        // immediately, allowing only a brief window to recover a late session
        // ID for hangup. This window never extends the original HTTP limit.
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var recovery = new CancellationTokenSource();
        using var create = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, recovery.Token);
        using var interrupted = token.Register(() =>
        {
            recovery.CancelAfter(TimeSpan.FromMilliseconds(250));
            _ = browser.ReleaseAsync();
        });
        token.ThrowIfCancellationRequested();
        uncertain = true;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, create.Token);
        if ((int)response.StatusCode is >= 400 and < 500 && response.StatusCode != HttpStatusCode.RequestTimeout)
            uncertain = false;
        if (response.StatusCode == HttpStatusCode.TooManyRequests) throw new LiveQuotaException();
        if (response.StatusCode != HttpStatusCode.Created) throw new IOException();
        await response.Content.LoadIntoBufferAsync(256 * 1024, create.Token);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(create.Token), SocketMessage.Json);
        string? id = doc.RootElement.GetProperty("session").GetProperty("id").GetString();
        if (id is not { Length: > 0 and <= 256 } || id is "." or "..") throw new InvalidDataException();
        sessionId = Uri.EscapeDataString(id);
        token.ThrowIfCancellationRequested();
        var transport = doc.RootElement.GetProperty("transport");
        if (transport.GetProperty("type").GetString() != "webrtc" ||
            transport.GetProperty("sdp").GetString() is not { } sdp || !sdp.StartsWith("v=0", StringComparison.Ordinal) ||
            !sdp.Contains("m=video ") || !sdp.Contains("H264/90000", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return sdp;
    }

    public async Task<MediaSample> ShowAsync(byte[] png, CancellationToken token)
    {
        Stage = "Video";
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, browser.Disconnected);
        var sample = await browser.ShowAsync(png, linked.Token);
        Stage = "Delegation";
        return sample;
    }

    public async Task SendAsync(object command, CancellationToken token)
    {
        await control.SendAsync(JsonSerializer.SerializeToUtf8Bytes(command).AsMemory(), WebSocketMessageType.Text, true, token);
    }

    public async Task<JsonElement> ReceiveAsync(CancellationToken token)
    {
        var bytes = await SocketMessage.ReadAsync(control, 1024 * 1024, token);
        return JsonElement.Parse(bytes, SocketMessage.Json);
    }

    public async Task<bool> ReleaseAsync(bool closed)
    {
        var peer = browser.ReleaseAsync();
        control.Dispose();
        invoker.Dispose();
        bool confirmed = closed || !uncertain;
        if (!confirmed && sessionId is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, $"{Sessions}/{sessionId}/hangup")
                { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", key) } };
                using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                confirmed = reply.IsSuccessStatusCode;
            }
            catch (Exception) { confirmed = false; }
        }
        client.Dispose();
        return await peer && confirmed;
    }
}
