using System.Diagnostics;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Planning;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

[Collection("Preparation owner timing")]
public sealed partial class FixtureIntegrationTests
{
    private sealed class WindowsFixtureAttribute : FactAttribute
    {
        public WindowsFixtureAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Requires the Windows process-ownership runtime";
        }
    }

    [WindowsFixture]
    public async Task Planner_rechecks_the_purchase_and_never_resends_after_consumption()
    {
        var suite = FixtureCase.NewSuite();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var scenario = Contract("scenario");
        var success = scenario["goal"]!["success"]!;
        success["read"]!["target"]!["selector"] = new JsonObject { ["id"] = new JsonObject { ["value"] = "purchase" } };
        scenario["checkpoints"] = new JsonArray(new JsonObject
        {
            ["id"] = "paid", ["name"] = "Private paid marker", ["condition"] = success.DeepClone(), ["useForStagnation"] = true
        });
        var scenarioFile = Path.Combine(suite, "scenario.json");
        await File.WriteAllTextAsync(scenarioFile, scenario.ToJsonString(), deadline.Token);
        var examples = Path.Combine(FixtureCase.Repository, "docs", "examples");
        var script = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(examples, "shop-planner.json"), deadline.Token))!;
        var policy = Path.Combine(examples, "shop-explore-policy.json");
        var decisions = script["decisions"]!.AsArray();
        Assert.Equal(3, decisions.Count);
        // Exercise the published observe, wait and click proposals with two
        // unsent refusals, recovery and a suffix which must never be consumed.
        var invalid = PlayerUiExplore.ClickDecision("purchase");
        invalid["action"]!["confirmed"] = true;
        decisions.Insert(0, invalid);
        decisions.Insert(1, new JsonObject { ["kind"] = "wait", ["condition"] = success.DeepClone(), ["timeoutMilliseconds"] = 3000 });
        decisions.Insert(4, new JsonObject { ["kind"] = "finish", ["report"] = "stuck" });
        decisions.Add(PlayerUiExplore.ClickDecision("purchase"));
        foreach (var id in new[] { "shop-normal", "shop-response-lost", "shop-rejected" })
        {
            var run = new FixtureCase(suite, id, "planner-" + id);
            run.Write("proposals.json", script);
            File.Copy(policy, Path.Combine(run.DirectoryPath, "policy.json"));
            var command = await Execute(run, scenarioFile, null, null, deadline.Token, plannerScript: true);
            var details = command["details"]!;
            Assert.Equal(id switch
            {
                "shop-normal" => "GoalSatisfied", "shop-response-lost" => "ActionUnconfirmed", _ => "ActionFailed"
            }, command["code"]!.GetValue<string>());
            Assert.Equal(6, details["plannerRequests"]!.GetValue<int>());
            Assert.Equal(1, details["actions"]!.GetValue<int>());
            Assert.Equal(1, details["exploration"]!["recoveryDecisions"]!.GetValue<int>());
            var feedback = details["exploration"]!["feedback"]!.AsArray().Select(f => f!["code"]!.GetValue<string>()).ToArray();
            Assert.Equal(["OutputInvalid", "PermissionDenied", "Approved", "Confirmed", "Approved", "Confirmed",
                "Approved", "Confirmed", "Approved", id == "shop-response-lost" ? "SentUnconfirmed" : "Confirmed"], feedback);
            var facts = run.Facts();
            var request = Assert.Single(facts, f => f["kind"]!.GetValue<string>() == "request");
            Assert.Equal(details["click"]!["requestId"]!.GetValue<ulong>(), request["data"]!["RequestId"]!.GetValue<ulong>());
            Assert.Equal(id == "shop-rejected" ? 0 : 1, facts.Count(f => f["kind"]!.GetValue<string>() == "transaction"));
            Assert.Equal(id == "shop-response-lost" ? 0 : 1, facts.Count(f => f["kind"]!.GetValue<string>() == "response"));
            Assert.Equal(id == "shop-normal" ? 0 : 1, facts.Count(f => f["kind"]!.GetValue<string>() == "fault"));
            Assert.DoesNotContain("Private paid marker", details["exploration"]!.ToJsonString());
        }
    }

    [WindowsFixture]
    public async Task Purchase_replays_the_explored_goal_and_never_retries_a_lost_response()
    {
        var suite = FixtureCase.NewSuite();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        var ownership = await AttachedOwner(suite, token);
        var explore = new FixtureCase(suite, "shop-normal", "explore");
        Assert.Equal(ownership.Variant, explore.Variant);
        var scenario = Contract("scenario");
        var ready = scenario["goal"]!["success"]!;
        var read = ready["read"]!;
        read["target"]!["selector"] = new JsonObject { ["id"] = new JsonObject { ["value"] = "purchase" } };
        var disabled = ready.DeepClone();
        disabled["read"]!["field"] = "enabled";
        disabled["expected"]!["value"] = false;
        scenario["goal"]!["failure"] = disabled;
        var scenarioFile = Path.Combine(suite, "scenario.json");
        await File.WriteAllTextAsync(scenarioFile, scenario.ToJsonString(), token);
        var explored = await Execute(explore, scenarioFile, null, null, token);
        Assert.Equal("GoalSatisfied", explored["code"]!.GetValue<string>());
        Assert.Equal(1, explored["details"]!["plannerRequests"]!.GetValue<int>());
        var recording = Assert.Single(Directory.GetFiles(explore.FilePath(explore.RunId), "recording.json", SearchOption.AllDirectories));
        var managed = Path.Combine(suite, "plans");
        using var created = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["plan", "create", "--json", "--managed-root", managed,
            "--scenario", scenarioFile, "--from-run", explore.FilePath(explore.RunId), "--allow-root", suite,
            "--timing", "conditionSynchronized"], created, token));
        var plan = JsonNode.Parse(created.ToString())!["details"]!["plan"]!.GetValue<string>();
        var manager = new PlanManager(managed, new PersistenceRedactor([], ["password", "token", "authorization", "secretValue"]));
        var model = JsonNode.Parse(File.ReadAllBytes(plan))!;
        Assert.Equal("afterPlan", model["completion"]!.GetValue<string>());
        Assert.Empty(model["checkpoints"]!.AsArray());
        // Use the test author's purchase expectation, independent of the recorded transaction.
        var unpurchased = ready.DeepClone();
        unpurchased["expected"]!["value"] = false;
        model["initial"] = unpurchased.DeepClone();
        model["checkpoints"] = new JsonArray(
            new JsonObject { ["beforeStep"] = 0, ["condition"] = unpurchased, ["timeoutMilliseconds"] = 3000 },
            new JsonObject { ["beforeStep"] = 1, ["condition"] = ready.DeepClone(), ["timeoutMilliseconds"] = 3000 });
        await File.WriteAllTextAsync(plan, model.ToJsonString(), token);
        var trial = new FixtureCase(suite, "shop-normal", "trial");
        var proof = (await Execute(trial, scenarioFile, plan, managed, token, allowCandidate: true))["details"]!;
        Assert.Equal("Saved", proof["trialState"]!.GetValue<string>());
        Assert.False(proof["acceptedAtStart"]!.GetValue<bool>());
        Assert.True(proof["progress"]!["planCompleted"]!.GetValue<bool>());
        Assert.Equal(2, proof["progress"]!["completedCheckpoints"]!.GetValue<int>());
        Assert.False(await manager.IsAcceptedAsync(plan, token));
        await VerifyOriginals(trial, ownership, token);
        using var review = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["plan", "review", "--json", "--managed-root", managed,
            "--plan", plan, "--trial", proof["trialId"]!.GetValue<string>()], review, token));
        var checkedPlan = JsonNode.Parse(review.ToString())!["details"]!;
        Assert.True(checkedPlan["readyForApproval"]!.GetValue<bool>());
        Assert.Equal(FixtureCase.Hash(plan), checkedPlan["planSha256"]!.GetValue<string>());
        Assert.Equal(trial.RunId, checkedPlan["trial"]!["runId"]!.GetValue<string>());
        Assert.Equal(2, checkedPlan["trial"]!["progress"]!["completedCheckpoints"]!.GetValue<int>());
        using var accepted = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", managed,
            "--plan", plan, "--trial", proof["trialId"]!.GetValue<string>(), "--approve", "--approve-expectations"], accepted, token));
        Assert.True(await manager.IsAcceptedAsync(plan, token));
        Assert.Equal(trial.RunId, (await manager.ReviewAsync(plan, token: token)).AcceptedRunId);
        foreach (var id in new[] { "shop-normal", "shop-response-lost", "shop-rejected" })
        {
            var run = new FixtureCase(suite, id);
            var command = await Execute(run, scenarioFile, plan, managed, token);
            var details = command["details"]!;
            Assert.True(details["acceptedAtStart"]!.GetValue<bool>());
            Assert.NotEqual(trial.RunId, run.RunId);
            Assert.Equal(id == "shop-normal" ? 2 : 1, details["progress"]!["completedCheckpoints"]!.GetValue<int>());
            if (id != "shop-normal") Assert.Equal("NotEligible", details["trialState"]!.GetValue<string>());
            Assert.Equal(FixtureCase.Hash(scenarioFile), details["scenarioSha256"]!.GetValue<string>());
            Assert.Equal(FixtureCase.Hash(recording), details["recordingSha256"]!.GetValue<string>());
            Assert.Equal(FixtureCase.Hash(plan), details["planSha256"]!.GetValue<string>());
            Assert.Equal(1, details["progress"]!["dispatchedSteps"]!.GetValue<int>());
            var facts = run.Facts();
            var request = Assert.Single(facts, e => e["kind"]!.GetValue<string>() == "request");
            Assert.Equal(details["click"]!["requestId"]!.GetValue<ulong>(), request["data"]!["RequestId"]!.GetValue<ulong>());
            Assert.Equal(id == "shop-rejected" ? 0 : 1, facts.Count(f => f["kind"]!.GetValue<string>() == "transaction"));
            Assert.Equal(id == "shop-response-lost" ? 0 : 1, facts.Count(f => f["kind"]!.GetValue<string>() == "response"));
            Assert.Equal(id == "shop-normal" ? 0 : 1, facts.Count(f => f["kind"]!.GetValue<string>() == "fault"));
            if (id == "shop-response-lost")
            {
                Assert.Equal("ActionUnconfirmed", command["code"]!.GetValue<string>());
                Assert.Equal("TimedOut", details["click"]!["status"]!.GetValue<string>());
                Assert.Equal("Enqueued", details["click"]!["stage"]!.GetValue<string>());
                Assert.Null(details["click"]!["succeeded"]);
                var trace = GuaTraceReader.Read(Path.GetDirectoryName(Assert.Single(
                    Directory.GetFiles(run.FilePath(run.RunId), "manifest.json", SearchOption.AllDirectories)))!);
                var end = Assert.Single(trace.Events, e => e.Type == "runner.action-unconfirmed").Data;
                Assert.Equal("TimedOut", end.GetProperty("Status").GetString());
                Assert.Equal(details["click"]!["actionExecutionId"]!.GetValue<string>(), end.GetProperty("ActionExecutionId").GetString());
                var primary = JsonNode.Parse(File.ReadAllBytes(run.FilePath(Path.Combine(run.RunId, "primary.json"))))!;
                Assert.Contains(primary["events"]!.AsArray(), e => e!["reason"]!.GetValue<string>() == "WaitExpired");
                Assert.False(details["progress"]!["planCompleted"]!.GetValue<bool>());
                Assert.Equal(0, details["progress"]!["completedSteps"]!.GetValue<int>());
            }
            else Assert.Equal(id == "shop-normal" ? "GoalSatisfied" : "ActionFailed", command["code"]!.GetValue<string>());
            await VerifyOriginals(run, ownership, token);
        }
    }

    private static async Task VerifyOriginals(FixtureCase run, FixtureCase ownership, CancellationToken token)
    {
        var start = new ProcessStartInfo("node")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            WorkingDirectory = FixtureCase.Repository,
            ArgumentList = { "tools/verify-fixture-run.mjs", run.DirectoryPath, run.CatalogHash, run.ConfigHash, ownership.ConfigHash }
        };
        using var external = Process.Start(start)!;
        try
        {
            var output = await external.StandardOutput.ReadToEndAsync(token);
            await external.WaitForExitAsync(token);
            Assert.True(external.ExitCode == 0, $"{run.DirectoryPath} {output}");
            var report = JsonNode.Parse(File.ReadAllBytes(run.FilePath("oracle.json")))!;
            Assert.True(report["verified"]!.GetValue<bool>());
            Assert.False(report["productEndToEndAcceptance"]!.GetValue<bool>());
            Assert.Equal(run.Variant, report["evidenceTier"]!.GetValue<string>());
            Assert.Equal(run.ConfigHash, report["originalSha256"]!["run-config.json"]!.GetValue<string>());
        }
        finally { if (!external.HasExited) FixtureCase.Stop(external); }
    }

    private static JsonObject Contract(string name) =>
        JsonNode.Parse(File.ReadAllBytes(Path.Combine(FixtureCase.Repository, "fixtures/contracts", name + ".json")))!.AsObject();

    private static async Task<JsonObject> Execute(FixtureCase run, string scenario, string? plan, string? managed, CancellationToken token,
        bool allowCandidate = false, bool plannerScript = false)
    {
        var environment = Contract("environment");
        environment["connection"] = new JsonObject { ["endpoint"] = run.Endpoint };
        environment["buildId"] = "sha256-" + run.ImageHash;
        var limits = environment["limits"]!;
        // At 25 ms per observation, a single 3 s lost response can exhaust the
        // default 100 retained steps. Pin enough space for the whole attempt.
        var pinned = JsonNode.Parse(File.ReadAllBytes(run.FilePath("cases.json")))!["shopLimits"]!;
        foreach (var name in new[] { "prepareTimeoutMilliseconds", "cleanupTimeoutMilliseconds",
            "waitTimeoutMilliseconds", "maxSegmentMilliseconds", "traceRecentSteps" })
            limits[name] = pinned[name]!.GetValue<int>();
        environment["permissions"]!["actionIds"] = new JsonArray("click");
        var check = JsonNode.Parse(File.ReadAllBytes(scenario))!["goal"]!["success"]!["read"]!.DeepClone();
        environment["permissions"]!["reads"] = new JsonArray([check, .. PlayerUiExplore.PublicReads("purchase")]);
        if (run.Id == "load-shop") environment["fixture"] = new JsonObject { ["fixtureId"] = "shop-checkpoint" };
        environment["trace"]!["savePolicy"] = "always";
        environment["trace"]!["captureMode"] = "streaming";
        run.Write("environment.json", environment);
        var args = new List<string> { plan is null ? "scripted-explore-run" : "replay-run",
            "--allow-root", FixtureCase.Repository, "--allow-root", Path.GetDirectoryName(run.Executable)!,
            "--environment", run.FilePath("environment.json"), "--executable", run.Executable,
            "--executable-sha256", run.ImageHash, "--working-directory", FixtureCase.Repository, "--output-root", run.DirectoryPath,
            "--child-env", "FACTORY_SAVE_DIR=" + run.DirectoryPath };
        args.AddRange(plan is null ? ["--scenario", scenario, "--target-id", "purchase"]
            : ["--plan", plan, "--managed-root", managed!]);
        if (plannerScript)
        {
            args[0] = "explore";
            args.AddRange(["--planner-script", run.FilePath("proposals.json"), "--explore-policy", run.FilePath("policy.json")]);
        }
        if (allowCandidate) args.Add("--allow-candidate");
        if (run.Id == "load-shop") args.AddRange(["--setup-click", "shop-checkpoint=load"]);
        foreach (string argument in run.Arguments) args.AddRange(["--argument", argument]);
        using var output = new StringWriter();
        // Same trusted preallocated Run ID path as QA. No blocking I/O in admission.
        int exit = plan is null
            ? await ObservationRunCommand.ExecuteAsync(args.ToArray(), output, TextWriter.Null, true, token, scriptedExplore: true, attemptRunId: run.RunId)
            : await ReplayRunCommand.ExecuteAsync(args.ToArray(), output, TextWriter.Null, true, token, attemptRunId: run.RunId);
        await File.WriteAllTextAsync(run.FilePath("command.json"), output.ToString(), token);
        var command = JsonNode.Parse(output.ToString())!.AsObject();
        Assert.True(exit == (run.Id is "shop-normal" or "load-shop" ? 0 : 1), $"{run.DirectoryPath} exit {exit} code {command["code"]}");
        var details = command["details"]!;
        Assert.Equal(run.RunId, details["runId"]!.GetValue<string>());
        Assert.True(details["postProcessingComplete"]!.GetValue<bool>(), run.DirectoryPath);
        var processId = details["ownedProcessId"]!.GetValue<int>();
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(processId));
        var saved = run.FilePath(run.RunId);
        Assert.Equal(ResultReadState.Verified, (await RunArtifactReader.ReadResultAsync(saved,
            new(8 * 1024 * 1024, 8 * 1024 * 1024, 10000, 65536))).State);
        var traceDirectory = Path.GetDirectoryName(Assert.Single(Directory.GetFiles(saved, "manifest.json", SearchOption.AllDirectories)))!;
        var trace = GuaTraceReader.Read(traceDirectory);
        Assert.True(trace.Manifest.Finalized);
        Assert.Empty(trace.Issues);
        run.VerifySeals();
        run.AssertPrivateDataAbsent(saved);
        return command;
    }
}
