using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class ObservationRuntimeTests
{
    [Fact]
    public async Task PlannerWaitReachesTheRequestedBoundaryAndRemainsCancellable()
    {
        var clock = new ObservationRunCommand.Clock();
        // Include the packaged script's wait and a remainder that a single millisecond timer truncates.
        foreach (var duration in new[] { TimeSpan.FromMilliseconds(60), TimeSpan.FromTicks(9_999) })
        {
            var start = clock.Elapsed;
            await clock.DelayAsync(duration, CancellationToken.None);
            var elapsed = clock.Elapsed - start;
            Assert.True(elapsed >= duration, $"Wait returned after {elapsed.Ticks} ticks, expected at least {duration.Ticks}.");
        }
        using var caller = new CancellationTokenSource();
        var waiting = clock.DelayAsync(TimeSpan.FromMinutes(1), caller.Token).AsTask();
        caller.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => waiting.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.True(clock.DelayAsync(TimeSpan.Zero, caller.Token).IsCanceled);
        Assert.True(clock.DelayAsync(TimeSpan.FromTicks(1), caller.Token).IsCanceled);
    }

    [Fact]
    public async Task PlannerDigestsRedactBeforeHashingWithoutRaisingWriterLimits()
    {
        var fixtures = Path.Combine(Repository, "fixtures", "contracts");
        var validator = StaticPathAuthority.Validator([fixtures]);
        var scenario = Assert.IsType<ScenarioDocument>((await validator.ValidateFileAsync(Path.Combine(fixtures, "scenario.json"))).Document);
        var environment = Assert.IsType<EnvironmentDocument>((await validator.ValidateFileAsync(Path.Combine(fixtures, "environment.json"))).Document);
        scenario = scenario with { Goal = scenario.Goal with { Success = null } };
        environment = environment with { Connection = environment.Connection with { Credential = null } };
        var redactor = new PersistenceRedactor(["hidden-one", "hidden-two"], ["password"]);
        var writer = new ArtifactLimits(65536, 524288, 1000, 16384);
        string Digest(string secret, string password, string report)
        {
            JsonNode nested = new JsonObject { ["password"] = password, ["note"] = secret };
            for (int i = 0; i < 60; ++i) nested = new JsonArray(nested);
            var proposal = new JsonObject { ["kind"] = "finish", ["report"] = report, ["untrusted"] = nested };
            var program = new ScriptedExploreOptions(new(1, [proposal]), new(1), scenario, environment, new(), new(100, 1024));
            var configuration = new JsonObject();
            program.Describe(configuration, redactor);
            Assert.DoesNotContain(secret, configuration.ToJsonString());
            Assert.DoesNotContain(password, configuration.ToJsonString());
            Assert.Throws<ArtifactLimitException>(() => redactor.RedactDocument(
                System.Text.Json.JsonSerializer.SerializeToElement(proposal), writer));
            return configuration["plannerScriptSha256"]!.GetValue<string>();
        }
        var digest = Digest("hidden-one", "masked-one", "goalClaimed");
        Assert.Equal(digest, Digest("hidden-two", "masked-two", "goalClaimed"));
        Assert.NotEqual(digest, Digest("hidden-one", "masked-one", "stuck"));
    }

    [Fact]
    public async Task PlannerPolicyBindsPublicConditionsAndPrivateMetricsBeforeLaunch()
    {
        var fixtures = Path.Combine(Repository, "fixtures", "contracts");
        var validator = StaticPathAuthority.Validator([fixtures]);
        var scenario = Assert.IsType<ScenarioDocument>((await validator.ValidateFileAsync(Path.Combine(fixtures, "scenario.json"))).Document);
        var environment = Assert.IsType<EnvironmentDocument>((await validator.ValidateFileAsync(Path.Combine(fixtures, "environment.json"))).Document);
        var visible = PlayerUiExplore.PublicReads("start")[0];
        var width = visible.DeepClone().AsObject();
        width["field"] = "bounds.w"; width["valueType"]!["type"] = "number";
        var wait = scenario.Goal.Success!.DeepClone().AsObject(); wait["read"] = visible.DeepClone();
        scenario = scenario with { Goal = scenario.Goal with { Success = null } };
        environment = environment with { Connection = environment.Connection with { Credential = null },
            Permissions = new([], false, [visible, width]) };
        var scriptPath = Path.Combine(root, "script.json"); var policyPath = Path.Combine(root, "policy.json");
        File.WriteAllText(scriptPath, """{"schemaVersion":1,"decisions":[{"kind":"finish","report":"stuck"}]}""");
        var policy = new JsonObject
        {
            ["schemaVersion"] = 1, ["publicReads"] = new JsonArray(visible.DeepClone()), ["publicWaitConditions"] = new JsonArray(wait.DeepClone()),
            ["metrics"] = new JsonArray(new JsonObject { ["id"] = "width", ["read"] = width.DeepClone(), ["direction"] = "maximize", ["minImprovement"] = 1 })
        };
        async Task<ScriptedExploreOptions> Load()
        {
            File.WriteAllText(policyPath, policy.ToJsonString());
            return await ScriptedExploreOptions.LoadAsync(scenario, environment,
                new() { ["--planner-script"] = [scriptPath], ["--explore-policy"] = [policyPath] }, [root], new(100, 1024), default);
        }
        var options = await Load();
        Assert.True(JsonNode.DeepEquals(wait, Assert.Single(options.Waits)));
        Assert.True(JsonNode.DeepEquals(visible, Assert.Single(options.Reads)));
        Assert.Equal("width", Assert.Single(options.Progress.Metrics).Id);
        policy["publicReads"] = new JsonArray();
        Assert.Equal(ScriptedExploreOptions.Refusal, (await Assert.ThrowsAsync<InvalidDataException>(Load)).Message);
        policy["publicReads"] = new JsonArray(visible.DeepClone(), width.DeepClone());
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        var alias = width.DeepClone().AsObject();
        alias["target"]!["selector"]!["id"]!["match"] = "exact";
        environment = environment with { Permissions = new([], false, [visible, width, alias]) };
        policy["publicReads"] = new JsonArray(visible.DeepClone(), alias.DeepClone());
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        policy["publicReads"] = new JsonArray(visible.DeepClone());
        policy["situationReads"] = new JsonArray(width.DeepClone());
        Assert.Single((await Load()).Progress.Metrics);
        environment = environment with { Limits = environment.Limits with { StagnationRepeatLimit = 1001 } };
        await Assert.ThrowsAsync<InvalidDataException>(Load);
        policy.Remove("situationReads");
        environment = environment with { Limits = environment.Limits with { MaxObservationBytes = 1048577 } };
        Assert.Equal(ScriptedExploreOptions.Refusal, (await Assert.ThrowsAsync<InvalidDataException>(Load)).Message);
    }

    [Theory]
    [InlineData("turns", 0, 1)]
    [InlineData("input", 0, 3)]
    [InlineData("lost", 1, 1)]
    [InlineData("repeat", 1, 2)]
    [InlineData("metric", 1, 1)]
    [InlineData("zero-scope", 5, 0)]
    [InlineData("long-script", 5, 0)]
    [InlineData("long-invalid", 0, 1)]
    [InlineData("private-wait", 2, 0)]
    [InlineData("unauthorized", 2, 0)]
    [InlineData("cli-denied", 2, 0)]
    [InlineData("cli-budget", 1, 1)]
    [InlineData("duplicate", 2, 0)]
    public async Task PlannerScriptRunsOnlyApprovedTurnsOnTheGuardedPlayerHost(string mode, int expectedExit, int expectedConsumed)
    {
        if (!OperatingSystem.IsWindows())
        {
            using var unsupported = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["explore", "--planner-script", "script.json", "--json"], unsupported));
            Assert.Contains("WindowsRuntimeRequired", unsupported.ToString());
            return;
        }
        // Match the real-process observation fixture. This test checks proposal handling
        // and a fully saved Run. Controlled clocks cover a late primary and exit 11.
        var args = await Inputs("success", Port(), cleanupMilliseconds: 8000);
        args[0] = "explore";
        args[^3] = mode switch
        {
            "lost" => "scripted-ui-click-host-no-result",
            "metric" or "repeat" or "cli-budget" => "scripted-ui-click-host-no-goal",
            "input" => "scripted-explore-inputs",
            _ => "scripted-ui-click-host"
        };
        string FileAt(string name) => Path.Combine(root, name + ".json");
        var scenario = JsonNode.Parse(File.ReadAllText(FileAt("scenario")))!;
        var environment = JsonNode.Parse(File.ReadAllText(FileAt("environment")))!;
        var limits = environment["limits"]!;
        environment["profile"] = "Player";
        scenario["constraints"]!["maxDurationMilliseconds"] = 30000;
        limits["waitTimeoutMilliseconds"] = 5000;
        limits["maxSegmentMilliseconds"] = 5000;
        limits["stagnationActionLimit"] = mode == "metric" ? 1 : 9;
        limits["stagnationRepeatLimit"] = 2;
        limits["recoveryDecisionLimit"] = mode is "repeat" or "metric" ? 1 : 3;
        var goal = scenario["goal"]!["success"]!;
        goal["read"]!["target"]!["selector"]!["id"]!["value"] = "start";
        goal["expected"]!["value"] = true;
        var visible = goal.DeepClone();
        visible["read"]!["field"] = "visible";
        var width = goal["read"]!.DeepClone();
        width["field"] = "bounds.w"; width["valueType"]!["type"] = "number";
        var reads = new JsonArray(goal["read"]!.DeepClone(), width.DeepClone());
        foreach (var read in PlayerUiExplore.PublicReads("start")) reads.Add(read);
        environment["permissions"]!["reads"] = reads;
        environment["permissions"]!["actionIds"] = mode switch
        {
            "unauthorized" => new JsonArray(),
            "input" => new JsonArray("click", "move", "press_physical_key"),
            _ => new JsonArray("click")
        };
        environment["permissions"]!["rawInput"] = mode == "input";
        var policy = new JsonObject { ["schemaVersion"] = 1 };
        var proposals = new JsonArray();
        JsonObject Click() => PlayerUiExplore.ClickDecision("start");
        JsonObject Wait(JsonNode condition) => new()
            { ["kind"] = "wait", ["condition"] = condition.DeepClone(), ["timeoutMilliseconds"] = 5000 };
        if (mode == "turns")
        {
            policy["publicWaitConditions"] = new JsonArray(visible.DeepClone());
            var forbidden = Click(); forbidden["confirmed"] = true;
            proposals.Add(forbidden);
            proposals.Add(Wait(goal));
            proposals.Add(new JsonObject { ["kind"] = "observe", ["reads"] = new JsonArray(visible["read"]!.DeepClone()) });
            proposals.Add(Wait(visible));
            proposals.Add(new JsonObject { ["kind"] = "wait", ["durationMilliseconds"] = 60 });
            proposals.Add(new JsonObject { ["kind"] = "finish", ["report"] = "stuck" });
            proposals.Add(Click());
        }
        else if (mode == "input")
        {
            proposals.Add(JsonNode.Parse("""
                {"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":100,
                "maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,
                "inputs":[{"offsetMilliseconds":0,"kind":1,"operation":1,"target":"move"}]}}
                """));
            proposals.Add(JsonNode.Parse("""{"kind":"execute","mode":"single","action":{"kind":"semantic","actionId":"move","operation":"press"}}"""));
            proposals.Add(JsonNode.Parse("""{"kind":"execute","mode":"single","action":{"kind":"raw","input":{"offsetMilliseconds":0,"kind":2,"operation":1,"target":"KeyJ"}}}"""));
            proposals.Add(Click());
        }
        else if (mode == "long-script")
        {
            limits["traceMaxEvents"] = 1000;
            scenario["goal"]!.AsObject().Remove("success");
            for (var i = 0; i < 1000; i++)
                proposals.Add(new JsonObject { ["kind"] = "finish", ["report"] = "goalClaimed" });
        }
        else if (mode == "long-invalid")
        {
            var invalid = Click();
            invalid["memo"] = new string('x', 65537);
            proposals.Add(invalid);
            proposals.Add(Click());
        }
        else if (mode == "zero-scope")
        {
            scenario["goal"]!.AsObject().Remove("success");
            proposals.Add(Click());
            proposals.Add(new JsonObject { ["kind"] = "finish", ["report"] = "goalClaimed" });
        }
        else
        {
            if (mode == "private-wait") policy["publicWaitConditions"] = new JsonArray(goal.DeepClone());
            if (mode == "repeat") policy["situationReads"] = new JsonArray(goal["read"]!.DeepClone());
            if (mode == "metric") policy["metrics"] = new JsonArray(new JsonObject
            {
                ["id"] = "PRIVATE_METRIC", ["read"] = width.DeepClone(), ["direction"] = "maximize", ["minImprovement"] = 1
            });
            proposals.Add(Click());
            if (mode != "metric") proposals.Add(Click());
            proposals.Add(new JsonObject { ["kind"] = "finish", ["report"] = "cannotProceed" });
        }
        File.WriteAllText(FileAt("scenario"), scenario.ToJsonString());
        File.WriteAllText(FileAt("environment"), environment.ToJsonString());
        File.WriteAllText(FileAt("policy"), policy.ToJsonString());
        File.WriteAllText(FileAt("proposals"), mode == "duplicate"
            ? """{"schemaVersion":1,"decisions":[{"kind":"finish","kind":"execute"}]}"""
            : new JsonObject { ["schemaVersion"] = 1, ["decisions"] = proposals }.ToJsonString());
        var options = new List<string> { "--planner-script", FileAt("proposals"), "--explore-policy", FileAt("policy") };
        if (mode is not ("zero-scope" or "long-script")) options.AddRange(["--target-id", "start"]);
        if (mode == "input") options.AddRange(["--allow-button", "move", "--allow-key", "KeyJ"]);
        if (mode == "cli-denied") options.AddRange(["--deny-action", "other", "--deny-action", "click"]);
        if (mode == "cli-budget") options.AddRange(["--max-actions", "1", "--max-duration-ms", "14000"]);
        using var output = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        int exit = await CliApplication.ExecuteAsync([.. args, .. options], output, deadline.Token);
        File.WriteAllText(FileAt("command"), output.ToString());
        var result = JsonNode.Parse(output.ToString())!;
        var details = result["details"];
        Assert.True(exit == expectedExit,
            $"{mode} expected {expectedExit}, got {exit}: {result["code"]} {details?["phase"]} {details?["postProcessing"]} {root}");
        if (expectedExit == 2)
        {
            Assert.Equal("ExploreConfigurationInvalid", result["code"]!.GetValue<string>());
            Assert.False(File.Exists(args[^1])); return;
        }
        Assert.Equal("scripted-explore", details!["driver"]!.GetValue<string>());
        if (expectedExit == 0) Assert.True(details["postProcessingComplete"]!.GetValue<bool>());
        Assert.True(IsExited(details["ownedProcessId"]!.GetValue<int>()));
        Assert.Equal(expectedConsumed.ToString(), File.ReadAllText(args[^1] + ".clicks"));
        Assert.Equal(expectedConsumed, details["actions"]!.GetValue<int>());
        var exploration = details["exploration"]!;
        Assert.Equal(expectedConsumed, exploration["actionDecisions"]!.GetValue<int>());
        Assert.Equal("environment.limits", exploration["thresholds"]!["source"]!.GetValue<string>());
        var feedback = exploration["feedback"]!.AsArray().Select(f => f!["code"]!.GetValue<string>()).ToArray();
        Assert.DoesNotContain("PRIVATE_METRIC", output.ToString());
        Assert.Equal(details["decisions"]!.GetValue<int>(), details["plannerRequests"]!.GetValue<int>());
        var directory = details["artifactDirectory"]!.GetValue<string>();
        var primary = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "primary.json")))!;
        var references = primary["decisions"]!.AsArray();
        Assert.Equal(details["decisions"]!.GetValue<int>(), references.Count);
        Assert.Equal(references.Count, references.Select(r => r!["decisionId"]!.GetValue<string>()).Distinct().Count());
        var trace = GuaTraceReader.Read(Path.GetDirectoryName(Assert.Single(Directory.GetFiles(directory, "manifest.json", SearchOption.AllDirectories)))!);
        Assert.Equal(feedback, trace.Events.Where(e => e.Type == "planner.feedback").SelectMany(e =>
            e.Data.GetProperty("codes").EnumerateArray().Select(c => c.GetString())).ToArray());
        Assert.All(trace.Events, e => Assert.DoesNotContain("PRIVATE_METRIC", e.Data.ToString()));
        switch (mode)
        {
            case "cli-budget":
                Assert.Equal("ActionsExhausted", result["code"]!.GetValue<string>());
                var header = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "run.json")))!;
                var runtime = header["inputs"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == "effective-runtime")!["document"]!;
                Assert.Equal(1, runtime["limits"]!["MaxActions"]!.GetValue<int>());
                Assert.Equal(14000, runtime["limits"]!["MaxDurationMilliseconds"]!.GetValue<int>());
                Assert.Equal(14000, runtime["cliRestrictions"]!["maxDurationMilliseconds"]!["cli"]!.GetValue<int>());
                break;
            case "turns":
                Assert.Equal("GoalSatisfied", result["code"]!.GetValue<string>());
                Assert.Equal(7, details["decisions"]!.GetValue<int>());
                Assert.Equal(1, exploration["recoveryDecisions"]!.GetValue<int>());
                Assert.Equal(["OutputInvalid", "PermissionDenied", "Approved", "Confirmed", "Approved", "Confirmed",
                    "Approved", "Confirmed", "Approved", "Confirmed", "Approved", "Confirmed"], feedback);
                break;
            case "input":
                Assert.Equal("GoalSatisfied", result["code"]!.GetValue<string>());
                Assert.Equal(["ClockUnsupported", "Approved", "Confirmed", "Approved", "Confirmed", "Approved", "Confirmed"], feedback);
                Assert.Equal(["move", "KeyJ"], details["inputs"]!.AsArray().Select(i => i!["target"]!.GetValue<string>()));
                Assert.All(details["inputs"]!.AsArray(), input => Assert.Equal("Succeeded", input!["status"]!.GetValue<string>()));
                break;
            case "lost":
                Assert.Equal(1, details["decisions"]!.GetValue<int>());
                Assert.Equal(["Approved", "SentUnconfirmed"], feedback);
                Assert.Equal("Host", details["origin"]!.GetValue<string>());
                break;
            case "repeat" or "metric":
                Assert.Equal("RecoveryExhausted", result["code"]!.GetValue<string>());
                Assert.Equal("Budget", details["origin"]!.GetValue<string>());
                Assert.True(exploration["stalled"]!.GetValue<bool>());
                Assert.Equal(mode == "repeat" ? "ComparableRepetition" : "ProgressNotUpdated", exploration["signal"]!.GetValue<string>());
                Assert.Equal(1, exploration["recoveryDecisions"]!.GetValue<int>());
                Assert.Equal(expectedConsumed + 1, details["decisions"]!.GetValue<int>());
                break;
            case "zero-scope":
                Assert.Equal("ExplorationFinished", result["code"]!.GetValue<string>());
                Assert.Equal(["PermissionDenied", "Approved", "Confirmed"], feedback);
                break;
            case "long-script":
                Assert.Equal("ExplorationFinished", result["code"]!.GetValue<string>());
                Assert.Equal(1, details["decisions"]!.GetValue<int>());
                Assert.Equal(["Approved", "Confirmed"], feedback);
                break;
            case "long-invalid":
                Assert.Equal("GoalSatisfied", result["code"]!.GetValue<string>());
                Assert.Equal(2, details["decisions"]!.GetValue<int>());
                Assert.Equal(["OutputInvalid", "Approved", "Confirmed"], feedback);
                break;
        }
    }
}
