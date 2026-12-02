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
    public async Task RegistrationPublishesOnlyAfterProbeAndKeychainCommit()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var root = temp.FullName;
            var envPath = Path.Combine(root, "env.json");
            var example = Path.Combine(AppContext.BaseDirectory, "../../../../../fixtures/contracts/environment.json");
            var environment = JsonNode.Parse(await File.ReadAllBytesAsync(example))!;
            environment["connection"] = new JsonObject { ["endpoint"] = "ws://localhost:8765" };
            environment["permissions"]!["actionIds"] = new JsonArray();
            await File.WriteAllTextAsync(envPath, environment.ToJsonString());
            var candidate = new IosDeviceSettings(Guid.NewGuid(), "ws://localhost:8765", true,
                environment["buildId"]!.GetValue<string>(), envPath, root, root, Guid.Empty);
            var registry = new IosDeviceRegistry(root);
            var key = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetHexString(64, lowercase: true));
            var secrets = new HashSet<string>();
            bool probeOk = false, storeOk = true;
            int probes = 0;
            Task Register(bool update, IosDeviceSettings settings) => registry.RegisterAsync("qa", update, settings, key,
                (profile, secret, _) =>
                {
                    probes++;
                    Assert.Equal(candidate.Device, profile.Device);
                    Assert.Equal(key, secret.ToArray());
                    if (!probeOk) throw new InvalidDataException("RuntimeAuthenticationFailed");
                    return Task.CompletedTask;
                }, (account, bytes, count) => storeOk && secrets.Add(account), account => secrets.Remove(account), default);
            Assert.Equal("RuntimeAuthenticationFailed", (await Assert.ThrowsAsync<InvalidDataException>(() => Register(false, candidate))).Message);
            Assert.Throws<InvalidDataException>(() => registry.Load("qa"));
            probeOk = true;
            await Register(false, candidate);
            var first = new IosDeviceRegistry(root).Load("qa");
            Assert.Equal(candidate with { Generation = first.Generation }, first);
            Assert.DoesNotContain(Encoding.ASCII.GetString(key), await File.ReadAllTextAsync(Path.Combine(root, "qa.json")));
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
            storeOk = false;
            await Assert.ThrowsAsync<InvalidDataException>(() => Register(true, candidate));
            Assert.Equal(first, registry.Load("qa"));
            Assert.Equal(first.Account, Assert.Single(secrets));
            storeOk = true;
            using var cancellation = new CancellationTokenSource();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => registry.RegisterAsync("qa", true, candidate, key,
                (_, _, _) => Task.CompletedTask, (account, _, _) =>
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
        }
        finally { temp.Delete(recursive: true); }
    }
}
