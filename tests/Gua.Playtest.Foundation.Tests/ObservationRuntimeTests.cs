using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Preparation;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

[Collection("Preparation owner timing")]
public sealed partial class ObservationRuntimeTests : IDisposable
{
    [Theory]
    [InlineData(HostMode.Launch, 1000, 25)]
    [InlineData(HostMode.Launch, 20000, 200)]
    [InlineData(HostMode.Launch, 86400000, 250)]
    [InlineData(HostMode.Attach, 20000, 25)]
    public void ColdLaunchRetainsFiniteProbeAndAbsoluteTimeLimits(HostMode mode, long prepare, int expected)
    {
        Assert.Equal(100, RuntimeRunTarget.ConnectAttempts);
        Assert.Equal(TimeSpan.FromMilliseconds(expected), RuntimeRunTarget.ConnectDelay(mode, prepare));
    }

    private readonly string root = Path.Combine(Path.GetTempPath(), "playtest-runtime-" + Guid.NewGuid().ToString("N"));
    private static string Repository => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    public ObservationRuntimeTests() => Directory.CreateDirectory(root);
    // Preserve bounded deterministic test evidence even when an assertion interrupts
    // the test. CI uploads these separately from its summary TRX.
    public void Dispose()
    {
        var evidence = Path.Combine(Repository, "artifacts/tests/runtime-evidence", Path.GetFileName(root));
        Directory.CreateDirectory(evidence);
        foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories).Take(1000))
        {
            if (new FileInfo(file).Length > 2 * 1024 * 1024) continue;
            var copy = Path.Combine(evidence, Path.GetRelativePath(root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!); File.Copy(file, copy);
        }
        // root is the literal per-test Temp child created by this class.
        Directory.Delete(root, true);
    }
    // Publishing the primary snapshot on Windows CI took up to 1,065 ms
    // in the first of ten stages. Keep the original 3 s limit and observed delays
    // in LatePrimarySavePreservesFailureAndRelease, independent of disk speed.
    private async Task<string[]> PipelineInputs()
        => ["observe-run", .. (await Inputs("success", Port()))[4..]];

    private async Task<string[]> Inputs(string mutation, int port, bool wrongHash = false, int cleanupMilliseconds = 12000)
    {
        var scenario = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(Repository, "fixtures/contracts/scenario.json")))!;
        var environment = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(Repository, "fixtures/contracts/environment.json")))!;
        var executable = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "../../..", "dotnet.exe"));
        var hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(executable)));
        var read = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"ready"}}},"region":"standard","field":"state.checked","valueType":{"type":"bool"}}""")!;
        scenario["goal"]!["success"]!["read"] = read.DeepClone();
        if (mutation.StartsWith("ambiguous-", StringComparison.Ordinal))
        {
            read = JsonNode.Parse("""{"target":{"source":"ui","selector":{"role":{"value":"button"}}},"region":"observe","name":"flag","valueType":{"type":"bool"}}""")!;
            scenario["goal"]!["success"]!["read"] = read.DeepClone();
            scenario["goal"]!["success"]!["quantifier"] = mutation[10..];
        }
        scenario["goal"]!["success"]!["expected"]!["value"] = mutation is "timeout" or "cancel" or "delayed" or "capacity" or "zero-false";
        if (mutation.StartsWith("zero-", StringComparison.Ordinal)) scenario["constraints"]!["maxActions"] = 0;
        scenario["constraints"]!["maxDurationMilliseconds"] = mutation == "timeout" ? 300 : mutation == "capacity" ? 12000 : 3000;
        environment["buildId"] = "sha256-" + (wrongHash ? new string('0', 64) : hash);
        environment["connection"] = new JsonObject { ["endpoint"] = "ws://127.0.0.1:" + port };
        environment["profile"] = "Debug";
        environment["trace"]!["savePolicy"] = "always";
        if (mutation == "delayed") environment["trace"]!["captureMode"] = "streaming";
        environment["limits"]!["prepareTimeoutMilliseconds"] = 5000;
        environment["limits"]!["cleanupTimeoutMilliseconds"] = cleanupMilliseconds;
        environment["limits"]!["waitTimeoutMilliseconds"] = 500;
        if (mutation == "capacity")
        {
            environment["limits"]!["traceMaxEvents"] = 512;
            environment["limits"]!["traceMaxBytes"] = 196608;
        }
        environment["permissions"]!["actionIds"] = new JsonArray();
        environment["permissions"]!["reads"] = new JsonArray(read.DeepClone());
        if (mutation.StartsWith("limit-", StringComparison.Ordinal))
        {
            // Both goals hold in the first sample. A lost selector must never
            // turn the enemy's presence into a passing run.
            var target = JsonNode.Parse("""
                {"source":"object","selector":{"id":{"value":"enemy-b"},
                 "near":{"relativeToObjectId":"enemy-a","maxDistance":10}}}
                """)!;
            target["selector"]!["limit"] = JsonNode.Parse(mutation["limit-".Length..]);
            environment["permissions"]!["reads"]!.AsArray().Add(new JsonObject { ["target"] = target.DeepClone(),
                ["region"] = "standard", ["field"] = "id", ["valueType"] = new JsonObject { ["type"] = "string" } });
            scenario["goal"]!["failure"] = new JsonObject { ["kind"] = "targets", ["target"] = target, ["operator"] = "exists" };
        }
        if (mutation.StartsWith("partial-", StringComparison.Ordinal))
        {
            var operation = mutation["partial-".Length..];
            var partial = JsonNode.Parse("""
                {"target":{"source":"object","selector":{"kind":{"value":"enemy"},
                 "near":{"relativeToObjectId":"anchor","maxDistance":10},"limit":1}},
                 "region":"standard","field":"id","valueType":{"type":"string"}}
                """)!;
            if (operation == "one") partial["target"]!["selector"]!["limit"] = 2;
            environment["permissions"]!["reads"]!.AsArray().Add(partial.DeepClone());
            // The UI success is true. A known failure or ambiguous target must override it.
            var failure = operation is "exists" or "countEquals"
                ? new JsonObject { ["kind"] = "targets", ["target"] = partial["target"]!.DeepClone(), ["operator"] = operation }
                : new JsonObject { ["kind"] = "assertion", ["read"] = partial, ["quantifier"] = operation,
                    ["operator"] = "startsWith", ["expected"] = new JsonObject { ["type"] = "string", ["value"] = "enemy-" } };
            if (operation == "countEquals") failure["count"] = 1;
            scenario["goal"]!["failure"] = failure;
        }
        if (mutation.StartsWith("point-", StringComparison.Ordinal))
        {
            var goal = scenario["goal"]!;
            var ready = goal["success"]!.DeepClone();
            var absent = read.DeepClone();
            absent["target"]!["selector"]!["id"]!["value"] = "not-shown";
            absent["field"] = "id";
            absent["valueType"]!["type"] = "string";
            if (mutation != "point-denied") environment["permissions"]!["reads"]!.AsArray().Add(absent.DeepClone());
            var missing = new JsonObject { ["kind"] = "targets", ["target"] = absent["target"]!.DeepClone(), ["operator"] = "notExists" };
            var within = new JsonObject { ["kind"] = "time", ["withinMilliseconds"] = 0, ["condition"] = ready };
            goal["success"] = new JsonObject { ["kind"] = mutation == "point-denied" ? "any" : "all", ["conditions"] = new JsonArray(within, missing) };
            goal["failure"] = ready.DeepClone();
            goal["failure"]!["expected"]!["value"] = mutation != "point-failure";
            if (mutation == "point-unsupported-hold") within["forMilliseconds"] = 50;
        }
        if (mutation.StartsWith("property-", StringComparison.Ordinal))
        {
            var property = JsonNode.Parse("""{"target":{"source":"world"},"region":"property","name":"inventory","valueType":{"type":"list","elementType":"string"}}""")!;
            var contains = new JsonObject { ["kind"] = "assertion", ["read"] = property.DeepClone(), ["operator"] = "containsSequence",
                ["quantifier"] = "one", ["expected"] = JsonNode.Parse("""{"type":"list","elementType":"string","value":["key","map"]}""") };
            scenario["goal"]!["success"] = new JsonObject { ["kind"] = "time", ["withinMilliseconds"] = 0, ["forMilliseconds"] = 100, ["condition"] = contains };
            environment["permissions"]!["reads"] = new JsonArray(property);
            if (mutation == "property-mixed")
            {
                var reads = environment["permissions"]!["reads"]!.AsArray();
                reads.Add(read.DeepClone());
                var parts = new JsonArray(scenario["goal"]!["success"]!.DeepClone(),
                    new JsonObject { ["kind"] = "assertion", ["read"] = read.DeepClone(), ["quantifier"] = "one",
                        ["operator"] = "equals", ["expected"] = JsonNode.Parse("""{"type":"bool","value":false}""") });
                foreach (var (kind, count) in new[] { ("enemy", 2), ("item", 0) })
                {
                    var target = JsonNode.Parse("""{"source":"object","selector":{"kind":{"value":"enemy"}}}""")!;
                    target["selector"]!["kind"]!["value"] = kind;
                    reads.Add(new JsonObject { ["target"] = target.DeepClone(), ["region"] = "standard", ["field"] = "id",
                        ["valueType"] = new JsonObject { ["type"] = "string" } });
                    parts.Add(new JsonObject { ["kind"] = "targets", ["operator"] = "countEquals", ["count"] = count, ["target"] = target });
                }
                scenario["goal"]!["success"] = new JsonObject { ["kind"] = "all", ["conditions"] = parts };
            }
            if (mutation is "property-hold" or "property-mixed")
            {
                var absent = contains.DeepClone();
                absent["expected"]!["value"] = new JsonArray("missing");
                scenario["checkpoints"] = new JsonArray(
                    new JsonObject { ["id"] = "inventory", ["name"] = "Inventory", ["condition"] = scenario["goal"]!["success"]!.DeepClone() },
                    new JsonObject { ["id"] = "optional", ["name"] = "Optional",
                        ["condition"] = new JsonObject { ["kind"] = "time", ["withinMilliseconds"] = 0, ["condition"] = absent } });
            }
        }
        if (mutation == "actions") environment["permissions"]!["actionIds"] = new JsonArray("buy");
        await File.WriteAllTextAsync(Path.Combine(root, "scenario.json"), scenario.ToJsonString());
        await File.WriteAllTextAsync(Path.Combine(root, "environment.json"), environment.ToJsonString());
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var probe = Path.Combine(Repository, "tests/Gua.Playtest.ProcessProbe/bin", configuration, "net10.0/Gua.Playtest.ProcessProbe.dll");
        return ["run", "--mode", "observe", "--json", "--allow-root", root, "--allow-root", Path.GetDirectoryName(executable)!, "--allow-root", Repository,
            "--scenario", Path.Combine(root, "scenario.json"), "--environment", Path.Combine(root, "environment.json"),
            "--executable", executable, "--executable-sha256", wrongHash ? new string('0', 64) : hash,
            "--working-directory", Repository, "--output-root", root, "--argument", probe,
            "--argument", mutation.StartsWith("limit-", StringComparison.Ordinal) ? "observation-host-property-mixed" :
                mutation.StartsWith("partial-", StringComparison.Ordinal) ? "observation-host-partial" :
                mutation.StartsWith("property-", StringComparison.Ordinal) ? "observation-host-" + mutation :
                mutation == "capacity" ? "observation-host-capacity" : mutation == "delayed" ? "observation-host-delayed" : mutation.StartsWith("ambiguous-", StringComparison.Ordinal) ? "observation-host-ambiguous" : "observation-host",
            "--argument", Path.Combine(root, "pid")];
    }
    private static int Port()
    { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static bool IsExited(int id)
    { try { using var process = Process.GetProcessById(id); return process.HasExited; } catch (ArgumentException) { return true; } }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task An_unaffordable_suffix_preserves_the_final_actions_original_goal_window(bool input, bool delayedGoal)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = await Inputs("success", Port());
        args[2] = input ? "input" : "clicks";
        args[^3] = input ? delayedGoal ? "input-goal-delayed" : "input-no-goal"
            : delayedGoal ? "ui-click-host-delayed" : "ui-click-host-no-goal";
        var scenario = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "scenario.json")))!;
        var environment = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "environment.json")))!;
        var goal = scenario["goal"]!["success"]!;
        goal["read"]!["target"]!["selector"]!["id"]!["value"] = "start";
        goal["expected"]!["value"] = true;
        scenario["constraints"]!["maxActions"] = 1;
        // Use the same finite native window as the scripted single-click runs.
        // A_final_input_keeps_both_original_deadlines exercises the 1000 ms
        // result and 1500 ms observation boundaries with an explicit clock.
        scenario["constraints"]!["maxDurationMilliseconds"] = 15000;
        environment["profile"] = input ? "Debug" : "Player";
        environment["permissions"]!["actionIds"] = new JsonArray(input ? "move" : "click");
        environment["permissions"]!["reads"] = new JsonArray(goal["read"]!.DeepClone());
        environment["limits"]!["waitTimeoutMilliseconds"] = 5000;
        environment["limits"]!["maxSegmentMilliseconds"] = 5000;
        File.WriteAllText(Path.Combine(root, "scenario.json"), scenario.ToJsonString());
        File.WriteAllText(Path.Combine(root, "environment.json"), environment.ToJsonString());
        var option = input ? "--press-action" : "--target-id";
        var target = input ? "move" : "start";
        using var output = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var exit = await CliApplication.ExecuteAsync([.. args, option, target, option, target], output, timeout.Token);
        File.WriteAllText(Path.Combine(root, "command.json"), output.ToString());
        var result = JsonNode.Parse(output.ToString())!;
        var details = result["details"]!;
        Assert.Equal("1", File.ReadAllText(args[^1] + ".clicks"));
        Assert.Equal(1, details["actions"]!.GetValue<int>());
        var receipt = input ? Assert.Single(details["inputs"]!.AsArray()) : details["click"];
        Assert.Equal("Succeeded", receipt!["status"]!.GetValue<string>());
        Assert.Equal("HostCompleted", receipt["stage"]!.GetValue<string>());
        Assert.True(receipt["succeeded"]!.GetValue<bool>());
        Assert.True(receipt["requestId"]!.GetValue<ulong>() > 0);
        Assert.Equal(delayedGoal ? "GoalSatisfied" : "ActionsExhausted", result["code"]!.GetValue<string>());
        Assert.Equal(delayedGoal ? 0 : 1, exit);
        Assert.Equal(delayedGoal, File.Exists(args[^1] + ".goal"));
        var primary = JsonNode.Parse(File.ReadAllText(Path.Combine(details["artifactDirectory"]!.GetValue<string>(), "primary.json")))!;
        Assert.Equal(!delayedGoal, primary["events"]!.AsArray().Any(e => e!["reason"]!.GetValue<string>() == "WaitExpired"));
        Assert.True(IsExited(details["ownedProcessId"]!.GetValue<int>()));
    }

    [Theory]
    [InlineData("scenario-denied", "GameInputNotPermitted")]
    [InlineData("environment-denied", "GameInputNotPermitted")]
    [InlineData("key-denied", "GameInputNotPermitted")]
    [InlineData("key-action-denied", "GameInputNotPermitted")]
    [InlineData("missing-read", "GameInputNotPermitted")]
    [InlineData("internal", "RuntimeArgumentsInvalid")]
    [InlineData("confirmation", "RuntimeArgumentsInvalid")]
    [InlineData("mixed", "RuntimeArgumentsInvalid")]
    [InlineData("too-many", "RuntimeArgumentsInvalid")]
    public async Task An_unapproved_input_cannot_launch_the_game(string mode, string reason)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = (await Inputs("success", Port())).ToList();
        args[2] = "input";
        var scenario = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "scenario.json")))!;
        var environment = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "environment.json")))!;
        if (mode == "scenario-denied") scenario["constraints"]!["allowedActionIds"] = new JsonArray("jump");
        if (mode == "missing-read") scenario["goal"]!["success"]!["read"]!["field"] = "enabled";
        environment["permissions"]!["actionIds"] = new JsonArray(mode switch
        {
            "environment-denied" => "jump", "key-denied" => "press_physical_key", _ => "attack"
        });
        environment["permissions"]!["rawInput"] = mode == "key-action-denied";
        if (mode.StartsWith("key-", StringComparison.Ordinal)) args.AddRange(["--press-key", "KeyJ"]);
        else args.AddRange(["--press-action", "attack"]);
        if (mode == "mixed") args.AddRange(["--press-key", "KeyJ"]);
        if (mode == "internal") args.AddRange(["--command", "reset_context"]);
        if (mode == "confirmation") args.AddRange(["--confirmed", "true"]);
        if (mode == "too-many") for (int i = 0; i < 64; i++) args.AddRange(["--press-action", "attack"]);
        File.WriteAllText(Path.Combine(root, "scenario.json"), scenario.ToJsonString());
        File.WriteAllText(Path.Combine(root, "environment.json"), environment.ToJsonString());
        using var output = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.Equal(2, await CliApplication.ExecuteAsync([.. args], output, deadline.Token));
        Assert.Equal(reason, JsonNode.Parse(output.ToString())!["code"]!.GetValue<string>());
        Assert.False(File.Exists(Path.Combine(root, "pid")));
    }

    [Theory]
    [InlineData("ui-click-host", "Preconditions", "PreconditionsUnsatisfied")]
    [InlineData("ui-click-host-fail", "Setup", "SetupFailed")]
    [InlineData("ui-click-host-no-result", "Setup", "Timeout")]
    [InlineData("other", null, "RuntimeFixtureNotApproved")]
    [InlineData("current", null, "RuntimeFixtureNotApproved")]
    [InlineData("wrong-host", null, "RuntimeFixtureNotApproved")]
    [InlineData("no-setup", null, "RuntimeFixtureNotApproved")]
    [InlineData("play-as-setup", null, "RuntimeFixtureNotApproved")]
    [InlineData("denied", null, "ObservationOnlyCapabilityUnavailable")]
    public async Task A_fixture_load_is_authorized_once_and_never_proves_the_precondition(string mode, string? stage, string code)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = await Inputs("success", Port());
        args[2] = "click";
        args[^3] = stage is null ? "ui-click-host" : mode;
        var scenario = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "scenario.json")))!;
        var environment = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "environment.json")))!;
        var goal = scenario["goal"]!["success"]!;
        goal["read"]!["target"]!["selector"]!["id"]!["value"] = "start";
        if (mode != "no-setup") scenario["setup"] = goal.DeepClone(); // false, even after a confirmed load sets it true
        if (mode == "denied") scenario["constraints"]!["allowedActionIds"] = new JsonArray();
        environment["permissions"]!["actionIds"] = new JsonArray("click");
        environment["permissions"]!["reads"] = new JsonArray(goal["read"]!.DeepClone());
        environment["fixture"] = new JsonObject { ["fixtureId"] = mode is "current" or "other" ? mode : "room" };
        environment["limits"]!["waitTimeoutMilliseconds"] = 1000;
        File.WriteAllText(Path.Combine(root, "scenario.json"), scenario.ToJsonString());
        File.WriteAllText(Path.Combine(root, "environment.json"), environment.ToJsonString());
        using var output = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var option = mode == "wrong-host" ? "--attach-setup-click" : "--setup-click";
        var exit = await CliApplication.ExecuteAsync([.. args, option, "room=start", "--target-id",
            mode == "play-as-setup" ? "start" : "finish"], output, deadline.Token);
        File.WriteAllText(Path.Combine(root, "command.json"), output.ToString());
        var result = JsonNode.Parse(output.ToString())!;
        Assert.True(exit == (stage is null ? 2 : 1), output.ToString());
        if (stage is null)
        {
            Assert.Equal(code, result["code"]!.GetValue<string>());
            Assert.False(File.Exists(args[^1]));
            return;
        }
        var details = result["details"]!;
        Assert.Equal("Failed", result["status"]!.GetValue<string>());
        Assert.Equal("Preparation", details["phase"]!.GetValue<string>());
        Assert.Equal(stage, details["preparation"]!["stage"]!.GetValue<string>());
        Assert.Equal(code, details["preparation"]!["code"]!.GetValue<string>());
        Assert.Equal("1", File.ReadAllText(args[^1] + ".clicks"));
        Assert.Equal(0, details["actions"]!.GetValue<int>());
        Assert.Equal(0, details["recordedActions"]!.GetValue<int>());
        Assert.Null(details["click"]);
        Assert.True(IsExited(details["ownedProcessId"]!.GetValue<int>()));
        var load = details["setupClick"]!;
        Assert.True(load["requestId"]!.GetValue<ulong>() > 0);
        if (code == "Timeout")
        {
            Assert.Equal("PreparationTimeout", result["code"]!.GetValue<string>());
            Assert.True(File.Exists(args[^1] + ".consumed"));
            Assert.Equal("Enqueued", load["stage"]!.GetValue<string>());
            Assert.Equal("TimedOut", load["status"]!.GetValue<string>());
            Assert.Null(load["succeeded"]);
        }
        else
        {
            Assert.Equal("HostCompleted", load["stage"]!.GetValue<string>());
            Assert.Equal(code == "SetupFailed" ? "Failed" : "Succeeded", load["status"]!.GetValue<string>());
            Assert.Equal(mode == "ui-click-host", load["succeeded"]!.GetValue<bool>());
            if (code == "SetupFailed") Assert.NotEqual(0, load["guaErrorCode"]!.GetValue<int>());
        }
    }

    [Theory]
    [InlineData("ambiguous-one")]
    [InlineData("property-mismatch")]
    public async Task An_invalid_setup_observation_cannot_be_reported_as_an_unsatisfied_precondition(string mode)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = await Inputs(mode, Port());
        var file = Path.Combine(root, "scenario.json");
        var scenario = JsonNode.Parse(File.ReadAllText(file))!;
        var success = scenario["goal"]!["success"]!;
        scenario["setup"] = (success["condition"] ?? success).DeepClone();
        File.WriteAllText(file, scenario.ToJsonString());
        using var output = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var exit = await CliApplication.ExecuteAsync(args, output, stop.Token);
        var result = JsonNode.Parse(output.ToString())!;
        Assert.Equal("ObservationContractViolation", result["code"]!.GetValue<string>());
        Assert.Equal(2, exit);
        Assert.Equal("Invalid", result["status"]!.GetValue<string>());
        var details = result["details"]!;
        Assert.Equal("Preparation", details["phase"]!.GetValue<string>());
        Assert.Equal("Contract", details["origin"]!.GetValue<string>());
        Assert.Equal("Preconditions", details["preparation"]!["stage"]!.GetValue<string>());
        Assert.Equal(0, details["actions"]!.GetValue<int>());
        Assert.Equal(0, details["plannerRequests"]!.GetValue<int>());
        Assert.True(IsExited(details["ownedProcessId"]!.GetValue<int>()));
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(details["artifactDirectory"]!.GetValue<string>(), "primary.json")))!;
        Assert.Equal("ObservationContractViolation", saved["result"]!["cause"]!["reason"]!.GetValue<string>());
        Assert.Equal("Invalid", saved["result"]!["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("current", 0)]
    [InlineData("unsatisfied", 1)]
    [InlineData("death", 1)]
    [InlineData("unapproved", 2)]
    [InlineData("unknown-fixture", 2)]
    public async Task Observation_start_checks_current_state_before_the_first_goal(string mode, int expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = await Inputs("success", Port());
        var scenario = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "scenario.json")))!;
        var environment = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "environment.json")))!;
        var goal = scenario["goal"]!["success"]!;
        scenario["setup"] = goal.DeepClone();
        if (mode == "unsatisfied") scenario["setup"]!["expected"]!["value"] = true;
        if (mode == "death") scenario["goal"]!["failure"] = goal.DeepClone();
        if (mode == "unapproved") scenario["setup"]!["read"]!["field"] = "enabled";
        environment["fixture"] = new JsonObject { ["fixtureId"] = mode == "unknown-fixture" ? "not-approved" : "current" };
        File.WriteAllText(Path.Combine(root, "scenario.json"), scenario.ToJsonString());
        File.WriteAllText(Path.Combine(root, "environment.json"), environment.ToJsonString());
        using var output = new StringWriter();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var exit = await CliApplication.ExecuteAsync(args, output, deadline.Token);
        Assert.True(exit == expected, output.ToString());
        if (exit == 2)
        {
            Assert.False(File.Exists(Path.Combine(root, "pid")));
            return;
        }
        var result = JsonNode.Parse(output.ToString())!;
        var details = result["details"]!;
        if (mode == "current") Assert.True(details["postProcessingComplete"]!.GetValue<bool>());
        Assert.Equal(0, details["actions"]!.GetValue<int>());
        Assert.Equal(mode switch { "death" => "FailureCondition", "unsatisfied" => "ExecutionError", _ => "GoalSatisfied" },
            result["code"]!.GetValue<string>());
        Assert.Equal(mode == "unsatisfied" ? "PreconditionsUnsatisfied" : "Completed", details["preparation"]!["code"]!.GetValue<string>());
        Assert.False(details["currentRestorable"]!.GetValue<bool>());
        Assert.True(IsExited(details["ownedProcessId"]!.GetValue<int>()));
    }

    [Fact]
    public async Task PipelineQueuesTheSettledRuntimeResultWithoutCloudCredentials()
    {
        if (!OperatingSystem.IsWindows()) return;
        var run = await PipelineInputs();
        var scenario = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "scenario.json")))!;
        var build = "sha256-" + run[Array.IndexOf(run, "--executable-sha256") + 1];
        var policy = new CloudDeliveryPolicy(true, "https://localhost", Guid.NewGuid().ToString("N"), "lab-runner",
            Path.Combine(root, "outbox"), "lab", "Windows", "manual", build,
            scenario["scenarioId"]!.GetValue<string>(), scenario["definitionVersion"]!.GetValue<string>());
        var cloudPolicy = Path.Combine(root, "cloud.json");
        File.WriteAllBytes(cloudPolicy, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        var profile = Path.Combine(root, "pipeline.json");
        File.WriteAllBytes(profile, JsonSerializer.SerializeToUtf8Bytes(new { mode = "test-only", run, cloudPolicy }));
        using var output = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        Assert.Equal(12, await CliApplication.ExecuteAsync(["pipeline", "--config", profile, "--upload", "--json"], output, stop.Token));
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal("Queued", reply.RootElement.GetProperty("upload").GetString());
        Assert.Equal(0, reply.RootElement.GetProperty("runExit").GetInt32());
        var id = reply.RootElement.GetProperty("run").GetProperty("details").GetProperty("runId").GetString();
        using var client = CloudDelivery.Client(policy);
        var queue = new Gua.Reporting.Cloud.RunOutbox(policy.DirectoryPath);
        Assert.Equal(id, Assert.Single(queue.PendingSummaryIds(client.RegistrationKey)));
        Assert.Empty(Directory.EnumerateFiles(policy.DirectoryPath, "*.pending"));
        using var entry = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(policy.DirectoryPath, "summary-outbox", id + ".json")));
        using var body = JsonDocument.Parse(entry.RootElement.GetProperty("Body").GetRawText());
        Assert.Equal(id, body.RootElement.GetProperty("runId").GetString());
        Assert.Equal("GoalSatisfied", body.RootElement.GetProperty("result").GetProperty("reason").GetString());
        Assert.Equal("ready", body.RootElement.GetProperty("connection").GetString());
        Assert.True(IsExited(int.Parse(File.ReadAllText(Path.Combine(root, "pid")))));
    }

    [Theory]
    [InlineData("test-only")]
    [InlineData("build-test")]
    [InlineData("build-deploy-test")]
    [InlineData("test-only", true)]
    [InlineData("test-only", true, true)]
    public async Task PipelineUsesCurrentAttemptAndSettlesOwnedRuntime(string mode, bool upload = false, bool missingUploader = false)
    {
        if (!OperatingSystem.IsWindows()) return;
        var run = (await PipelineInputs()).ToList();
        var buildState = Directory.CreateTempSubdirectory();
        try
        {
            string? buildConfig = null, product = null;
            if (mode != "test-only")
            {
                product = "Gua.Playtest.ProcessProbe.exe";
                var probe = Path.GetDirectoryName(run[run.IndexOf("--argument") + 1])!;
                var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(probe, product))));
                run[run.IndexOf("--executable-sha256") + 1] = hash;
                var envFile = run[run.IndexOf("--environment") + 1];
                var env = JsonNode.Parse(File.ReadAllText(envFile))!;
                env["buildId"] = "sha256-" + hash;
                File.WriteAllText(envFile, env.ToJsonString());
                foreach (var option in new[] { "--executable", "--working-directory", "--argument" })
                    run.RemoveRange(run.IndexOf(option), 2);
                File.WriteAllText(Path.Combine(root, "export.cmd"),
                    $"""@xcopy "{probe}\*" "%GUA_BUILD_OUTPUT%" /e /i /q /y >nul""" + "\r\n@exit /b %errorlevel%");
                buildConfig = Path.Combine(buildState.FullName, "build.json");
                File.WriteAllText(buildConfig, JsonSerializer.Serialize(new { provider = "custom",
                    executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), projectDirectory = root,
                    stateDirectory = buildState.FullName, timeoutSeconds = 30, arguments = new[] { "/d", "/c", "export.cmd" } }));
            }
            var profile = Path.Combine(root, "pipeline.json");
            var uploadProvider = upload ? Path.ChangeExtension(run[run.IndexOf("--argument") + 1], ".exe") : "missing";
            if (missingUploader) uploadProvider = Path.Combine(root, "missing-provider.exe");
            File.WriteAllText(profile, JsonSerializer.Serialize(new { mode, run, buildConfig, product, uploadProvider }));
            using var output = new StringWriter();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            string[] command = upload ? ["pipeline", "--config", profile, "--upload", "--json"] : ["pipeline", "--config", profile, "--json"];
            var exit = await CliApplication.ExecuteAsync(command, output, stop.Token);
            Assert.True(exit == (missingUploader ? 12 : 0), output.ToString());
            using var result = JsonDocument.Parse(output.ToString());
            if (upload) Assert.Equal(missingUploader ? "Failed" : "Succeeded", result.RootElement.GetProperty("upload").GetString());
            var saved = upload ? result.RootElement.GetProperty("run") : result.RootElement;
            var details = saved.GetProperty("details");
            Assert.Equal("GoalSatisfied", saved.GetProperty("code").GetString());
            Assert.True(details.GetProperty("postProcessingComplete").GetBoolean());
            Assert.True(File.Exists(Path.Combine(details.GetProperty("artifactDirectory").GetString()!, "result.json")));
            Assert.True(IsExited(int.Parse(File.ReadAllText(Path.Combine(root, "pid")))));
            if (product is not null)
            {
                var attempt = Assert.Single(buildState.GetDirectories(), d => d.Name != "cache");
                Assert.True(File.Exists(Path.Combine(attempt.FullName, mode == "build-deploy-test" ? "deployed" : "output", product)));
            }
        }
        finally { buildState.Delete(true); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PipelineInvalidIosTargetHasNoRunOrCredentialDependency(bool wrongDevice)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = (await PipelineInputs()).ToList();
        foreach (var opt in new[] { "--executable", "--executable-sha256", "--working-directory" })
            args.RemoveRange(args.IndexOf(opt), 2);
        while (args.Contains("--argument")) args.RemoveRange(args.IndexOf("--argument"), 2);
        var env = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "environment.json")))!;
        var device = Guid.NewGuid();
        var profile = Path.Combine(root, "network.json");
        File.WriteAllText(profile, JsonSerializer.Serialize(new { device, trustedIsolatedLan = true,
            endpoint = env["connection"]!["endpoint"]!.GetValue<string>(), build = env["buildId"]!.GetValue<string>() }));
        args.AddRange(["--network-profile", profile]);
        var runs = Directory.CreateDirectory(Path.Combine(root, "runs"));
        args[args.IndexOf("--output-root") + 1] = runs.FullName;
        using var output = new StringWriter();
        var app = Directory.CreateDirectory(Path.Combine(root, "game.app")).FullName;
        var deployment = new PipelineIosTarget(wrongDevice ? Guid.NewGuid() : device, app,
            wrongDevice ? "example.game" : "invalid bundle", new(root, Path.Combine(app, "game"), new string('a', 64), null));
        Assert.Equal(2, await ObservationRunCommand.ExecuteAsync(args.ToArray(), output, TextWriter.Null, true, default, deployment: deployment));
        Assert.Contains("InvalidRuntimeProfile", output.ToString());
        Assert.Empty(runs.GetFileSystemInfos());
    }
    [Fact]
    public async Task Compact_start_entrypoint_omits_only_timing_diagnostics_and_retains_real_result()
    {
        if (!OperatingSystem.IsWindows()) return;
        int port = Port(); var args = await Inputs("success", port); RunStartIdentity? start = null;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25)); using var output = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteWithRunAdmissionAsync(args, output, TextWriter.Null,
            (info, _) => { start = info; return true; }, stop.Token, includeTimingDiagnostics: false));
        Assert.NotNull(start); using var result = JsonDocument.Parse(output.ToString());
        var details = result.RootElement.GetProperty("details");
        Assert.Equal("Passed", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(start.RunId, details.GetProperty("runId").GetString());
        Assert.True(details.GetProperty("postProcessingComplete").GetBoolean());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("observationTiming").ValueKind);
        Assert.Equal(JsonValueKind.Null, details.GetProperty("lifecycleTiming").ValueKind);
        Assert.Equal(ResultReadState.Verified, (await RunArtifactReader.ReadResultAsync(details.GetProperty("artifactDirectory").GetString()!,
            new(8 * 1024 * 1024, 8 * 1024 * 1024, 10000, 65536))).State);
        Assert.True(IsExited(int.Parse(await File.ReadAllTextAsync(Path.Combine(root, "pid")))));
        using var listener = new TcpListener(IPAddress.Loopback, port); listener.Start();
    }

    [Theory]
    [InlineData("deny", 2)] [InlineData("throw", 2)] [InlineData("cancel-inside", 4)] [InlineData("cancel-before", 4)]
    public async Task Start_admission_refusal_fault_and_cancellation_acquire_no_game_or_Gua_artifacts(string mode, int expected)
    {
        if (!OperatingSystem.IsWindows()) return; // Native fixture coverage is Windows-only.
        int port = Port(); var args = await Inputs("success", port); int calls = 0;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25)); if (mode == "cancel-before") stop.Cancel();
        using var output = new StringWriter(); using var diagnostics = new StringWriter();
        int exit = await CliApplication.ExecuteWithRunAdmissionAsync(args, output, diagnostics, (_, _) =>
        {
            calls++;
            if (mode == "throw") throw new IOException("private-fixture-exception");
            if (mode == "cancel-inside") stop.Cancel();
            return mode == "cancel-inside";
        }, stop.Token);
        Assert.Equal(expected, exit); Assert.Equal(mode == "cancel-before" ? 0 : 1, calls);
        Assert.False(File.Exists(Path.Combine(root, "pid")));
        Assert.Empty(Directory.GetFiles(root, "run.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(root, "result.json", SearchOption.AllDirectories));
        Assert.Empty(Directory.GetFiles(root, "manifest.json", SearchOption.AllDirectories));
        Assert.DoesNotContain("private-fixture-exception", output.ToString() + diagnostics);
        using var listener = new TcpListener(IPAddress.Loopback, port); listener.Start();
    }

    [Theory]
    [InlineData("success", 0)]
    [InlineData("timeout", 3)]
    [InlineData("cancel", 4)]
    [InlineData("delayed", 0)]
    [InlineData("ambiguous-one", 2)]
    [InlineData("ambiguous-any", 0)]
    [InlineData("ambiguous-all", 3)]
    [InlineData("ambiguous-none", 3)]
    [InlineData("zero-true", 0)]
    [InlineData("zero-false", 1)]
    [InlineData("point-success", 0)]
    [InlineData("point-failure", 1)]
    [InlineData("limit-1", 1)]
    [InlineData("limit-1.0", 1)]
    [InlineData("limit-1e0", 1)]
    [InlineData("partial-exists", 1)]
    [InlineData("partial-any", 1)]
    [InlineData("partial-one", 2)]
    [InlineData("partial-all", 0)]
    [InlineData("partial-countEquals", 0)]
    [InlineData("property-hold", 0)]
    [InlineData("property-mixed", 0)]
    [InlineData("property-mismatch", 2)]
    [InlineData("capacity", 11)]
    public async Task Actual_owned_native_bridge_uses_runner_result_trace_and_cleanup(string mode, int expected)
    {
        if (!OperatingSystem.IsWindows())
        {
            using var unavailable = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["run", "--mode", "observe", "--json"], unavailable));
            Assert.Contains("WindowsRuntimeRequired", unavailable.ToString()); return;
        }
        // The real file and native process share cleanup with six other stages.
        // LatePrimarySavePreservesFailureAndRelease covers the 3 s / 8 limit.
        var args = await Inputs(mode, Port(), cleanupMilliseconds: 8000);
        using var output = new StringWriter();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var task = mode == "success" ? RunStartAssertions.ExecuteAsync(args, output, cancellation.Token)
            : CliApplication.ExecuteAsync(args, output, cancellation.Token);
        if (mode == "delayed")
        {
            // Acknowledge a real saved false snapshot; never synthesize observation data.
            static bool FalseSnapshot(string path)
            {
                try
                {
                    return JsonNode.Parse(File.ReadAllText(path))?["Reads"] is JsonArray reads &&
                        reads.Any(read => read?["Value"]?["value"] is JsonValue scalar && scalar.TryGetValue<bool>(out var value) && !value);
                }
                catch (IOException) { return false; }
                catch (JsonException) { return false; }
            }
            while (!task.IsCompleted)
            {
                if (Directory.GetFiles(root, "*.json", SearchOption.AllDirectories)
                    .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "snapshots").Any(FalseSnapshot))
                { await File.WriteAllTextAsync(Path.Combine(root, "pid.false-observed"), "observed"); break; }
                await Task.Delay(10);
            }
        }
        if (mode == "cancel")
        {
            var deadline = Stopwatch.StartNew();
            while (!Directory.GetFiles(root, "primary.json", SearchOption.AllDirectories).Any() && !task.IsCompleted && deadline.Elapsed < TimeSpan.FromMilliseconds(1000))
                await Task.Delay(10);
            cancellation.Cancel();
        }
        var exit = await task;
        await File.WriteAllTextAsync(Path.Combine(root, "command.json"), output.ToString());
        Assert.True(expected == exit, $"Expected {expected}; got {exit}: {output}");
        using var result = JsonDocument.Parse(output.ToString());
        var details = result.RootElement.GetProperty("details");
        if (mode is "ambiguous-one" or "property-mismatch" or "partial-one") Assert.Equal("ObservationContractViolation", result.RootElement.GetProperty("code").GetString());
        if (mode is "point-failure" or "partial-exists" or "partial-any" || mode.StartsWith("limit-", StringComparison.Ordinal))
            Assert.Equal("FailureCondition", result.RootElement.GetProperty("code").GetString());
        if (mode == "zero-false") Assert.Equal("ActionsExhausted", result.RootElement.GetProperty("code").GetString());
        if (mode == "cancel")
        {
            // Existing Runner cancellation skips diagnostics, records that debt,
            // and still owes exact owned resource/process release.
            Assert.False(details.GetProperty("postProcessingComplete").GetBoolean());
            Assert.Contains("DiagnosticsFailed", details.GetProperty("postProcessing").EnumerateArray().Select(x => x.GetString()));
            Assert.DoesNotContain("ResourceReleaseUnconfirmed", details.GetProperty("postProcessing").EnumerateArray().Select(x => x.GetString()));
        }
        else if (mode == "capacity")
        {
            Assert.Equal("Passed", result.RootElement.GetProperty("status").GetString());
            Assert.Equal("GoalSatisfied", result.RootElement.GetProperty("code").GetString());
            Assert.False(details.GetProperty("postProcessingComplete").GetBoolean());
        }
        else Assert.True(details.GetProperty("postProcessingComplete").GetBoolean(), output.ToString());
        if (mode != "capacity") Assert.Equal("None", details.GetProperty("persistence").GetString());
        int pid = int.Parse(await File.ReadAllTextAsync(Path.Combine(root, "pid")));
        Assert.Equal(pid, details.GetProperty("ownedProcessId").GetInt32());
        Assert.True(IsExited(pid), "The exact owned process must be gone before returning the Run result.");
        var directory = details.GetProperty("artifactDirectory").GetString()!;
        using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "run.json")));
        if (mode is "property-hold" or "property-mixed")
        {
            var points = details.GetProperty("checkpoints");
            Assert.Equal("Reached", points[0].GetProperty("status").GetString());
            var reach = Assert.Single(points[0].GetProperty("reaches").EnumerateArray());
            Assert.True(reach.GetProperty("conditionMilliseconds").GetDouble() >= 100);
            Assert.Equal(JsonValueKind.Null, reach.GetProperty("previousActionNumber").ValueKind);
            Assert.Equal(mode == "property-hold" ? 1 : 4, reach.GetProperty("traceObservationIds").GetArrayLength());
            Assert.False(reach.GetProperty("traceReferencesIncomplete").GetBoolean());
            Assert.Equal("NotReached", points[1].GetProperty("status").GetString());
            Assert.Empty(Directory.GetFiles(directory, "recording.json", SearchOption.AllDirectories));
        }
        var inputs = metadata.RootElement.GetProperty("inputs").EnumerateArray().ToArray();
        var runtime = inputs.Single(x => x.GetProperty("name").GetString() == "effective-runtime");
        var provenance = metadata.RootElement.GetProperty("settings").EnumerateArray()
            .ToDictionary(s => s.GetProperty("name").GetString()!);
        Assert.Equal("scenario-environment-minimum", provenance["maxDurationMilliseconds"].GetProperty("source").GetString());
        Assert.Equal(runtime.GetProperty("document").GetProperty("limits").GetProperty("MaxDurationMilliseconds").GetRawText(),
            provenance["maxDurationMilliseconds"].GetProperty("value").GetString());
        Assert.Equal("environment", provenance["limits"].GetProperty("source").GetString());
        Assert.Equal("default-off", provenance["recordVideo"].GetProperty("source").GetString());
        Assert.Equal("NotRequested", details.GetProperty("video").GetProperty("state").GetString());
        Assert.False(Directory.Exists(Path.Combine(directory, "video")));
        var versions = metadata.RootElement.GetProperty("versions");
        Assert.Equal(CliApplication.Version, versions.GetProperty("Gua.Playtest.Cli").GetString());
        Assert.Equal(Environment.Version.ToString(), versions.GetProperty("dotnet").GetString());
        var sourceEnvironment = inputs.Single(x => x.GetProperty("name").GetString() == "environment");
        Assert.Equal(sourceEnvironment.GetProperty("sha256").GetString(), runtime.GetProperty("document").GetProperty("sourceEnvironmentCopySha256").GetString());
        Assert.Equal(runtime.GetProperty("sha256").GetString(), metadata.RootElement.GetProperty("identity").GetProperty("environmentSha256").GetString());
        Assert.Equal(runtime.GetProperty("sha256").GetString(), details.GetProperty("effectiveEnvironmentSha256").GetString());
        var limits = new ArtifactLimits(8 * 1024 * 1024, 8 * 1024 * 1024, 10000, 65536);
        if (mode == "capacity")
        {
            Assert.Contains("ArtifactFailed", await File.ReadAllTextAsync(Path.Combine(directory, "result.json")));
            return;
        }
        Assert.Equal(ResultReadState.Verified, (await RunArtifactReader.ReadResultAsync(directory, limits)).State);
        var trace = Directory.GetFiles(directory, "manifest.json", SearchOption.AllDirectories).Single();
        Assert.True(GuaTraceReader.Read(Path.GetDirectoryName(trace)!).Manifest.Finalized);
        if (mode == "delayed")
        {
            var values = Directory.GetFiles(Path.Combine(Path.GetDirectoryName(trace)!, "snapshots"))
                .Select(file => JsonNode.Parse(File.ReadAllText(file))!["Reads"]!.AsArray())
                .SelectMany(reads => reads).Where(read => read?["Value"] is not null)
                .Select(read => read!["Value"]!["value"]!.GetValue<bool>()).ToArray();
            Assert.Contains(false, values); Assert.Contains(true, values);
        }
        var primaryPath = Assert.Single(Directory.GetFiles(directory, "primary.json"));
        using var primary = JsonDocument.Parse(await File.ReadAllBytesAsync(primaryPath));
        var saved = primary.RootElement.GetProperty("result");
        Assert.Equal(result.RootElement.GetProperty("status").GetString(), saved.GetProperty("status").GetString());
        Assert.Equal(result.RootElement.GetProperty("code").GetString(), saved.GetProperty("cause").GetProperty("reason").GetString());
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Unsafe_actions_and_wrong_image_hash_refuse_before_launch(bool wrongHash)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = await Inputs(wrongHash ? "success" : "actions", Port(), wrongHash);
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(args, output));
        Assert.Contains(wrongHash ? "RuntimeBuildHashMismatch" : "ObservationOnlyCapabilityUnavailable", output.ToString());
        Assert.False(File.Exists(Path.Combine(root, "pid")));
        Assert.Empty(Directory.GetFiles(root, "run.json", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("point-denied")]
    [InlineData("point-unsupported-hold")]
    public async Task Unapproved_target_even_in_any_and_unsupported_hold_refuse_before_launch(string mutation)
    {
        if (!OperatingSystem.IsWindows()) return;
        var args = await Inputs(mutation, Port());
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(args, output));
        Assert.Contains("ObservationOnlyCapabilityUnavailable", output.ToString());
        Assert.False(File.Exists(Path.Combine(root, "pid")));
    }
    [Fact]
    public async Task An_unrelated_listener_cannot_attest_the_launched_image_or_be_terminated()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var args = await Inputs("success", port);
        using var output = new StringWriter();
        Assert.Equal(1, await CliApplication.ExecuteAsync(args, output));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("ExecutionError", result.RootElement.GetProperty("code").GetString());
        Assert.Equal("Preparation", result.RootElement.GetProperty("details").GetProperty("phase").GetString());
        // The foreign listener remains owned by this test. A reachable port is never a build attestation.
        using var peer = new TcpClient(); await peer.ConnectAsync(IPAddress.Loopback, port);
        Assert.True(listener.Pending());
        // A foreign owner can be rejected before the managed child reaches its marker write.
        var pid = result.RootElement.GetProperty("details").GetProperty("ownedProcessId").GetInt32();
        Assert.True(IsExited(pid));
    }
}
