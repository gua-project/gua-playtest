using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Testing;
using Gua.Testing.Recording;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class FixtureIntegrationTests
{
    private static JsonObject PurchaseFromCheckpoint()
    {
        var scenario = Contract("scenario");
        var purchase = scenario["goal"]!["success"]!;
        purchase["read"]!["target"]!["selector"] = JsonNode.Parse("""{"id":{"value":"purchase"}}""");
        scenario["setup"] = purchase.DeepClone();
        scenario["setup"]!["expected"]!["value"] = false;
        return scenario;
    }

    private static JsonObject CheckpointEnvironment(JsonObject scenario, FixtureCase game)
    {
        var environment = PlayEnvironment(scenario["setup"]!["read"]!, game, "click");
        environment["fixture"] = new JsonObject { ["fixtureId"] = "shop-checkpoint" };
        return environment;
    }

    private static JsonObject PlayEnvironment(JsonNode read, FixtureCase game, string action)
    {
        var environment = Contract("environment");
        environment["buildId"] = "sha256-" + game.ImageHash;
        environment["connection"] = new JsonObject { ["endpoint"] = game.Endpoint };
        environment["permissions"]!["actionIds"] = new JsonArray(action);
        environment["permissions"]!["reads"] = new JsonArray(read.DeepClone());
        environment["trace"]!["savePolicy"] = "always";
        var limits = JsonNode.Parse(File.ReadAllBytes(game.FilePath("cases.json")))!["shopLimits"]!.AsObject();
        foreach (var item in limits) environment["limits"]![item.Key] = item.Value!.DeepClone();
        return environment;
    }

    [WindowsFixture]
    public async Task One_scenario_loads_a_shop_on_launch_and_authenticated_attach_without_taking_process_ownership()
    {
        var suite = FixtureCase.NewSuite();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = deadline.Token;
        var scenario = PurchaseFromCheckpoint();
        string scenarioFile = Path.Combine(suite, "scenario.json");
        await File.WriteAllBytesAsync(scenarioFile, JsonSerializer.SerializeToUtf8Bytes(scenario), token);
        var game = new FixtureCase(suite, "load-shop", "launch");
        game.Write("environment.json", CheckpointEnvironment(scenario, game));
        var args = Launch(game, "click", scenarioFile);
        args.AddRange(["--setup-click", "shop-checkpoint=load", "--target-id", "purchase"]);
        using var output = new StringWriter();
        int code = await CliApplication.ExecuteAsync([.. args, "--json"], output, token);
        File.WriteAllText(game.FilePath("command.json"), output.ToString());
        Assert.True(code == 0, output.ToString());
        var result = JsonNode.Parse(output.ToString())!;
        var details = result["details"]!;
        Assert.Equal("GoalSatisfied", result["code"]!.GetValue<string>());
        Assert.Equal("Completed", details["preparation"]!["code"]!.GetValue<string>());
        Assert.False(details["currentRestorable"]!.GetValue<bool>());
        Assert.Equal(1, details["actions"]!.GetValue<int>());
        Assert.Equal(1, details["recordedActions"]!.GetValue<int>());
        var saved = details["artifactDirectory"]!.GetValue<string>();
        var recorded = Assert.Single(GuaRecordingFile.Load(Assert.Single(Directory.GetFiles(saved, "recording.json", SearchOption.AllDirectories))).Steps);
        Assert.Equal("purchase", recorded.Target!.Id);
        var observed = GuaTraceReader.Read(Path.GetDirectoryName(Assert.Single(Directory.GetFiles(saved, "manifest.json", SearchOption.AllDirectories)))!);
        Assert.Empty(observed.Issues);
        var order = observed.Events.Select(e => e.Type).ToList();
        Assert.True(order.LastIndexOf("runner.setup-click") < order.IndexOf("runner.ui-click"));
        foreach (var (field, id, type) in new[] { ("setupClick", "load", "runner.setup-click"), ("click", "purchase", "runner.ui-click") })
        {
            var receipt = details[field]!;
            Assert.Equal(details["runId"]!.GetValue<string>(), receipt["runId"]!.GetValue<string>());
            Assert.Equal(id, receipt["selector"]!["id"]!["value"]!.GetValue<string>());
            Assert.Equal(id, receipt["nodeId"]!.GetValue<string>());
            Assert.Equal("HostCompleted", receipt["stage"]!.GetValue<string>());
            var trace = observed.Events.Where(e => e.Type == type).Select(e => e.Data).ToArray();
            Assert.Equal(["Enqueued", "HostCompleted"], trace.Select(e => e.GetProperty("Stage").GetString()));
            Assert.All(trace, e => Assert.Equal(receipt["actionExecutionId"]!.GetValue<string>(), e.GetProperty("ActionExecutionId").GetString()));
        }
        Assert.NotEqual(details["setupClick"]!["actionExecutionId"]!.GetValue<string>(), details["click"]!["actionExecutionId"]!.GetValue<string>());
        VerifyStart(game, details["setupClick"]!["requestId"]!.GetValue<ulong>(), recorded.RequestId);
        game.AssertPrivateDataAbsent(saved);
        await VerifyPreparedExploreAndReplay(suite, scenarioFile, token);

        var attached = new FixtureCase(suite, "load-shop", "attach");
        var key = RandomNumberGenerator.GetHexString(64, lowercase: true);
        using var process = await attached.StartExternalAsync(token, key);
        try
        {
            var environment = CheckpointEnvironment(scenario, attached);
            attached.Write("environment.json", environment);
            var validation = StaticPathAuthority.Validator([suite]);
            var env = Assert.IsType<EnvironmentDocument>((await validation.ValidateFileAsync(attached.FilePath("environment.json"), token)).Document);
            var document = Assert.IsType<ScenarioDocument>((await validation.ValidateFileAsync(scenarioFile, token)).Document);
            var approval = ApprovedUiSetup.Resolve(document, env, new()
            {
                ["--network-profile"] = ["configured"], ["--attach-setup-click"] = ["shop-checkpoint=load"]
            })!;
            var profile = new RuntimeNetworkProfile(Guid.NewGuid(), attached.Endpoint, true, env.BuildId);
            var network = new GuaNetworkBridgeEndpoint(profile.Endpoint.AbsoluteUri, key);
            var clock = new FixtureClock();
            var trace = new FixtureTrace();
            var success = PreparedCondition.Create(document.Goal.Success!, new(100, 1024));
            var start = PreparedCondition.Create(document.Setup!, new(100, 1024));
            var limit = TimeSpan.FromSeconds(5);
            var connector = new RuntimeRunConnector(uri => new(uri, env.BuildId, env.Profile, clock, success, null,
                1000, 1048576, limit, () => Assert.False(process.HasExited), (_, _) => { }, true, start, false, network, profile));
            var launcher = new SystemProcessLauncher();
            var prepare = new HostPreparation(new(HostMode.Attach, PlayMode.Replay, profile.Endpoint, env.BuildId, "2", env.Profile,
                "real", ["observe_v1", "guarded_dispatch_v1"], true, true, null, limit, TimeSpan.FromMilliseconds(25), 10, limit)
                { RequiredFixtureId = approval.FixtureId, AttachedDeviceId = profile.Device }, clock, launcher, connector, trace);
            var run = new RunSession(new(limit, limit, limit, limit, limit, limit, 1, 1, 1, 100), clock, clock, success);
            var cleanup = new OwnedCleanup();
            cleanup.Register(CleanupStage.InputRelease, connector.Pending.ReleaseAsync);
            GuardedUiReceipt? load = null, purchase = null;
            PreparedHost? prepared = null;
            var outcome = await RunExecutor.ExecuteAsync(run, clock, cleanup,
                async (session, owned, ct) => (prepared = await prepare.PrepareAsync(session, owned, approval.Bind(r => load = r), null, ct)).Boundary,
                (session, _) => SingleUiDriver.ExecuteAsync(session, clock, connector.Connection!, prepared!.Feed, "purchase", r => purchase = r,
                    () => Assert.False(process.HasExited), token), token);
            attached.Write("start.json", new { trace.Events, outcome.Primary, outcome.PostProcessingComplete, load, purchase, process.Id, process.HasExited });
            Assert.Equal(ResultStatus.Passed, outcome.Primary.Status);
            Assert.True(outcome.PostProcessingComplete);
            Assert.True(load!.Succeeded);
            Assert.True(purchase!.Succeeded);
            Assert.Null(launcher.Process);
            Assert.False(process.HasExited);
            VerifyStart(attached, load.RequestId!.Value, purchase.RequestId!.Value);
            using var survivor = new GuaWebSocketContext(network, limit);
            Assert.True(survivor.GetContextStatus().IsClean);
            Assert.Equal(load.SessionEpoch, survivor.GetContextStatus().SessionEpoch);
            Assert.DoesNotContain(key, File.ReadAllText(attached.FilePath("start.json")));
        }
        finally { FixtureCase.Stop(process); }
    }

    private static async Task VerifyPreparedExploreAndReplay(string suite, string scenario, CancellationToken token)
    {
        var explore = new FixtureCase(suite, "load-shop", "explore");
        var explored = (await Execute(explore, scenario, null, null, token))["details"]!;
        Assert.Equal(1, explored["plannerRequests"]!.GetValue<int>());
        Assert.Equal(1, explored["recordedActions"]!.GetValue<int>());
        var managed = Path.Combine(suite, "plans");
        using var created = new StringWriter();
        var source = explore.FilePath(explore.RunId);
        int exit = await CliApplication.ExecuteAsync(["plan", "create", "--json", "--managed-root", managed,
            "--scenario", scenario, "--from-run", source, "--allow-root", suite, "--timing", "conditionSynchronized"], created, token);
        Assert.True(exit == 0, created.ToString());
        var plan = JsonNode.Parse(created.ToString())!["details"]!["plan"]!.GetValue<string>();
        var replay = new FixtureCase(suite, "load-shop", "replay");
        var played = (await Execute(replay, scenario, plan, managed, token, allowCandidate: true))["details"]!;
        Assert.True(played["progress"]!["planCompleted"]!.GetValue<bool>());
        Assert.Equal(1, played["progress"]!["dispatchedSteps"]!.GetValue<int>());
        Assert.Equal("Saved", played["trialState"]!.GetValue<string>());
        Assert.NotEqual(explore.RunId, replay.RunId);
        foreach (var (game, details) in new[] { (explore, explored), (replay, played) })
        {
            Assert.Equal("load", details["setupClick"]!["nodeId"]!.GetValue<string>());
            Assert.Equal("purchase", details["click"]!["nodeId"]!.GetValue<string>());
            Assert.Equal(game.RunId, details["click"]!["runId"]!.GetValue<string>());
            Assert.Equal(game.RunId, details["setupClick"]!["runId"]!.GetValue<string>());
            VerifyStart(game, details["setupClick"]!["requestId"]!.GetValue<ulong>(), details["click"]!["requestId"]!.GetValue<ulong>());
        }
    }

    private static List<string> Launch(FixtureCase game, string command, string scenarioFile)
    {
        List<string> args = ["run", "--mode", command, "--scenario", scenarioFile, "--environment", game.FilePath("environment.json"),
            "--allow-root", FixtureCase.Repository, "--allow-root", Path.GetDirectoryName(game.Executable)!,
            "--executable", game.Executable, "--executable-sha256", game.ImageHash, "--working-directory", FixtureCase.Repository,
            "--output-root", game.DirectoryPath, "--child-env", "FACTORY_SAVE_DIR=" + game.DirectoryPath];
        foreach (var arg in game.Arguments) args.AddRange(["--argument", arg]);
        return args;
    }

    private static void VerifyStart(FixtureCase game, ulong loadRequest, ulong purchaseRequest)
    {
        var facts = game.Facts();
        var expected = Definition(game)["expected"]!;
        var kinds = facts.Select(f => f["kind"]!.GetValue<string>()).ToList();
        Assert.Equal(expected["loads"]!.GetValue<int>(), kinds.Count(k => k == "load"));
        Assert.Equal(expected["requests"]!.GetValue<int>(), kinds.Count(k => k == "request"));
        Assert.Equal(expected["transactions"]!.GetValue<int>(), kinds.Count(k => k == "transaction"));
        Assert.Equal(loadRequest, facts[kinds.IndexOf("load")]["data"]!["RequestId"]!.GetValue<ulong>());
        Assert.Equal(purchaseRequest, facts[kinds.IndexOf("request")]["data"]!["RequestId"]!.GetValue<ulong>());
        Assert.True(kinds.IndexOf("load") < kinds.IndexOf("loaded") && kinds.IndexOf("loaded") < kinds.IndexOf("request"));
        Assert.Equal(0, facts[kinds.IndexOf("loaded")]["data"]!["purchases"]!.GetValue<int>());
        Assert.Equal(1, facts[kinds.IndexOf("transaction")]["data"]!["purchases"]!.GetValue<int>());
        game.VerifySeals();
    }
}
