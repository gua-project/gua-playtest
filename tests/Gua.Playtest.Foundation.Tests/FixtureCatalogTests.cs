using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Cli;
using Gua.Playtest.GuaIntegration;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class FixtureIntegrationTests
{
    [WindowsFixture]
    public async Task Inspect_observes_only_the_current_public_shop_without_input()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        var game = new FixtureCase(FixtureCase.NewSuite(), "load-shop");
        var key = RandomNumberGenerator.GetHexString(64, lowercase: true);
        var build = "sha256-" + game.ImageHash;
        var profile = new RuntimeNetworkProfile(Guid.NewGuid(), game.Endpoint, true, build);
        var input = game.FilePath("profile.json");
        game.Write("profile.json", new { device = profile.Device, endpoint = game.Endpoint, trustedIsolatedLan = true, build });
        using var process = await game.StartExternalAsync(token, key);
        try
        {
            var title = await Inspect("title.json");
            Assert.Equal("load", Assert.Single(title["observedUi"]!.AsArray())!["id"]!.ToString());
            Assert.DoesNotContain("purchaseCount", title.ToJsonString());
            Assert.DoesNotContain(game.Facts(), f => f["kind"]!.ToString() == "load");

            // A separate fixture driver enters the shop between two read-only exports.
            var network = new GuaNetworkBridgeEndpoint(game.Endpoint, key);
            using (var source = new BridgeObservations(game.Endpoint, GuaObservationProfile.Player,
                TimeSpan.FromSeconds(5), 100, 1048576, network, profile))
            using (var driver = source.CreateGuardedUiClick())
            {
                var load = driver.Click("load", token.ThrowIfCancellationRequested, token);
                while (load.State == GuaRemoteDispatchState.Enqueued)
                {
                    await Task.Delay(25, token);
                    load = driver.Poll();
                }
                Assert.True(load.Succeeded);
            }
            var shop = await Inspect("shop.json");
            Assert.Equal("purchase", Assert.Single(shop["observedUi"]!.AsArray())!["id"]!.ToString());
            var count = Assert.Single(shop["observedStates"]!.AsArray(), s => s!["name"]!.ToString() == "purchaseCount")!;
            Assert.Equal("world", count["source"]!.ToString());
            Assert.Equal("integer", count["type"]!.ToString());
            var bad = game.FilePath("wrong-build.json");
            game.Write("wrong-build.json", new { device = profile.Device, endpoint = game.Endpoint, trustedIsolatedLan = true, build = "wrong" });
            using var failure = new StringWriter();
            Assert.Equal(2, await InspectCommand.ExecuteAsync(["inspect", "--network-profile", bad, "--export", game.FilePath("failed.json")],
                failure, TextWriter.Null, true, token, (_, _) => Task.FromResult(Encoding.ASCII.GetBytes(key))));
            Assert.Equal("RuntimeBuildMismatch", JsonNode.Parse(failure.ToString())!["code"]!.ToString());
            Assert.False(File.Exists(game.FilePath("failed.json")));
            Assert.Single(game.Facts(), f => f["kind"]!.ToString() == "load");
            Assert.DoesNotContain(game.Facts(), f => f["kind"]!.ToString() is "transaction" or "request" or "input");
            Assert.False(process.HasExited);
            game.VerifySeals();
        }
        finally { FixtureCase.Stop(process); }

        using var offline = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["inspect", "--catalog", game.FilePath("shop.json"), "--json"], offline, token));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllBytes(game.FilePath("shop.json"))),
            JsonNode.Parse(offline.ToString())!["details"]));

        async Task<JsonNode> Inspect(string name)
        {
            var path = game.FilePath(name);
            using var output = new StringWriter();
            using var error = new StringWriter();
            var bytes = Encoding.ASCII.GetBytes(key);
            var exit = await InspectCommand.ExecuteAsync(["inspect", "--network-profile", input, "--export", path],
                output, error, true, token, (p, _) => Task.FromResult(p.Device == profile.Device ? bytes : []));
            Assert.True(exit == 0, output.ToString());
            Assert.All(bytes, b => Assert.Equal(0, b));
            Assert.Empty(error.ToString());
            var saved = File.ReadAllText(path);
            foreach (var marker in new[] { key, game.Marker, "internal", "calm", "Move right", "playtest-build.", game.Endpoint, "\"value\"" })
                Assert.DoesNotContain(marker, saved + output);
            var catalog = JsonNode.Parse(saved)!;
            Assert.True(JsonNode.DeepEquals(catalog, JsonNode.Parse(output.ToString())!["details"]));
            Assert.Equal(build, catalog["buildId"]!.ToString());
            Assert.Equal("partial", catalog["completeness"]!.ToString());
            Assert.Equal("player", catalog["profile"]!.ToString());
            Assert.Equal("game-input-actions-v2", catalog["actionSource"]!.ToString());
            Assert.Contains(catalog["observedStates"]!.AsArray(), s => s!["name"]!.ToString() == "phase" &&
                s["type"]!.ToString() == "string" && s["runtimeId"]!.ToString() == "enemy-a");
            var actions = catalog["declaredActions"]!.AsArray();
            Assert.Equal(["attack", "forward", "guard", "right"], actions.Select(a => a!["id"]!.ToString()).Order());
            Assert.All(actions, a => Assert.Equal("button", a!["argumentType"]!.ToString()));
            return catalog;
        }
    }
}
