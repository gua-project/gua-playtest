using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Planning;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

[Collection("Preparation owner timing")]
public sealed class ReplayPlanRuntimeTests
{
    private static string Repository => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));

    [Theory]
    [InlineData("replay-run")]
    [InlineData("observe-run")]
    [InlineData("scripted-explore-run")]
    public async Task ChildArgumentCannotAuthorizeMacAttach(string command)
    {
        string[] bindings = command == "replay-run" ? ["--secret-env", "player=TEST_VALUE"] : [];
        string[] args = [command, "--executable", "game.exe", "--argument", "--network-profile", .. bindings];
        var options = command == "replay-run" ? ReplayRunCommand.Parse(args, true)
            : ObservationRunCommand.Parse(args, command != "observe-run", false);
        Assert.False(options.ContainsKey("--network-profile"));
        Assert.Equal("--network-profile", Assert.Single(options["--argument"]));
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync([.. args, "--json"], output));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(OperatingSystem.IsWindows() ? "RuntimeArgumentsRequired" : "WindowsRuntimeRequired",
            result.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ReplaySuppliesCannotBeAuthorizedByProfileAdmissionOrLanAttach()
    {
        string[] args = ["replay-run", "--executable", "game.exe", "--secret-env", "input=TEST_VALUE"];
        Assert.Throws<InvalidDataException>(() => ReplayRunCommand.Parse(args));
        Assert.Throws<InvalidDataException>(() => ReplayRunCommand.Parse([.. args, "--network-profile", "lan.json"], true));
        Assert.Throws<InvalidDataException>(() => ReplayRunCommand.Parse(["replay-run", "--network-profile", "lan.json",
            "--secret-env", "input=TEST_VALUE"], true));
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(new { mode = "test-only", run = args }));
            await Assert.ThrowsAsync<InvalidDataException>(() => PipelineCommand.ReadAsync(path, default));
        }
        finally { File.Delete(path); }
        if (!OperatingSystem.IsWindows()) return;
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteWithRunAdmissionAsync(args, output, TextWriter.Null,
            (_, _) => throw new InvalidOperationException("AdmissionMustNotRun")));
        Assert.Contains("RuntimeArgumentsInvalid", output.ToString());
    }

    [Theory]
    [InlineData("入力-\\-\"-値", true)]
    [InlineData("ActionFailed", true)]
    [InlineData("ActionFailed", false)]
    public async Task SensitiveReplayDiagnosticsSuppressRawAndEncodedEchoes(string marker, bool json)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var policy = new PersistenceRedactor([marker], []);
        Assert.Equal(1, await CommandOutput.WriteAsync(output, diagnostics, json, "Failed", "ActionFailed", 1,
            new { click = new { reason = marker } }, policy));
        Assert.DoesNotContain(marker, diagnostics.ToString());
        Assert.DoesNotContain(marker, output.ToString());
        if (json)
        {
            using var result = JsonDocument.Parse(output.ToString());
            Assert.DoesNotContain(JsonSerializer.Serialize(marker), output.ToString());
            Assert.DoesNotContain("reason", result.RootElement.GetRawText());
        }
    }

    [Theory]
    [InlineData("full", 0, 2, 4)]
    [InlineData("sensitive", 0, 2, 4)]
    [InlineData("sensitive-omitted", 0, 1, 3)]
    [InlineData("role-focus", 0, 2, 2)]
    [InlineData("batch", 0, 2, 2)]
    [InlineData("batch-goal", 0, 1, 1)]
    [InlineData("batch-goal-error", 1, 1, 1)]
    [InlineData("batch-no-result", 1, 2, 1)]
    [InlineData("batch-wait-expired", 1, 1, 1)]
    [InlineData("batch-wait-budget", 1, 1, 1)]
    [InlineData("batch-ambiguous", 1, 1, 1)]
    [InlineData("initially-owned", 1, 0, 0)]
    [InlineData("broken-route", 1, 1, 1)]
    [InlineData("wrong-target", 1, 1, 3)]
    [InlineData("goal-first", 0, 1, 3)]
    [InlineData("failed-suffix", 1, 2, 3)]
    [InlineData("later-failure", 1, 2, 3)]
    [InlineData("no-step", 0, 0, 1)]
    [InlineData("unapproved-initial", 2, 0, 0)]
    [InlineData("unapproved-point", 2, 0, 0)]
    [InlineData("unapproved-scenario-point", 2, 0, 0)]
    [InlineData("unapproved-wait", 2, 0, 0)]
    [InlineData("unapproved-suffix", 2, 0, 0)]
    [InlineData("invalid-suffix-selector", 2, 0, 0)]
    public async Task ManagedReplayUsesWholePlanAndOnlyApprovedObservations(string mode, int exit, int actions, int points)
    {
        if (!OperatingSystem.IsWindows())
        {
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["replay-run", "--json"], output));
            Assert.Contains("WindowsRuntimeRequired", output.ToString());
            return;
        }

        var root = Directory.CreateDirectory(Path.Combine(Repository, "artifacts/tests/replay-runtime", Guid.NewGuid().ToString("N"))).FullName;
        string FileAt(string name) => Path.Combine(root, name);
        JsonObject Document(string name) => JsonNode.Parse(File.ReadAllText(Path.Combine(Repository, "fixtures/contracts", name)))!.AsObject();
        var scenario = Document("scenario.json");
        var environment = Document("environment.json");
        JsonObject Read(string id) => new()
        {
            ["target"] = new JsonObject { ["source"] = "ui", ["selector"] = new JsonObject { ["id"] = new JsonObject { ["value"] = id } } },
            ["region"] = "standard", ["field"] = "state.checked", ["valueType"] = new JsonObject { ["type"] = "bool" }
        };
        JsonObject Condition(string id, bool value) => new()
        {
            ["kind"] = "assertion", ["read"] = Read(id), ["quantifier"] = "one", ["operator"] = "equals",
            ["expected"] = new JsonObject { ["type"] = "bool", ["value"] = value }
        };
        JsonObject Point(int index, JsonObject condition) => new()
        {
            ["beforeStep"] = index, ["timeoutMilliseconds"] = 5000, ["condition"] = condition
        };
        var empty = mode == "no-step";
        var sensitive = mode is "sensitive" or "sensitive-omitted";
        const string variable = "GUA_PLAYTEST_TEST_REPLAY_SUPPLY";
        const string marker = "Replay-test-非公開-\"42";
        string[] bindings = sensitive ? ["--secret-env", "player=" + variable] : [];
        var constraints = scenario["constraints"]!;
        constraints["maxActions"] = empty ? 0 : mode == "batch-wait-expired" ? 3 : 2;
        constraints["allowedActionIds"] = mode == "role-focus" ? new JsonArray("click", "focus") : new JsonArray("click");
        if (sensitive) constraints["allowedActionIds"]!.AsArray().Add("set_value");
        scenario["setup"] = Condition("finish", false);
        scenario["goal"]!["success"] = Condition("start", true);
        if (mode is "full" or "no-step" or "initially-owned" or "unapproved-scenario-point")
            scenario["checkpoints"] = new JsonArray(new JsonObject
            {
                ["id"] = "started", ["name"] = "Start", ["condition"] = Condition(mode == "unapproved-scenario-point" ? "other" : "start", true)
            }, new JsonObject
            {
                ["id"] = "finished", ["name"] = "Finish", ["condition"] = Condition("finish", true)
            });
        if (mode == "later-failure") scenario["goal"]!["failure"] = Condition("finish", true);
        environment["profile"] = "Player";
        environment["permissions"]!["actionIds"] = empty ? new JsonArray() : new JsonArray("click", "focus");
        if (sensitive) environment["permissions"]!["actionIds"]!.AsArray().Add("set_value");
        environment["permissions"]!["reads"] = new JsonArray(Read("start"), Read("finish"));
        environment["trace"]!["savePolicy"] = "always";
        var limits = environment["limits"]!;
        limits["prepareTimeoutMilliseconds"] = 5000;
        limits["waitTimeoutMilliseconds"] = 5000;
        limits["maxSegmentMilliseconds"] = 5000;
        limits["cleanupTimeoutMilliseconds"] = 3000;
        using var port = new TcpListener(IPAddress.Loopback, 0);
        port.Start();
        var number = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        environment["connection"] = new JsonObject { ["endpoint"] = $"ws://127.0.0.1:{number}" };
        var executable = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "../../..", "dotnet.exe"));
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(executable)));
        environment["buildId"] = "sha256-" + hash;
        var recording = JsonNode.Parse("""
            {"schemaVersion":1,"steps":[
              {"action":"click","target":{"id":"start"},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false},
              {"action":"click","target":{"id":"finish"},"waitCondition":"checked:start","relativeMilliseconds":100,"preRevision":1,"postRevision":1,"sensitive":false}
            ]}
            """)!;
        var steps = recording["steps"]!.AsArray();
        if (sensitive)
        {
            steps[1]!["action"] = "set_value";
            steps[1]!["sensitive"] = true;
            steps[1]!["secretKey"] = "player";
        }
        if (empty) steps.Clear();
        if (mode == "unapproved-wait") steps[1]!["waitCondition"] = "visible:start";
        if (mode is "unapproved-suffix" or "role-focus") steps[1]!["action"] = "focus";
        if (mode == "role-focus") steps[1]!["target"] = new JsonObject { ["role"] = "button", ["name"] = "Finish" };
        if (mode == "batch-ambiguous") steps[1]!["target"] = new JsonObject { ["role"] = "button" };
        if (mode == "invalid-suffix-selector") steps[1]!["target"] = new JsonObject { ["role"] = "button", ["name"] = "" };
        if (mode is "batch-goal" or "batch-goal-error" or "batch-wait-expired" or "batch-wait-budget")
            steps[1]!["waitCondition"] = "checked:finish";
        if (mode is "wrong-target" or "goal-first") steps[1]!["target"]!["id"] = "similar";
        File.WriteAllText(FileAt("scenario.json"), scenario.ToJsonString());
        File.WriteAllText(FileAt("environment.json"), environment.ToJsonString());
        File.WriteAllText(FileAt("recording.json"), recording.ToJsonString());
        var managed = FileAt("plans");
        var manager = new PlanManager(managed, new PersistenceRedactor(sensitive ? [marker] : [], ["password", "token", "authorization", "secretValue"]));
        var plan = await manager.CreateAsync(FileAt("scenario.json"), FileAt("recording.json"), [root], "conditionSynchronized");
        var model = JsonNode.Parse(File.ReadAllText(plan))!;
        model["initial"] = Condition(mode == "unapproved-initial" ? "other" : "start", empty);
        var checkpoints = new JsonArray(Point(0, Condition("start", empty)));
        if (!empty && !mode.StartsWith("batch", StringComparison.Ordinal) && mode != "role-focus")
        {
            checkpoints.Add(Point(1, new()
            {
                ["kind"] = "time", ["withinMilliseconds"] = mode == "broken-route" ? 100 : 3000,
                ["condition"] = Condition("start", mode != "broken-route")
            }));
            checkpoints.Add(Point(1, Condition(mode == "unapproved-point" ? "other" : "finish", false)));
        }
        if (!empty) checkpoints.Add(Point(2, Condition("finish", true)));
        model["checkpoints"] = checkpoints;
        if (mode is "goal-first" or "batch-goal" or "batch-goal-error" or "sensitive-omitted") model["completion"] = "onGoal";
        File.WriteAllText(plan, model.ToJsonString());
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var probe = Path.Combine(Repository, "tests/Gua.Playtest.ProcessProbe/bin", configuration, "net10.0/Gua.Playtest.ProcessProbe.dll");
        string[] Args(string pid) => ["replay-run", "--json", "--allow-root", root, "--allow-root", Path.GetDirectoryName(executable)!,
            "--plan", plan, "--managed-root", managed, "--environment", FileAt("environment.json"),
            "--executable", executable, "--executable-sha256", hash, "--working-directory", root, "--output-root", root,
            "--argument", probe, "--argument", "replay-plan-host", "--argument", sensitive ? "sensitive" : mode, "--argument", pid, .. bindings];
        async Task<int> Invoke(string[] args, StringWriter output, CancellationToken token = default)
        {
            if (!sensitive) return await CliApplication.ExecuteAsync(args, output, token);
            var previous = Environment.GetEnvironmentVariable(variable);
            using var errors = new StringWriter();
            try
            {
                Environment.SetEnvironmentVariable(variable, marker);
                return await CliApplication.ExecuteAsync(args, output, errors, token);
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
                foreach (var text in new[] { output.ToString(), errors.ToString() })
                {
                    Assert.DoesNotContain(marker, text);
                    Assert.DoesNotContain(JsonSerializer.Serialize(marker), text);
                    Assert.DoesNotContain(variable, text);
                }
            }
        }
        async Task<JsonElement> Execute(string pid, bool candidate)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var output = new StringWriter();
            var actual = await Invoke(candidate ? [.. Args(pid), "--allow-candidate"] : Args(pid), output, timeout.Token);
            File.WriteAllText(FileAt(candidate ? "command.json" : "accepted-command.json"), output.ToString());
            using var document = JsonDocument.Parse(output.ToString());
            var result = document.RootElement;
            Assert.True(exit == actual, $"{mode} expected exit {exit}, got {actual} ({result.GetProperty("code")}) in {root}");
            if (exit == 2)
            {
                if (mode == "invalid-suffix-selector")
                    Assert.Equal("ReplayLaneUnsupported", result.GetProperty("code").GetString());
                if (mode == "unapproved-scenario-point")
                    Assert.Equal("ObservationOnlyCapabilityUnavailable", result.GetProperty("code").GetString());
                Assert.False(File.Exists(pid));
                Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(plan)!, "trial-*"));
                return default;
            }
            var details = result.GetProperty("details");
            var progress = details.GetProperty("progress");
            Assert.Equal(actions, progress.GetProperty("dispatchedSteps").GetInt32());
            Assert.Equal(points, progress.GetProperty("completedCheckpoints").GetInt32());
            var stored = await DashboardIndex.ReadStoredReviewAsync(details.GetProperty("artifactDirectory").GetString()!,
                [root], false, timeout.Token);
            // Failed suffixes and subsequent failure conditions can coexist with a verified Goal.
            Assert.Equal(progress.GetProperty("goalVerified").GetBoolean(), stored.GoalVerified);
            Assert.Equal(result.GetProperty("code").GetString(), stored.Run.Result!.Reason);
            if (mode is "full" or "no-step" or "initially-owned")
            {
                var reached = details.GetProperty("checkpoints");
                Assert.Equal("Saved", stored.CheckpointState);
                Assert.Equal(2, stored.Checkpoints.Length);
                for (int i = 0; i < stored.Checkpoints.Length; i++)
                    Assert.True(JsonElement.DeepEquals(reached[i], JsonSerializer.SerializeToElement(
                        CommandOutput.Checkpoint(stored.Checkpoints[i].Evidence), JsonSerializerOptions.Web)));
                Assert.Equal(["started", "finished"], reached.EnumerateArray().Select(p => p.GetProperty("id").GetString()));
                if (mode == "initially-owned") // Plan.initial refused this host before Running.
                    Assert.All(reached.EnumerateArray(), point => Assert.Equal("NotEvaluated", point.GetProperty("status").GetString()));
                else if (mode == "no-step")
                {
                    Assert.Equal("InitiallyReached", reached[0].GetProperty("status").GetString());
                    Assert.Equal("NotReached", reached[1].GetProperty("status").GetString());
                }
                else
                {
                    Assert.All(reached.EnumerateArray(), point => Assert.Equal("Reached", point.GetProperty("status").GetString()));
                    Assert.Equal([1, 2], reached.EnumerateArray().Select(p =>
                        Assert.Single(p.GetProperty("reaches").EnumerateArray()).GetProperty("previousActionNumber").GetInt32()));
                }
            }
            Assert.Equal(actions switch { 0 => "", 1 => "start", _ => "start,finish" }, File.ReadAllText(pid));
            Assert.True(details.GetProperty("postProcessingComplete").GetBoolean());
            var directory = details.GetProperty("artifactDirectory").GetString()!;
            using var metadata = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "run.json")));
            var inputs = metadata.RootElement.GetProperty("inputs").EnumerateArray().ToDictionary(
                item => item.GetProperty("name").GetString()!, item => item.GetProperty("document"));
            var hasSupplies = inputs["effective-runtime"].TryGetProperty("secretInputs", out var supplies);
            Assert.Equal(sensitive, hasSupplies);
            if (sensitive)
            {
                var supply = Assert.Single(supplies.EnumerateArray());
                Assert.Equal(["secretKey", "available"], supply.EnumerateObject().Select(p => p.Name));
                Assert.Equal("player", supply.GetProperty("secretKey").GetString());
                Assert.True(supply.GetProperty("available").GetBoolean());
                var step = inputs["recording-input"].GetProperty("steps")[1];
                Assert.Equal("player", step.GetProperty("secretKey").GetString());
                Assert.False(step.TryGetProperty("value", out _));
            }
            var saved = await RunArtifactReader.ReadResultAsync(directory, new(8388608, 8388608, 10000, 65536));
            Assert.Equal(ResultReadState.Verified, saved.State);
            Assert.Equal(result.GetProperty("code").GetString(), saved.Result!.Reason);
            if (mode == "initially-owned") Assert.Equal("GoalImpossible", saved.Result.Reason);
            if (mode is "broken-route" or "batch-wait-expired") Assert.Equal("WaitExpired", saved.Result.Reason);
            if (mode is "batch-wait-budget" or "batch-wait-expired")
            {
                // Reserving the last available batch closes new approvals.
                // The existing tie order retains both causes ahead of Goal.
                using var primary = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "primary.json")));
                var events = primary.RootElement.GetProperty("events").EnumerateArray()
                    .Select(e => e.GetProperty("reason").GetString()).ToArray();
                Assert.Contains("WaitExpired", events);
                Assert.DoesNotContain("ActionUnconfirmed", events);
                Assert.Equal(mode == "batch-wait-budget", events.Contains("ActionsExhausted"));
                if (mode == "batch-wait-budget") Assert.Equal("ActionsExhausted", saved.Result.Reason);
            }
            if (mode == "batch-no-result") Assert.Equal("ActionUnconfirmed", saved.Result.Reason);
            if (mode == "later-failure") Assert.Equal("FailureCondition", saved.Result.Reason);
            if (mode is "failed-suffix" or "batch-goal-error") Assert.Equal("ActionFailed", saved.Result.Reason);
            if (mode != "initially-owned") Assert.True(progress.GetProperty("goalVerified").GetBoolean());
            var complete = mode is "sensitive" or "full" or "no-step" or "batch" or "role-focus";
            Assert.Equal(complete, progress.GetProperty("planCompleted").GetBoolean());
            if (mode is "goal-first" or "batch-goal" or "sensitive-omitted") Assert.Equal(1, progress.GetProperty("omittedFromStep").GetInt32());
            if (mode is "batch-no-result" or "batch-ambiguous" or "batch-wait-expired" or "batch-wait-budget")
                Assert.Equal(1, progress.GetProperty("completedSteps").GetInt32());
            if (exit == 0) Assert.Equal(actions, progress.GetProperty("completedSteps").GetInt32());
            Assert.Equal(!candidate, details.GetProperty("acceptedAtStart").GetBoolean());
            Assert.Equal(complete ? "Saved" : "NotEligible", details.GetProperty("trialState").GetString());
            if (complete && !empty)
            {
                var trace = Directory.GetParent(Directory.GetFiles(directory, "manifest.json", SearchOption.AllDirectories).Single())!.FullName;
                var evidence = GuaTraceReader.Read(trace);
                Assert.Empty(evidence.Issues);
                var events = evidence.Events.Where(e => e.Type == "runner.ui-replay").Select(e => e.Data).ToArray();
                Assert.All(events, data =>
                {
                    Assert.Equal(details.GetProperty("planSha256").GetString(), data.GetProperty("planSha256").GetString());
                    Assert.Equal(details.GetProperty("recordingSha256").GetString(), data.GetProperty("recordingSha256").GetString());
                });
                var completed = events.Where(e => e.GetProperty("receipt").GetProperty("Succeeded").ValueKind == JsonValueKind.True).ToArray();
                Assert.Equal([0, 1], completed.Select(e => e.GetProperty("beforeStep").GetInt32()));
                Assert.Equal(steps.Select(s => s!["action"]!.GetValue<string>()),
                    completed.Select(e => e.GetProperty("receipt").GetProperty("ActionId").GetString()));
                Assert.Equal(steps[^1]!["action"]!.GetValue<string>(), details.GetProperty("click").GetProperty("actionId").GetString());
                Assert.Equal(["start", "finish"], completed.Select(e => e.GetProperty("receipt").GetProperty("NodeId").GetString()));
                Assert.Equal(2, completed.Select(e => e.GetProperty("receipt").GetProperty("RequestId").GetUInt64()).Distinct().Count());
            }
            return details.Clone();
        }
        async Task RefuseSupplies(string code, params string[] extra)
        {
            var log = FileAt("denied");
            var command = Args(log)[..^bindings.Length];
            using var output = new StringWriter();
            Assert.Equal(2, await Invoke([.. command, "--allow-candidate", .. extra], output));
            using var json = JsonDocument.Parse(output.ToString());
            Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
            Assert.False(File.Exists(log));
        }
        if (sensitive)
        {
            await RefuseSupplies("ReplayLaneUnsupported");
            await RefuseSupplies("SecretUnavailable", "--secret-env", "player=GUA_TEST_UNSET_" + Guid.NewGuid().ToString("N"));
            await RefuseSupplies("SecretBindingInvalid", [.. bindings, .. bindings]);
            await RefuseSupplies("SecretBindingInvalid", "--secret-env", "player=openai_api_key");
            await RefuseSupplies("SecretBindingNotReferenced", "--secret-env", "other=" + variable);
            Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(plan)!, "trial-*"));
        }
        var trial = await Execute(FileAt("dispatches"), true);
        Assert.False(await manager.IsAcceptedAsync(plan));
        if (mode is not ("sensitive" or "full" or "no-step" or "batch" or "role-focus"))
        {
            Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(plan)!, "trial-*"));
            return;
        }
        var trialId = trial.GetProperty("trialId").GetString()!;
        var original = File.ReadAllBytes(plan);
        File.WriteAllText(plan, model.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(plan, trialId, true, true).AsTask());
        File.WriteAllBytes(plan, original);
        if (sensitive)
        {
            using var review = new StringWriter();
            Assert.Equal(0, await Invoke(["plan", "review", "--managed-root", managed, "--plan", plan, "--trial", trialId, "--json", .. bindings], review));
            using var summary = JsonDocument.Parse(review.ToString());
            Assert.Equal(trial.GetProperty("runId").GetString(),
                summary.RootElement.GetProperty("details").GetProperty("trial").GetProperty("runId").GetString());
            using var accept = new StringWriter();
            Assert.Equal(0, await Invoke(["plan", "accept", "--managed-root", managed, "--plan", plan,
                "--trial", trialId, "--approve", "--approve-expectations", "--json", .. bindings], accept));
        }
        else await manager.AcceptAsync(plan, trialId, true, true);
        Assert.True(await manager.IsAcceptedAsync(plan));
        if (!sensitive && mode != "full") return;
        if (sensitive) await RefuseSupplies("ReplayLaneUnsupported");
        // Environment is an explicit Run input. A different authorized limit
        // changes its identity but cannot change the approved Scenario or steps.
        limits["maxSegmentMilliseconds"] = 4000;
        File.WriteAllText(FileAt("environment.json"), environment.ToJsonString());
        var replay = await Execute(FileAt("replayed"), false);
        Assert.NotEqual(trial.GetProperty("runId").GetString(), replay.GetProperty("runId").GetString());
        Assert.NotEqual(trial.GetProperty("effectiveEnvironmentSha256").GetString(), replay.GetProperty("effectiveEnvironmentSha256").GetString());
        foreach (var key in new[] { "scenarioSha256", "recordingSha256", "planSha256" })
            Assert.Equal(trial.GetProperty(key).GetString(), replay.GetProperty(key).GetString());
        environment["permissions"]!["actionIds"] = new JsonArray("focus");
        File.WriteAllText(FileAt("environment.json"), environment.ToJsonString());
        using var refused = new StringWriter();
        Assert.Equal(2, await Invoke([.. Args(FileAt("revoked")), "--allow-candidate"], refused));
        Assert.Contains("ReplayLaneUnsupported", refused.ToString());
        Assert.False(File.Exists(FileAt("revoked")));
        Assert.True(await manager.IsAcceptedAsync(plan));
        if (sensitive)
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(file);
                Assert.DoesNotContain(marker, text);
                Assert.DoesNotContain(JsonSerializer.Serialize(marker), text);
                Assert.DoesNotContain(variable, text);
            }
        }
        model["checkpoints"]![1]!["timeoutMilliseconds"] = 4999;
        File.WriteAllText(plan, model.ToJsonString());
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.IsAcceptedAsync(plan).AsTask());
    }
}
