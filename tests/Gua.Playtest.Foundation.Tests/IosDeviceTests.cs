using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class IosDeviceTests
{
    [Theory]
    [InlineData("verified", true, true)]
    [InlineData("rejected", false, true)]
    [InlineData("unconfirmed", false, false)]
    public async Task ProfiledDeploymentUsesOneInstallerAndPreservesUnconfirmedReservation(string outcome, bool launches, bool released)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var id = Guid.NewGuid();
            var calls = new List<string>();
            var deployment = new Runner.Preparation.IosDeviceDeployment(id, root.CreateSubdirectory("Sample.app").FullName,
                "test.sample", root.FullName, (tool, args, _) =>
                {
                    Assert.Equal("/usr/bin/xcrun", tool);
                    Assert.Equal(new[] { "devicectl", "device", "process", "launch", "--device", id.ToString("D"), "test.sample" }, args);
                    calls.Add("launch");
                    return Task.CompletedTask;
                }, _ =>
                {
                    calls.Add("install");
                    return outcome == "unconfirmed" ? throw new IOException() : Task.FromResult(outcome == "verified");
                });
            if (launches) await deployment.DeployAsync(default);
            else await Assert.ThrowsAsync<IOException>(() => deployment.DeployAsync(default));
            Assert.Equal(launches ? new[] { "install", "launch" } : ["install"], calls);
            Assert.Equal(released, !File.Exists(Path.Combine(root.FullName, id.ToString("D") + ".lock")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task BundleDeploymentBindsTheSignedExecutableToThePublishedHash()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var app = root.CreateSubdirectory("Sample.app").FullName;
            var path = Path.Combine(app, "Sample");
            await File.WriteAllTextAsync(path, "original");
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
            var product = await IosProductInstaller.DescribeAsync(app, new(root.FullName, path, hash, null), default);
            Assert.Equal(path, (await product.VerifyAsync(root.FullName, default)).EntryPoint);
            await File.WriteAllTextAsync(path, "changed");
            await Assert.ThrowsAsync<InvalidDataException>(() => product.VerifyAsync(root.FullName, default));
            await Assert.ThrowsAsync<InvalidDataException>(() => IosProductInstaller.DescribeAsync(app,
                new(root.FullName, Path.Combine(root.FullName, "Sample"), hash, null), default));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ExplicitSelectionUsesThePairedPhysicalDeviceIdentifier()
    {
        var id = Guid.NewGuid();
        object Device(string name, string reality = "physical", string platform = "iOS", string pairing = "paired") =>
            new { identifier = name == "second" ? id : Guid.NewGuid(), hardwareProperties = new { platform, reality },
                deviceProperties = new { name }, connectionProperties = new { pairingState = pairing } };
        var doc = JsonSerializer.SerializeToElement(new { result = new { devices = new[] {
            Device("simulator", "simulated"), Device("first"), Device("watch", platform: "watchOS"),
            Device("second"), Device("unpaired", pairing: "unpaired") } } });
        var devices = IosDeviceCommand.Devices(doc);
        Assert.Equal(["first", "second"], devices.Select(x => x.Name));
        Assert.Equal(id, IosDeviceCommand.Select(devices, "2").Id);
        Assert.Throws<InvalidDataException>(() => IosDeviceCommand.Select(devices, ""));
        Assert.Throws<InvalidDataException>(() => IosDeviceCommand.Select(devices, "3"));
    }

    [Fact]
    public void AmbiguousQaLanPermissionIsRejectedBeforeResolvingTheKey()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = temp.FullName;
            var device = new IosDeviceSettings(Guid.NewGuid(), "ws://127.0.0.1:8765", true, "sample",
                Path.Combine(root, "environment.json"), root, root, Guid.NewGuid());
            var registration = Directory.CreateDirectory(Path.Combine(root, "registered-devices"));
            var file = Path.Combine(registration.FullName, "phone.json");
            var json = JsonSerializer.Serialize(device.Profile.Runtime with { RuntimeKeyReference = device.Account });
            File.WriteAllText(file, json);
            File.WriteAllText(Path.Combine(root, device.Generation.ToString("N") + ".binding"),
                JsonSerializer.Serialize(new { device.EnvironmentFile, device.OutputRoot, device.AllowedRoot }));
            var registry = new IosDeviceRegistry(root);
            Assert.Equal(device, registry.Load("phone"));
            File.WriteAllText(file, "{\"TrustedIsolatedLan\":false," + json[1..]);
            Assert.Throws<JsonException>(() => registry.Load("phone"));
            File.WriteAllText(file, "{\"trustedIsolatedLan\":false," + json[1..]);
            Assert.Throws<JsonException>(() => registry.Load("phone"));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public async Task RegistrationPublishesOnlyAfterProbeAndKeychainCommit()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = temp.FullName;
            var key = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetHexString(64, lowercase: true));
            bool probeOk = false, storeOk = true, malformedReply = false, closeAfterAuth = false;
            int probes = 0;
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            await using var server = builder.Build();
            server.UseWebSockets();
            server.Run(async context =>
            {
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var buffer = new byte[1024];
                var input = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                Assert.Equal(key, buffer[..input.Count]);
                Interlocked.Increment(ref probes);
                async Task Send(object value) => await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(),
                    WebSocketMessageType.Text, true, context.RequestAborted);
                await Send(new { type = probeOk ? "authenticated" : "denied" });
                if (!probeOk) return;
                input = await socket.ReceiveAsync(buffer.AsMemory(), context.RequestAborted);
                using var command = JsonDocument.Parse(buffer.AsMemory(0, input.Count));
                Assert.Equal("get_ui_tree", command.RootElement.GetProperty("type").GetString());
                if (closeAfterAuth)
                {
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", context.RequestAborted);
                    return;
                }
                if (malformedReply)
                {
                    await Send(new { id = command.RootElement.GetProperty("id"), ok = true, result = new { } });
                    return;
                }
                await Send(new { id = command.RootElement.GetProperty("id"), ok = true,
                    result = new { nodes = new[] { new { id = "playtest-build.fixture-build-A" } } } });
            });
            await server.StartAsync();
            var url = server.Urls.Single().Replace("http", "ws");
            var envPath = Path.Combine(root, "env.json");
            var example = Path.Combine(AppContext.BaseDirectory, "../../../../../fixtures/contracts/environment.json");
            var environment = JsonNode.Parse(await File.ReadAllBytesAsync(example))!;
            environment["connection"] = new JsonObject { ["endpoint"] = url };
            environment["permissions"]!["actionIds"] = new JsonArray();
            await File.WriteAllTextAsync(envPath, environment.ToJsonString());
            var candidate = new IosDeviceSettings(Guid.NewGuid(), url, true,
                environment["buildId"]!.GetValue<string>(), envPath, root, root, Guid.Empty);
            var registry = new IosDeviceRegistry(root);
            var secrets = new HashSet<string>();
            Task Register(bool update, IosDeviceSettings settings) => registry.RegisterAsync("qa", update, settings, key,
                (account, bytes, count) => storeOk && secrets.Add(account), account => secrets.Remove(account), default);
            Assert.Equal("RuntimeAuthenticationFailed", (await Assert.ThrowsAsync<InvalidDataException>(() => Register(false, candidate))).Message);
            Assert.Throws<InvalidDataException>(() => registry.Load("qa"));
            probeOk = true;
            await Register(false, candidate);
            var first = new IosDeviceRegistry(root).Load("qa");
            Assert.Equal(candidate with { Generation = first.Generation }, first);
            Assert.DoesNotContain(Encoding.ASCII.GetString(key), await File.ReadAllTextAsync(Path.Combine(root, "registered-devices", "qa.json")));
            Assert.Throws<InvalidDataException>(() => registry.Load("../qa"));
            await Assert.ThrowsAsync<InvalidDataException>(() => Register(false, candidate));
            await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate with { Device = Guid.NewGuid() }));
            await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate with { Build = "different" }));
            var incompatible = Path.Combine(root, "action-environment.json");
            environment["permissions"]!["actionIds"] = new JsonArray("purchase");
            await File.WriteAllTextAsync(incompatible, environment.ToJsonString());
            Assert.Equal("DeviceEnvironmentMismatch", (await Assert.ThrowsAsync<InvalidDataException>(() =>
                Register(true, candidate with { EnvironmentFile = incompatible }))).Message);
            Assert.Equal(first, registry.Load("qa"));
            environment["permissions"]!["actionIds"] = new JsonArray();
            foreach (var policy in new[]
            {
                """{"mode":"step-based","stepTicks":10,"requiredScope":["gameLogic"]}""",
                """{"mode":"slow-motion","scale":0.5,"requiredScope":["gameLogic"]}"""
            })
            {
                environment["timeControl"] = JsonNode.Parse(policy);
                await File.WriteAllTextAsync(incompatible, environment.ToJsonString());
                Assert.True((await StaticPathAuthority.Validator([root]).ValidateFileAsync(incompatible)).IsValid);
                var controlled = candidate with { EnvironmentFile = incompatible };
                Assert.Equal("DeviceEnvironmentMismatch", (await Assert.ThrowsAsync<InvalidDataException>(() =>
                    Register(true, controlled))).Message);
                Assert.Equal(first, registry.Load("qa"));
                Assert.Equal(first.Account, Assert.Single(secrets));
                Assert.Equal(2, probes);
            }
            environment["timeControl"] = new JsonObject { ["mode"] = "real-time" };
            await File.WriteAllTextAsync(incompatible, environment.ToJsonString());
            await (candidate with { EnvironmentFile = incompatible }).ValidateAsync(default);
            var enumRead = environment["permissions"]!["reads"]![0]!.DeepClone().AsObject();
            enumRead.Remove("field");
            enumRead["region"] = "observe";
            enumRead["name"] = "mode";
            enumRead["valueType"] = new JsonObject { ["type"] = "enum", ["enumType"] = "Game.Mode" };
            foreach (var unusable in new[] { new JsonArray(), new JsonArray(enumRead) })
            {
                environment["permissions"]!["reads"] = unusable;
                await File.WriteAllTextAsync(incompatible, environment.ToJsonString());
                Assert.True((await StaticPathAuthority.Validator([root]).ValidateFileAsync(incompatible)).IsValid);
                Assert.Equal("DeviceEnvironmentMismatch", (await Assert.ThrowsAsync<InvalidDataException>(() =>
                    Register(true, candidate with { EnvironmentFile = incompatible }))).Message);
                Assert.Equal(first, registry.Load("qa"));
            }
            Assert.Equal(2, probes);
            probeOk = false;
            await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate));
            probeOk = true;
            malformedReply = true;
            Assert.Equal("RuntimeResponseInvalid", (await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate))).Message);
            Assert.Equal(first, registry.Load("qa"));
            Assert.Equal(first.Account, Assert.Single(secrets));
            malformedReply = false;
            closeAfterAuth = true;
            Assert.Equal("RuntimeHandshakeInterrupted", (await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate))).Message);
            Assert.Equal(first, registry.Load("qa"));
            Assert.Equal(first.Account, Assert.Single(secrets));
            closeAfterAuth = false;
            storeOk = false;
            await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate));
            Assert.Equal(first, registry.Load("qa"));
            Assert.Equal(first.Account, Assert.Single(secrets));
            storeOk = true;
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.RegisterAsync("qa", true, candidate, key,
                (account, _, _) =>
                {
                    cancellation.Cancel();
                    return secrets.Add(account);
                }, account => secrets.Remove(account), cancellation.Token));
            Assert.Equal(first, registry.Load("qa"));
            Assert.Equal(first.Account, Assert.Single(secrets));
            var runs = Directory.CreateDirectory(Path.Combine(root, "runs")).FullName;
            await Register(true, candidate with { OutputRoot = runs });
            var updated = new IosDeviceRegistry(root).Load("qa");
            Assert.NotEqual(first.Generation, updated.Generation);
            Assert.Equal(runs, updated.OutputRoot);
            Assert.Equal(updated.Account, Assert.Single(secrets));
            Assert.Single(Directory.GetFiles(root, "*.binding"));
            var qa = new Gua.Execution.DeviceRegistry(Path.Combine(root, "registered-devices"), new Gua.Execution.MacRuntimeKeyStore());
            Assert.Equal(updated.Account, qa.Load("qa").RuntimeKeyReference);
            Assert.Equal(6, probes);

            // Upgrade a pre-QA registration in place. The original JSON remains
            // authoritative until the verified QA registration is published.
            var legacy = candidate with { Generation = Guid.NewGuid() };
            string legacyPath = Path.Combine(root, "legacy.json");
            await File.WriteAllBytesAsync(legacyPath, JsonSerializer.SerializeToUtf8Bytes(legacy,
                new JsonSerializerOptions { IgnoreReadOnlyProperties = true }));
            secrets.Add(legacy.Account);
            Assert.Equal(legacy, registry.Load("legacy"));
            Task Upgrade() => registry.RegisterAsync("legacy", true, candidate with { OutputRoot = runs }, key,
                (account, _, _) => secrets.Add(account), account => secrets.Remove(account), default);
            probeOk = false;
            await Assert.ThrowsAsync<InvalidDataException>(Upgrade);
            Assert.Equal(legacy, registry.Load("legacy"));
            Assert.Contains(legacy.Account, secrets);
            probeOk = true;
            await Upgrade();
            var current = new IosDeviceRegistry(root).Load("legacy");
            Assert.Equal(current.Account, qa.Load("legacy").RuntimeKeyReference);
            Assert.Equal(runs, current.OutputRoot);
            Assert.NotEqual(legacy.Generation, current.Generation);
            Assert.DoesNotContain(legacy.Account, secrets);
            Assert.Contains(current.Account, secrets);
            Assert.Equal(8, probes);
        }
        finally { temp.Delete(recursive: true); }
    }
}
