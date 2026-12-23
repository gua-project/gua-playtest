using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Execution;
using Gua.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class RuntimeNetworkTests
{
    [Fact]
    public async Task A_bridge_echoing_the_credential_in_a_receipt_cannot_put_it_in_runtime_output()
    {
        var key = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var redactor = RuntimeRunTarget.CreateRedactor(key);
        var receipt = new GuardedUiReceipt(GuaRemoteDispatchState.Rejected, true, null, null, "host-rejected",
            "game", 1, "Player", 3, DispatchError: "remote-" + key);
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var exit = await CommandOutput.WriteAsync(output, diagnostics, true, "Failed", "ActionFailed", 1,
            new { setupClick = receipt }, redactor);
        Assert.Equal(1, exit);
        Assert.DoesNotContain(key, output.ToString() + diagnostics);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("ActionFailed", result.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LaterBuildMismatchOverridesTheInitialReadyConnection(bool beforeClick, bool beforeInput)
    {
        using var runtime = new Gua.Runtime.GuaRuntime();
        if (beforeInput) runtime.EnableGameInput(Gua.Runtime.GuaGameInputCapabilities.Semantic, () => { });
        void Publish(string build)
        {
            runtime.BeginFrame("test");
            runtime.RegisterNode(new("play", "button", "Play", new(0, 0, 10, 10)));
            runtime.RegisterNode(new("playtest-build." + build, "text", "Build", new(0, 0, 10, 10)));
            runtime.EndFrame();
        }
        Publish("approved");
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var key = RandomNumberGenerator.GetHexString(64, lowercase: true);
        Assert.True(runtime.StartNetworkInspectorBridge(IPAddress.Loopback, key, port));
        var profile = new RuntimeNetworkProfile(Guid.NewGuid(), $"ws://127.0.0.1:{port}", true, "approved");
        var endpoint = new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, key);
        var connector = new RuntimeRunConnector(uri => new GuaObservationConnection(uri, "approved", "Debug",
            new FakeClock(), null, null, 100, 65536, TimeSpan.FromSeconds(3), () => { }, (_, _) => { },
            beforeClick, null, false, endpoint, profile)
        {
            CreateInput = beforeInput ? source => source.CreateGuardedGameInput("run", 1, ["attack"]) : null
        });
        var acquired = await connector.ConnectAsync(profile.Endpoint, default);
        try
        {
            Assert.Equal("ready", connector.Status(RunReason.ExecutionError));
            Publish("other");
            var error = beforeInput
                ? Assert.Throws<InvalidDataException>(() => connector.Connection!.Input!.Send("one", GameInputVerb.Press,
                    "attack", () => Assert.Fail("unexpected dispatch")))
                : beforeClick
                ? Assert.Throws<InvalidDataException>(() => connector.Connection!.Click!.Click("play", () => Assert.Fail("unexpected dispatch"), default))
                : await Assert.ThrowsAsync<InvalidDataException>(() => acquired.IdentifyAsync(default).AsTask());
            Assert.Equal("RuntimeBuildMismatch", error.Message);
            Assert.Equal("build_mismatch", connector.Status(RunReason.ExecutionError));
        }
        finally { Assert.True(await acquired.ReleaseAsync(default)); }
    }

    [Theory]
    [InlineData("ws://localhost:80", false)]
    [InlineData("wss://secret@localhost:80", false)]
    [InlineData("wss://localhost:80/?key=secret", false)]
    [InlineData("ws://localhost:80/key", true)]
    public void RejectsUnapprovedDestination(string url, bool isolated)
        => Assert.Throws<ArgumentException>(() => new RuntimeNetworkProfile(Guid.NewGuid(), url, isolated, "approved"));

    [Theory]
    [InlineData("success")]
    [InlineData("wrong-key")]
    [InlineData("wrong-build")]
    [InlineData("wrong-ack")]
    [InlineData("invalid-certificate")]
    public async Task AuthenticatesEveryNewConnectionBeforeObserving(string mode)
    {
        var key = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var observed = 0;
        var accepted = 0;
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, listen =>
        {
            if (mode == "invalid-certificate") listen.UseHttps(cert);
        }));
        await using var server = builder.Build();
        server.UseWebSockets();
        server.Run(async context =>
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            Interlocked.Increment(ref accepted);
            var buffer = new byte[1024];
            var received = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
            if (Encoding.UTF8.GetString(buffer, 0, received.Count) != key)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.PolicyViolation, "", context.RequestAborted);
                return;
            }
            async Task Send(object value) => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, context.RequestAborted);
            if (mode == "wrong-ack")
            {
                await Send(new { type = "snapshot" });
                return;
            }
            await Send(new { type = "authenticated" });
            await Send(new { type = "snapshot", snapshot = new { } });
            received = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
            using var command = JsonDocument.Parse(buffer.AsMemory(0, received.Count));
            if (command.RootElement.GetProperty("type").GetString() != "get_ui_tree") return;
            Interlocked.Increment(ref observed);
            var node = new { id = "playtest-build.actual", role = "text", visible = true, enabled = true, bounds = new { }, actions = Array.Empty<string>() };
            await Send(new { id = command.RootElement.GetProperty("id"), ok = true, result = new
                { schemaVersion = 2, frameSequence = 1, revision = 1, screen = "fixture", nodes = new[] { node } } });
        });
        await server.StartAsync();
        var profile = new RuntimeNetworkProfile(Guid.NewGuid(), server.Urls.Single().Replace("http", "ws"), true,
            mode == "wrong-build" ? "different" : "actual");
        var credential = Encoding.ASCII.GetBytes(mode == "wrong-key" ? RandomNumberGenerator.GetHexString(64, lowercase: true) : key);
        Task Observe() => RuntimeNetworkObservation.ObserveAsync(profile, credential, CancellationToken.None);
        if (mode == "wrong-ack")
        {
            var endpoint = new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, key);
            var connector = new RuntimeRunConnector(uri => new GuaObservationConnection(uri, "actual", "Debug",
                new FakeClock(), null, null, 100, 65536, TimeSpan.FromSeconds(3), () => { }, (_, _) => { },
                false, null, false, endpoint, profile));
            await Assert.ThrowsAsync<InvalidDataException>(() => connector.ConnectAsync(profile.Endpoint, default).AsTask());
            Assert.Equal("authentication_failed", connector.Status(RunReason.ExecutionError));
        }
        if (mode == "success")
        {
            await Observe();
            await Observe();
            Assert.Equal(2, accepted);
            Assert.Equal(2, observed);
        }
        else if (mode == "invalid-certificate")
        {
            await Assert.ThrowsAsync<WebSocketException>(Observe);
            Assert.Equal(0, accepted);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(Observe);
            Assert.Equal(mode == "wrong-build" ? "RuntimeBuildMismatch" : "RuntimeAuthenticationFailed", error.Message);
            Assert.Equal(mode == "wrong-build" ? 1 : 0, observed);
        }
    }
}
