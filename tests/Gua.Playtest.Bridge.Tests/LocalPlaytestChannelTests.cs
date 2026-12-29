using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

// A real local WebSocket peer for transport boundaries. Game-time semantics
// are tested separately with the native host and the registered Godot game.
public sealed class LocalPlaytestChannelTests : IDisposable
{
    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
    private readonly Uri endpoint;
    private readonly string key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
    private readonly List<int> verified = [];

    public LocalPlaytestChannelTests()
    {
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        endpoint = new($"ws://127.0.0.1:{number}/");
        listener.Prefixes.Add($"http://127.0.0.1:{number}/");
        listener.Start();
    }

    private GameTimeChannel Channel(Action<int>? peer = null, bool legacy = false) =>
        new(() => (endpoint, legacy ? null : key), TimeSpan.FromSeconds(7), 8192, () => { }, peer ?? verified.Add);

    private async Task<WebSocket> Accept()
    {
        var context = await listener.GetContextAsync().WaitAsync(deadline.Token);
        var socket = (await context.AcceptWebSocketAsync(null).WaitAsync(deadline.Token)).WebSocket;
        return socket;
    }

    private async Task<string?> Read(WebSocket socket)
    {
        byte[] buffer = new byte[1024];
        int length = 0;
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(length), deadline.Token);
            if (frame.MessageType == WebSocketMessageType.Close) return null;
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            length += frame.Count;
            Assert.InRange(length, 1, buffer.Length - 1);
            if (frame.EndOfMessage) return Encoding.UTF8.GetString(buffer, 0, length);
        }
    }

    private async Task NoMoreMessages(WebSocket socket)
    {
        try { Assert.Null(await Read(socket)); }
        catch (WebSocketException) { } // The client aborts the rejected socket.
    }

    private Task Send(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, deadline.Token).AsTask();

    private static JsonObject Request(string type = "get_version") => new() { ["type"] = type };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PeerMismatchSendsNeitherKeyNorCommand(bool legacy)
    {
        using var client = Channel(port =>
        {
            verified.Add(port);
            throw new InvalidOperationException("WrongPeer");
        }, legacy);
        var call = client.ExchangeAsync(Request(), deadline.Token).AsTask();
        using var socket = await Accept();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => call);
        Assert.Equal("WrongPeer", failure.Message);
        Assert.InRange(Assert.Single(verified), 1, 65535);
        Assert.False(client.Authenticated);
        await NoMoreMessages(socket);
    }

    [Fact]
    public async Task UnexpectedAuthenticationReplyStopsBeforeDiscovery()
    {
        using var client = Channel();
        var call = client.ExchangeAsync(Request(), deadline.Token).AsTask();
        using var socket = await Accept();
        Assert.True(await Read(socket) == key);
        Assert.InRange(Assert.Single(verified), 1, 65535);
        await Send(socket, """{"type":"authenticated","error":"denied"}""");
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => call);
        Assert.Equal("TimeAuthenticationFailed", failure.Message);
        Assert.False(client.Authenticated);
        await NoMoreMessages(socket);
    }

    [Fact]
    public async Task LocalDispatchVetoPreservesOwnerAndRecoveryAuthenticatesAgain()
    {
        using var client = Channel();
        var veto = client.ExchangeAsync(Request("guarded_set_game_input_action"), deadline.Token,
            () => throw new InvalidOperationException("BudgetDenied")).AsTask();
        using var socket = await Accept();
        Assert.True(await Read(socket) == key);
        await Send(socket, """{"type":"authenticated"}""");
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => veto);
        Assert.Equal("BudgetDenied", failure.Message);
        Assert.True(client.Authenticated);

        async Task ConfirmRead(WebSocket peer, Task<JsonElement> pending, int id)
        {
            using var request = JsonDocument.Parse((await Read(peer))!);
            Assert.Equal("get_game_time", request.RootElement.GetProperty("type").GetString());
            Assert.Equal(id, request.RootElement.GetProperty("id").GetInt32());
            await Send(peer, JsonSerializer.Serialize(new { id, ok = true, result = new { read = true } }));
            Assert.True((await pending).GetProperty("read").GetBoolean());
        }
        await ConfirmRead(socket, client.ExchangeAsync(Request("get_game_time"), deadline.Token).AsTask(), 2);
        Assert.Single(verified);
        using var observer = client.NewObserver();
        var read = observer.ExchangeAsync(Request("get_game_time"), deadline.Token).AsTask();
        using var second = await Accept();
        Assert.True(await Read(second) == key);
        Assert.Equal(2, verified.Distinct().Count());
        await Send(second, """{"type":"authenticated"}""");
        await ConfirmRead(second, read, 1);
        Assert.True(observer.Authenticated);
    }

    public void Dispose()
    {
        listener.Close();
        deadline.Dispose();
    }
}
