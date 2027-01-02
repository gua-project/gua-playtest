using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CliEntryTests
{
    private static string Repository
    {
        get
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "Gua.Playtest.slnx"))) return directory.FullName;
            throw new InvalidOperationException("RepositoryUnavailable");
        }
    }
    private static string Fixture(string file) => Path.Combine(Repository, "fixtures", "contracts", file);
    // Avoid macOS /var -> /private/var links: private managed storage rejects linked paths.
    private static DirectoryInfo PrivateRoot() => Directory.CreateDirectory(Path.Combine(Repository, "TestResults", "cli-private-" + Guid.NewGuid().ToString("N")));

    [Theory]
    [InlineData("1e308")]
    [InlineData("\"\\ud800\"")]
    public async Task ScenarioCheckpointInvalidTypedValueKeepsItsLocation(string badValue)
    {
        var root = PrivateRoot();
        try
        {
            var path = Path.Combine(root.FullName, "PRIVATE_PATH.json");
            var text = (await File.ReadAllTextAsync(Fixture("treasure.json")))
                .Replace("\"value\": \"C\"", "\"value\": " + badValue, StringComparison.Ordinal)
                .Replace("chest-C", "PRIVATE_ID", StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, text);
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(
                ["validate", "--json", "--allow-root", root.FullName, path], stdout, stderr));
            using var response = JsonDocument.Parse(stdout.ToString());
            Assert.Equal("Invalid", response.RootElement.GetProperty("status").GetString());
            Assert.Equal("CheckpointConditionInvalid", response.RootElement.GetProperty("code").GetString());
            var details = response.RootElement.GetProperty("details");
            Assert.Equal("/checkpoints/2/condition", details.GetProperty("pointer").GetString());
            Assert.False(string.IsNullOrWhiteSpace(details.GetProperty("message").GetString()));
            Assert.DoesNotContain("PRIVATE", stdout.ToString() + stderr);
            Assert.DoesNotContain(badValue, stdout.ToString() + stderr);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScenarioCheckpointValidateReportsTheItemAndReasonWithoutEchoingInput(bool json)
    {
        var root = PrivateRoot();
        try
        {
            foreach (var (file, code, pointer) in new[]
            {
                ("duplicate-checkpoint.json", "DuplicateCheckpointId", "/checkpoints/1/id"),
                ("treasure.yaml", "TypeMismatch", "/checkpoints/2/condition")
            })
            {
                var path = Path.Combine(root.FullName, "PRIVATE_PATH" + Path.GetExtension(file));
                var text = await File.ReadAllTextAsync(Fixture(file));
                text = text.Replace("chest-A", "PRIVATE_ID", StringComparison.Ordinal)
                    .Replace("type: string, value: C", "type: bool, value: true", StringComparison.Ordinal);
                await File.WriteAllTextAsync(path, text);
                using var stdout = new StringWriter();
                using var stderr = new StringWriter();
                string[] args = ["validate", "--allow-root", root.FullName, path];
                Assert.Equal(2, await CliApplication.ExecuteAsync(json ? ["--json", .. args] : args, stdout, stderr));
                Assert.DoesNotContain("PRIVATE", stdout.ToString() + stderr);
                Assert.DoesNotContain(root.FullName, stdout.ToString() + stderr);
                Assert.Contains(code, stderr.ToString());
                if (json)
                {
                    using var response = JsonDocument.Parse(stdout.ToString());
                    Assert.Equal("Invalid", response.RootElement.GetProperty("status").GetString());
                    Assert.Equal(code, response.RootElement.GetProperty("code").GetString());
                    var details = response.RootElement.GetProperty("details");
                    Assert.Equal(pointer, details.GetProperty("pointer").GetString());
                    Assert.False(string.IsNullOrWhiteSpace(details.GetProperty("message").GetString()));
                }
                else Assert.Contains(pointer, stderr.ToString());
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedPlanValidationPreservesExitFourBeforePublication(bool create)
    {
        var root = PrivateRoot();
        try
        {
            using var cancellation = new CancellationTokenSource();
            var calls = 0;
            async ValueTask<StaticValidationReport> Interrupt(string input, IEnumerable<string> roots, CancellationToken token)
            {
                calls++; cancellation.Cancel();
                return await new StaticContractValidator(roots).ValidateFileAsync(input, token);
            }
            var plan = create ? "" : await new Gua.Playtest.Runner.Planning.PlanManager(root.FullName, new PersistenceRedactor([], []))
                .CreateAsync(Fixture("scenario.json"), Fixture("recording.json"), [Path.GetDirectoryName(Fixture("scenario.json"))!], "recorded");
            var original = Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            string[] args = create
                ? ["plan", "create", "--managed-root", root.FullName, "--allow-root", Path.GetDirectoryName(Fixture("scenario.json"))!,
                    "--scenario", Fixture("scenario.json"), "--recording", Fixture("recording.json"), "--timing", "recorded"]
                : ["plan", "accept", "--managed-root", root.FullName, "--plan", plan,
                    "--trial", new string('a', 32), "--approve", "--approve-expectations"];
            using var output = new StringWriter(); using var diagnostics = new StringWriter();
            Assert.Equal(4, await OfflineCommands.ExecuteAsync(args, output, diagnostics, true, cancellation.Token, Interrupt));
            Assert.Equal(1, calls);
            Assert.Contains("CommandInterrupted", output.ToString());
            Assert.Equal(original.Keys.Order(), Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories).Order());
            foreach (var (path, bytes) in original) Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(ResultStatus.Passed, RunReason.GoalSatisfied, RunOrigin.Condition, 0)]
    [InlineData(ResultStatus.Failed, RunReason.FailureCondition, RunOrigin.Condition, 1)]
    [InlineData(ResultStatus.Invalid, RunReason.InvalidContract, RunOrigin.Contract, 2)]
    [InlineData(ResultStatus.TimedOut, RunReason.MaxDuration, RunOrigin.Budget, 3)]
    [InlineData(ResultStatus.Aborted, RunReason.Cancelled, RunOrigin.User, 4)]
    [InlineData(ResultStatus.Unverified, RunReason.ExplorationFinished, RunOrigin.Planner, 5)]
    [InlineData(ResultStatus.Failed, RunReason.ExecutionError, RunOrigin.Runner, 10)]
    public async Task RunDisplayReusesOutcomeAndPersistenceExitsWithoutHidingPrimary(ResultStatus status, RunReason reason, RunOrigin origin, int expected)
    {
        var primary = new PrimaryResult(status, new(reason, RunPhase.Execution, origin));
        foreach (var cleanup in new PostProcessingReason?[] { null, PostProcessingReason.InputReleaseUnconfirmed,
                     PostProcessingReason.ResourceReleaseUnconfirmed, PostProcessingReason.Cancelled })
        foreach (var storageFailed in new[] { false, true })
        {
            var outcome = new RunOutcome(primary, [], cleanup is { } issue ? [new(issue)] : [], []);
            var persistence = new PersistenceResult(storageFailed ? PersistenceFailure.InvalidEvidence : PersistenceFailure.None);
            using var output = new StringWriter(); using var error = new StringWriter();
            var actual = await CliApplication.WriteRunResultAsync(outcome, persistence, output, error, true);
            var incomplete = storageFailed || cleanup is PostProcessingReason.InputReleaseUnconfirmed or PostProcessingReason.ResourceReleaseUnconfirmed;
            Assert.Equal(expected == 0 && incomplete ? 11 : expected, actual);
            using var result = JsonDocument.Parse(output.ToString());
            Assert.Equal(status.ToString(), result.RootElement.GetProperty("status").GetString());
            Assert.Equal(reason.ToString(), result.RootElement.GetProperty("code").GetString());
            var details = result.RootElement.GetProperty("details");
            Assert.Equal(!incomplete, details.GetProperty("postProcessingComplete").GetBoolean());
            var reasons = details.GetProperty("postProcessing").EnumerateArray().Select(x => x.GetString()).ToArray();
            if (cleanup is { } recorded) Assert.Contains(recorded.ToString(), reasons);
            Assert.Equal(storageFailed, reasons.Contains("ArtifactFailed"));
            using var text = new StringWriter();
            Assert.Equal(actual, await CliApplication.WriteRunResultAsync(outcome, persistence, text, TextWriter.Null, false));
            Assert.StartsWith($"{status}: {reason}", text.ToString());
            foreach (var rendered in new[] { text.ToString(), error.ToString() })
            {
                Assert.Equal(incomplete, rendered.Contains("PostProcessingIncomplete", StringComparison.Ordinal));
                if (!incomplete) continue;
                if (storageFailed) Assert.Contains("InvalidEvidence", rendered);
                if (cleanup is not null and not PostProcessingReason.Cancelled) Assert.Contains(cleanup.ToString()!, rendered);
            }
        }
    }

    [Fact]
    public async Task JsonIsOneDocumentAndDiagnosticsAreSeparate()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["replay", "--json", "--set", "goal=true"], output, error));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("Invalid", result.RootElement.GetProperty("status").GetString());
        Assert.Equal("CommandArgumentsRequired", error.ToString().Trim());
        Assert.DoesNotContain("goal=true", output.ToString() + error);
        using var plain = new StringWriter();
        var emptyRegistry = new GameRegistry(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N")));
        Assert.Equal(2, await CliEntry.ExecuteAsync(["replay"], plain, TextWriter.Null, default, registry: emptyRegistry));
        Assert.Contains("GameNotFound", plain.ToString());
        Assert.StartsWith("Invalid:", plain.ToString());
    }

    [Theory]
    [InlineData("--help", "HelpShown", "help")]
    [InlineData("--version", "VersionShown", "version")]
    public async Task SuccessfulInformationJsonHasTheSameStatusCodeContract(string argument, string code, string detail)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync([argument, "--json"], output, error));
        using var document = JsonDocument.Parse(output.ToString());
        Assert.Equal("CommandSucceeded", document.RootElement.GetProperty("status").GetString());
        Assert.Equal(code, document.RootElement.GetProperty("code").GetString());
        Assert.True(document.RootElement.TryGetProperty(detail, out _)); Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("read", true)]
    [InlineData("write", false)]
    public async Task ReportRechecksCancellationAfterRealSynchronousGuaOperation(string cancelStage, bool incomplete)
    {
        var root = PrivateRoot();
        try
        {
            var trace = await Probe("trace", Path.Combine(root.FullName, "trace"));
            Assert.Equal(0, trace.Exit); var source = trace.Output.Trim();
            if (incomplete)
            {
                var manifestPath = Directory.GetFiles(source, "*manifest*.json").Single();
                var manifest = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
                Assert.NotNull(manifest["finalized"]); manifest["finalized"] = false;
                await File.WriteAllTextAsync(manifestPath, manifest.ToJsonString());
            }
            var before = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            using var cancellation = new CancellationTokenSource();
            using var output = new StringWriter(); using var error = new StringWriter();
            var html = Path.Combine(root.FullName, "report.html"); var observed = new List<string>();
            var exit = await OfflineCommands.ExecuteAsync(["report", "--allow-root", root.FullName, "--trace", source, "--output", html],
                output, error, true, cancellation.Token, reportBoundary: stage =>
                { observed.Add(stage); if (stage == cancelStage) cancellation.Cancel(); });
            Assert.Equal(4, exit); Assert.Contains(cancelStage, observed);
            using var document = JsonDocument.Parse(output.ToString());
            Assert.Equal("CommandInterrupted", document.RootElement.GetProperty("code").GetString());
            Assert.Equal(cancelStage == "write", File.Exists(html));
            foreach (var (path, bytes) in before) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("explore", "--scenario", "scenario.json")]
    [InlineData("replay", "--plan", "plan.json")]
    public async Task ValidInputsFailClosedWithoutRuntimeAndNeverBecomePassed(string command, string option, string file)
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync([command, "--json", "--allow-root", Path.GetDirectoryName(Fixture(file))!, option, Fixture(file),
            "--environment", Fixture("environment.json"), "--max-actions", "1000"], output, error));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal("ProductionRuntimeUnavailable", result.RootElement.GetProperty("code").GetString());
        var details = result.RootElement.GetProperty("details");
        Assert.False(details.GetProperty("runtimeVerified").GetBoolean());
        Assert.Equal(50, details.GetProperty("effective").GetProperty("maxActions").GetProperty("value").GetInt64());
        Assert.DoesNotContain("Purchase one item", output.ToString());
        Assert.DoesNotContain("ScenarioPassed", output.ToString());
        Assert.Equal("ProductionRuntimeUnavailable", error.ToString().Trim());
    }

    [Fact]
    public async Task StricterCeilingsIntersectionAndDenyPreserveGoalAndSourceBytes()
    {
        var validator = new StaticContractValidator([Path.GetDirectoryName(Fixture("scenario.json"))!]);
        var source = await validator.ValidateFileAsync(Fixture("scenario.json"));
        var environment = await validator.ValidateFileAsync(Fixture("environment.json"));
        var scenario = ((ScenarioDocument)source.Document!) with { Constraints = new(100000, 100, ["purchase", "forbidden"]) };
        var env = (EnvironmentDocument)environment.Document!;
        var before = source.Files.Values.Single().CopyBytes();
        var effective = EffectiveExecution.Resolve(scenario, env, 1000, 200000, ["purchase"]);
        Assert.Equal(50, effective.Limits.MaxActions);
        Assert.Equal(30000, effective.Limits.MaxDurationMilliseconds);
        Assert.Empty(effective.ActionIds);
        Assert.Equal(new EffectiveExecution.Ceiling(50, 100, 50, 1000), effective.MaxActions);
        Assert.False(effective.HostVerified);
        Assert.Same(((ScenarioDocument)source.Document!).Goal, scenario.Goal);
        Assert.Equal(before, source.Files.Values.Single().CopyBytes());
    }

    [Fact]
    public void DirectRestrictionsCannotChangeRegisteredJobsOrBecomeChildArguments()
    {
        string[] args = ["replay-run", "--max-actions", "2", "--deny-action", "click"];
        Assert.Throws<InvalidDataException>(() => ReplayRunCommand.Parse(args));
        Assert.Throws<InvalidDataException>(() => ReplayRunCommand.Parse([.. args, "--max-actions", "1"], true));
        Assert.Throws<InvalidDataException>(() => ObservationRunCommand.Parse(["explore", "--max-actions", "2", "--max-actions", "1"],
            true, false, scriptedTurns: true));
        var child = ReplayRunCommand.Parse(["replay-run", "--argument", "--deny-action"], true);
        Assert.False(child.ContainsKey("--deny-action"));
        Assert.Equal("--deny-action", Assert.Single(child["--argument"]));
    }

    [Theory]
    [InlineData("explore", "--scenario", "scenario.json")]
    [InlineData("replay", "--plan", "plan.json")]
    public async Task ExplicitTimePolicyIsNeverDowngradedAndLimitsDoNotBroadenPermissions(string command, string flag, string name)
    {
        var root = PrivateRoot();
        try
        {
            var path = Path.Combine(root.FullName, "environment.json");
            var env = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("environment.json")))!;
            env["timeControl"] = JsonNode.Parse("""{"mode":"step-based","stepTicks":10,"requiredScope":["gameLogic"]}""");
            await File.WriteAllTextAsync(path, env.ToJsonString());
            string[] args = [command, "--json", "--allow-root", root.FullName, "--allow-root", Path.GetDirectoryName(Fixture(name))!,
                flag, Fixture(name), "--environment", path, "--max-actions", "1", "--deny-action", "purchase"];
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(args, output));
            using var response = JsonDocument.Parse(output.ToString());
            var policy = response.RootElement.GetProperty("details").GetProperty("effective");
            Assert.Equal("step-based", policy.GetProperty("timeControl").GetProperty("mode").GetString());
            Assert.Equal(1, policy.GetProperty("maxActions").GetProperty("value").GetInt32());
            Assert.Empty(policy.GetProperty("actionIds").EnumerateArray());
            foreach (string[] extra in new string[][] { ["--time-mode", "real-time"], ["--deny-action", "purchase "], ["--max-duration-ms", "0"] })
            {
                using var denied = new StringWriter();
                Assert.Equal(2, await CliApplication.ExecuteAsync([.. args, .. extra], denied));
                using var rejection = JsonDocument.Parse(denied.ToString());
                Assert.Equal("Invalid", rejection.RootElement.GetProperty("status").GetString());
            }
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(@"\\unreachable.invalid\share\input.json")]
    [InlineData("//unreachable.invalid/share/input.json")]
    [InlineData(@"\\?\C:\input.json")]
    [InlineData(@"\\.\pipe\input")]
    public void PhysicalAuthorityRejectsNamespacesAtItsPureStringBoundary(string input)
        => Assert.Equal("LocalOnly", Assert.Throws<InvalidDataException>(() => ArtifactPathAuthority.LocalPath(input, "LocalOnly")).Message);

    [Theory]
    [InlineData("scenario.json", 2)]
    [InlineData("recording.json", 3)]
    public async Task HostFileAdmissionPrecedesEveryPlanReferenceRead(string rejected, int expectedCalls)
    {
        var root = PrivateRoot();
        try
        {
            foreach (var name in new[] { "scenario.json", "recording.json", "plan.json" }) File.Copy(Fixture(name), Path.Combine(root.FullName, name));
            // If opened first, this produces MalformedDocument instead of the authority refusal.
            await File.WriteAllTextAsync(Path.Combine(root.FullName, rejected), "not-json");
            var calls = new List<string>();
            var validator = new StaticContractValidator([root.FullName], path =>
            {
                calls.Add(Path.GetFileName(path));
                if (Path.GetFileName(path) == rejected) throw new IOException("PrivateAuthorityRefusal");
                return path;
            });
            var result = await validator.ValidateFileAsync(Path.Combine(root.FullName, "plan.json"));
            Assert.Equal("ReferenceUnreadable", result.Code);
            Assert.Equal(expectedCalls, calls.Count); Assert.Equal(rejected, calls[^1]);
            Assert.Empty(result.Files);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ReplayNestedCaseAliasesRemainBoundToPhysicalRoots()
    {
        var root = PrivateRoot();
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(root.FullName, "input"));
            var alias = Path.Combine(root.FullName, "INPUT"); var same = Directory.Exists(alias);
            if (!same) Directory.CreateDirectory(alias);
            foreach (var name in new[] { "scenario.json", "recording.json", "plan.json", "environment.json" })
            {
                File.Copy(Fixture(name), Path.Combine(input.FullName, name));
                if (!same) File.Copy(Fixture(name), Path.Combine(alias, name));
            }
            var planFile = Path.Combine(input.FullName, "plan.json");
            var plan = JsonNode.Parse(await File.ReadAllTextAsync(planFile))!;
            plan["scenario"]!["path"] = "../INPUT/scenario.json";
            plan["recording"]!["path"] = "../INPUT/recording.json";
            await File.WriteAllTextAsync(planFile, plan.ToJsonString());
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["replay", "--json", "--allow-root", input.FullName,
                "--plan", planFile, "--environment", Path.Combine(input.FullName, "environment.json")], output));
            using var result = JsonDocument.Parse(output.ToString());
            if (same) Assert.Equal("ProductionRuntimeUnavailable", result.RootElement.GetProperty("code").GetString());
            else Assert.NotEqual("ProductionRuntimeUnavailable", result.RootElement.GetProperty("code").GetString());
            Assert.DoesNotContain("ScenarioPassed", output.ToString());
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(@"\\unreachable.invalid\share\input.json")]
    [InlineData("//unreachable.invalid/share/input.json")]
    [InlineData(@"\\?\C:\input.json")]
    [InlineData(@"\\.\pipe\input")]
    public async Task SchemaAndStorageNamespacesAreRefusedWithoutTargetAccess(string input)
    {
        Assert.Equal("LocalStorageRequired", Assert.Throws<InvalidDataException>(() => ArtifactPathAuthority.LocalStorageRoot(input)).Message);
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["validate", "--json", "--gua-schema", "selector.schema.json", input], output, error));
        using var document = JsonDocument.Parse(output.ToString());
        Assert.Equal("document-unreadable", document.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("unreachable.invalid", output.ToString() + error);
    }

    [Fact]
    public async Task SavedReportRefusesRawOutputNamespaceBeforeNormalization()
    {
        var root = PrivateRoot();
        try
        {
            var trace = await Probe("trace", Path.Combine(root.FullName, "source"));
            Assert.Equal(0, trace.Exit); var source = trace.Output.Trim();
            var before = Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var destination = "//" + Path.Combine(root.FullName, "new.html").TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["report", "--json", "--allow-root", root.FullName,
                "--trace", source, "--output", destination], output));
            using var document = JsonDocument.Parse(output.ToString());
            Assert.Equal("ReportWriteRejected", document.RootElement.GetProperty("code").GetString());
            Assert.False(File.Exists(Path.Combine(root.FullName, "new.html")));
            foreach (var (path, bytes) in before) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PlanRefusesLocalDeviceAliasBeforeInputPublication()
    {
        var root = PrivateRoot();
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(root.FullName, "input"));
            foreach (var name in new[] { "scenario.json", "recording.json" }) File.Copy(Fixture(name), Path.Combine(input.FullName, name));
            var device = @"\\?\" + Path.Combine(input.FullName, "scenario.json");
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "create", "--json", "--managed-root", Path.Combine(root.FullName, "managed"),
                "--allow-root", input.FullName, "--scenario", device, "--recording", Path.Combine(input.FullName, "recording.json"), "--timing", "recorded"], output));
            using var document = JsonDocument.Parse(output.ToString());
            Assert.Empty(Directory.GetFiles(root.FullName, "plan.json", SearchOption.AllDirectories));
            using var managed = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "create", "--json", "--managed-root", @"\\?\" + Path.Combine(root.FullName, "managed"),
                "--allow-root", input.FullName, "--scenario", Path.Combine(input.FullName, "scenario.json"), "--recording", Path.Combine(input.FullName, "recording.json"),
                "--timing", "recorded"], managed));
            using var refused = JsonDocument.Parse(managed.ToString());
            Assert.Empty(Directory.GetFiles(root.FullName, "plan.json", SearchOption.AllDirectories));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("explore", false)]
    [InlineData("explore", true)]
    [InlineData("replay", false)]
    [InlineData("replay", true)]
    [InlineData("validate", false)]
    public async Task OfflineFileAliasesRequireActualIdentityBeforeValidation(string command, bool environmentAlias)
    {
        var root = PrivateRoot();
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(root.FullName, "input"));
            var names = new[] { "scenario.json", "recording.json", "plan.json", "environment.json" };
            foreach (var name in names) File.Copy(Fixture(name), Path.Combine(input.FullName, name));
            var alias = Path.Combine(root.FullName, "INPUT"); var same = Directory.Exists(alias);
            if (!same)
            {
                Directory.CreateDirectory(alias);
                foreach (var name in names) File.Copy(Fixture(name), Path.Combine(alias, name));
            }
            var before = Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var file = command == "replay" ? "plan.json" : "scenario.json";
            var args = new List<string> { command, "--json", "--allow-root", input.FullName };
            if (command != "validate") args.Add(command == "replay" ? "--plan" : "--scenario");
            args.Add(Path.Combine(environmentAlias ? input.FullName : alias, file));
            if (command != "validate") args.AddRange(["--environment", Path.Combine(environmentAlias ? alias : input.FullName, "environment.json")]);
            using var output = new StringWriter(); using var error = new StringWriter();
            Assert.Equal(command == "validate" && same ? 0 : 2, await CliApplication.ExecuteAsync(args.ToArray(), output, error));
            using var result = JsonDocument.Parse(output.ToString());
            var code = result.RootElement.GetProperty("code").GetString();
            if (same) Assert.Equal(command == "validate" ? "Valid" : "ProductionRuntimeUnavailable", code);
            else { Assert.NotEqual("Valid", code); Assert.NotEqual("ProductionRuntimeUnavailable", code); }
            Assert.DoesNotContain("ScenarioPassed", output.ToString());
            foreach (var (path, bytes) in before) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedReportSourceAndOutputParentAliasesRequireActualIdentity(bool outputParentAlias)
    {
        var root = PrivateRoot();
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(root.FullName, "input"));
            var trace = await Probe("trace", Path.Combine(input.FullName, "trace"));
            Assert.Equal(0, trace.Exit); Assert.Empty(trace.Error);
            var source = trace.Output.Trim();
            Directory.CreateDirectory(Path.Combine(input.FullName, "reports"));
            var alias = Path.Combine(root.FullName, "INPUT"); var same = Directory.Exists(alias);
            if (!same)
            {
                Directory.CreateDirectory(alias);
                foreach (var directory in Directory.GetDirectories(input.FullName, "*", SearchOption.AllDirectories))
                    Directory.CreateDirectory(Path.Combine(alias, Path.GetRelativePath(input.FullName, directory)));
                foreach (var file in Directory.GetFiles(input.FullName, "*", SearchOption.AllDirectories))
                    File.Copy(file, Path.Combine(alias, Path.GetRelativePath(input.FullName, file)));
            }
            var before = Directory.GetFiles(root.FullName, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            var aliasedSource = Path.Combine(alias, Path.GetRelativePath(input.FullName, source));
            var html = Path.Combine(outputParentAlias ? alias : input.FullName, "reports", "report.html");
            using var output = new StringWriter(); using var error = new StringWriter();
            Assert.Equal(same ? 0 : 2, await CliApplication.ExecuteAsync(["report", "--json", "--allow-root", input.FullName,
                "--trace", outputParentAlias ? source : aliasedSource, "--output", html], output, error));
            using var result = JsonDocument.Parse(output.ToString());
            if (same) { Assert.Equal("SavedTraceRead", result.RootElement.GetProperty("code").GetString()); Assert.True(File.Exists(html)); }
            else Assert.False(File.Exists(html));
            foreach (var (path, bytes) in before) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("validate")]
    [InlineData("explore")]
    [InlineData("replay")]
    [InlineData("report")]
    public async Task StaticEntryCanonicalizesLinksWithoutGrantingOutsideTargets(string command)
    {
        var root = PrivateRoot();
        var linked = Path.Combine(root.FullName, "linked"); var escape = Path.Combine(root.FullName, "escape");
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(root.FullName, "input"));
            var outside = Directory.CreateDirectory(Path.Combine(root.FullName, "outside"));
            var tracePaths = new Dictionary<string, string>();
            foreach (var directory in new[] { input, outside })
            {
                foreach (var name in new[] { "scenario.json", "recording.json", "plan.json", "environment.json" })
                    File.Copy(Fixture(name), Path.Combine(directory.FullName, name));
                if (command == "report")
                {
                    var trace = await Probe("trace", Path.Combine(directory.FullName, "trace"));
                    Assert.Equal(0, trace.Exit); Assert.Empty(trace.Error);
                    tracePaths[directory.FullName] = Path.GetRelativePath(directory.FullName, trace.Output.Trim());
                    Directory.CreateDirectory(Path.Combine(directory.FullName, "reports"));
                }
            }
            await CreateDirectoryLink(linked, input.FullName); await CreateDirectoryLink(escape, outside.FullName);
            string[] Arguments(string allowed, string entry, string suffix)
            {
                var args = new List<string> { command, "--json", "--allow-root", allowed };
                if (command == "report") args.AddRange(["--trace", Path.Combine(entry, tracePaths[entry == escape ? outside.FullName : input.FullName]),
                    "--output", Path.Combine(entry, "reports", suffix + ".html")]);
                else
                {
                    if (command != "validate") args.Add(command == "replay" ? "--plan" : "--scenario");
                    args.Add(Path.Combine(entry, command == "replay" ? "plan.json" : "scenario.json"));
                    if (command != "validate") args.AddRange(["--environment", Path.Combine(entry, "environment.json")]);
                }
                return args.ToArray();
            }
            foreach (var allowed in new[] { input.FullName, linked })
            {
                using var output = new StringWriter();
                Assert.Equal(command is "validate" or "report" ? 0 : 2,
                    await CliApplication.ExecuteAsync(Arguments(allowed, linked, allowed == linked ? "linked-root" : "physical-root"), output));
                using var result = JsonDocument.Parse(output.ToString());
                Assert.Equal(command == "validate" ? "Valid" : command == "report" ? "SavedTraceRead" : "ProductionRuntimeUnavailable",
                    result.RootElement.GetProperty("code").GetString());
            }
            using var rejected = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(Arguments(input.FullName, escape, "denied"), rejected));
            Assert.DoesNotContain("ProductionRuntimeUnavailable", rejected.ToString());
            Assert.DoesNotContain("SavedTraceRead", rejected.ToString());
            Assert.False(File.Exists(Path.Combine(outside.FullName, "reports", "denied.html")));
        }
        finally
        {
            if (Directory.Exists(linked)) Directory.Delete(linked);
            if (Directory.Exists(escape)) Directory.Delete(escape);
            root.Delete(true);
        }
    }

    internal static async Task CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "/c", "mklink", "/J", link, target }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(0, process.ExitCode); await stdout; await stderr;
    }

    [Fact]
    public async Task SchemaExportRejectsLinkedOutputBeforeCreatingAnyFiles()
    {
        var root = PrivateRoot();
        var link = Path.Combine(root.FullName, "export", "examples");
        try
        {
            var export = root.CreateSubdirectory("export");
            var outside = root.CreateSubdirectory("PRIVATE");
            await CreateDirectoryLink(link, outside.FullName);
            using var output = new StringWriter();
            using var error = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["schema", "export", "--json", "--output", export.FullName], output, error));
            Assert.Equal("SchemaExportFailed", JsonNode.Parse(output.ToString())!["code"]!.ToString());
            Assert.DoesNotContain(root.FullName, output.ToString() + error.ToString());
            Assert.Empty(outside.GetFileSystemInfos());
            Assert.Empty(export.GetFiles());
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            root.Delete(true);
        }
    }

    [Fact]
    public async Task PlanDispatchPreservesPinnedBytesAndRejectsForgedTrial()
    {
        var root = PrivateRoot();
        try
        {
            using var output = new StringWriter();
            var args = new[] { "plan", "create", "--json", "--managed-root", root.FullName, "--allow-root", Path.GetDirectoryName(Fixture("scenario.json"))!,
                "--scenario", Fixture("scenario.json"), "--recording", Fixture("recording.json"), "--timing", "recorded" };
            Assert.Equal(0, await CliApplication.ExecuteAsync(args, output));
            using var result = JsonDocument.Parse(output.ToString());
            var path = result.RootElement.GetProperty("details").GetProperty("plan").GetString()!;
            Assert.Equal(await File.ReadAllBytesAsync(Fixture("scenario.json")), await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(path)!, "scenario.json")));
            using var rejected = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", root.FullName, "--plan", path,
                "--trial", new string('a', 32), "--approve", "--approve-expectations"], rejected));
            Assert.Contains("PlanRejected", rejected.ToString());
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PlanCreateAuthorizesActualCaseAliasBeforeSnapshotValidation()
    {
        var root = PrivateRoot();
        try
        {
            var input = Directory.CreateDirectory(Path.Combine(root.FullName, "input"));
            foreach (var name in new[] { "scenario.json", "recording.json" }) File.Copy(Fixture(name), Path.Combine(input.FullName, name));
            var alias = Path.Combine(root.FullName, "INPUT"); var same = Directory.Exists(alias);
            if (!same)
            {
                Directory.CreateDirectory(alias);
                foreach (var name in new[] { "scenario.json", "recording.json" }) File.Copy(Fixture(name), Path.Combine(alias, name));
            }
            using var output = new StringWriter();
            Assert.Equal(same ? 0 : 2, await CliApplication.ExecuteAsync(["plan", "create", "--json", "--managed-root", Path.Combine(root.FullName, "managed"),
                "--allow-root", input.FullName, "--scenario", Path.Combine(alias, "scenario.json"), "--recording", Path.Combine(alias, "recording.json"), "--timing", "recorded"], output));
            if (same)
            {
                using var document = JsonDocument.Parse(output.ToString());
                var plan = document.RootElement.GetProperty("details").GetProperty("plan").GetString()!;
                Assert.Equal(await File.ReadAllBytesAsync(Fixture("scenario.json")), await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(plan)!, "scenario.json")));
            }
            else Assert.Empty(Directory.GetFiles(root.FullName, "plan.json", SearchOption.AllDirectories));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PlanPublicationRejectsReplacementAfterSecretSnapshot(bool replaceRecording)
    {
        var root = PrivateRoot();
        try
        {
            var scenario = Path.Combine(root.FullName, "scenario.json"); var recording = Path.Combine(root.FullName, "recording.json");
            File.Copy(Fixture("scenario.json"), scenario); File.Copy(Fixture("recording.json"), recording);
            var validator = new StaticContractValidator([root.FullName]);
            var scenarioSnapshot = await validator.ValidateFileAsync(scenario);
            var recordingSnapshot = await validator.ValidateRecordingFileAsync(recording);
            Assert.True(scenarioSnapshot.IsValid); Assert.True(recordingSnapshot.IsValid);
            var hashes = new PlanCommand.InputHashes("", scenarioSnapshot.Files.Values.Single().Sha256, recordingSnapshot.Files.Values.Single().Sha256);
            var replacement = JsonNode.Parse(await File.ReadAllTextAsync(replaceRecording ? recording : scenario))!;
            if (replaceRecording)
            {
                replacement["steps"]![0]!["action"] = "set_value";
                replacement["steps"]![0]!["sensitive"] = true;
                replacement["steps"]![0]!["secretKey"] = "new-unsupplied-key";
            }
            else replacement["goal"]!["objective"] = "changed Goal after validation";
            await File.WriteAllTextAsync(replaceRecording ? recording : scenario, replacement.ToJsonString());
            var managed = Path.Combine(root.FullName, "managed");
            using var output = new StringWriter();
            Assert.Equal(2, await PlanCommand.ExecuteAsync(["plan", "create", "--managed-root", managed, "--allow-root", root.FullName,
                "--scenario", scenario, "--recording", recording, "--timing", "recorded"], output,
                new PersistenceRedactor([], []), default, hashes));
            Assert.Contains("PlanRejected", output.ToString());
            Assert.Empty(Directory.GetFiles(managed, "plan.json", SearchOption.AllDirectories));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task AcceptanceRejectsChangedPlanBeforeReadingTrial()
    {
        var root = PrivateRoot();
        try
        {
            var manager = new Gua.Playtest.Runner.Planning.PlanManager(root.FullName, new PersistenceRedactor([], []));
            var plan = await manager.CreateAsync(Fixture("scenario.json"), Fixture("recording.json"), [Path.GetDirectoryName(Fixture("scenario.json"))!], "recorded");
            var snapshot = await new StaticContractValidator([root.FullName]).ValidateFileAsync(plan);
            var hash = snapshot.Files.Values.Single(f => f.CopyJson()["kind"]?.GetValue<string>() == "replayPlan").Sha256;
            await File.AppendAllTextAsync(plan, "\n ");
            var failure = await Assert.ThrowsAsync<InvalidDataException>(async () => await manager.AcceptAsync(plan, "missing-trial", true, true, default, hash));
            Assert.Equal("PlanInputChanged", failure.Message);
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(plan)!, "accepted.json")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task PlanResolvesOnlyExplicitRequiredSecretsAndRejectsMarkerBeforeCopy()
    {
        var root = PrivateRoot();
        var variable = "GUA_CLI_TEST_" + Guid.NewGuid().ToString("N");
        const string marker = "private-marker-cli-123";
        try
        {
            Environment.SetEnvironmentVariable(variable, marker);
            var scenario = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
            scenario["goal"]!["objective"] = marker;
            var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("recording.json")))!;
            recording["steps"]![0]!["secretKey"] = "login";
            recording["steps"]![0]!["sensitive"] = true;
            recording["steps"]![0]!["action"] = "set_value";
            var scenarioPath = Path.Combine(root.FullName, "scenario.json"); var recordingPath = Path.Combine(root.FullName, "recording.json");
            await File.WriteAllTextAsync(scenarioPath, scenario.ToJsonString()); await File.WriteAllTextAsync(recordingPath, recording.ToJsonString());
            using var output = new StringWriter(); using var error = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "create", "--json", "--managed-root", Path.Combine(root.FullName, "managed"),
                "--allow-root", root.FullName, "--scenario", scenarioPath, "--recording", recordingPath, "--timing", "recorded", "--secret-env", "login=" + variable], output, error));
            Assert.DoesNotContain(marker, output.ToString() + error);
            Assert.Contains("PlanRejected", output.ToString());
            Assert.Empty(Directory.GetFiles(root.FullName, "plan.json", SearchOption.AllDirectories));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); root.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PartialSecretResolutionFailureNeverPublishesKnownDiagnosticValues(bool oversized)
    {
        var root = PrivateRoot(); var first = "GUA_PARTIAL_" + Guid.NewGuid().ToString("N");
        var second = "GUA_LARGE_" + Guid.NewGuid().ToString("N");
        var marker = oversized ? "CommandInputRejected" : "SecretUnavailable";
        try
        {
            Environment.SetEnvironmentVariable(first, marker);
            if (oversized) Environment.SetEnvironmentVariable(second, new string('x', 32767));
            var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("recording.json")))!;
            var step = recording["steps"]![0]!; step["secretKey"] = "first"; step["sensitive"] = true; step["action"] = "set_value";
            var additional = step.DeepClone(); additional["secretKey"] = "second";
            ((JsonArray)recording["steps"]!).Add(additional);
            if (oversized)
            {
                var third = step.DeepClone(); third["secretKey"] = "third";
                ((JsonArray)recording["steps"]!).Add(third);
                var fourth = step.DeepClone(); fourth["secretKey"] = "fourth";
                ((JsonArray)recording["steps"]!).Add(fourth);
            }
            var file = Path.Combine(root.FullName, "recording.json"); await File.WriteAllTextAsync(file, recording.ToJsonString());
            var validation = await new StaticContractValidator([root.FullName]).ValidateRecordingFileAsync(file);
            Assert.True(validation.IsValid, validation.Code);
            var args = new List<string> { "plan", "create", "--json", "--managed-root", Path.Combine(root.FullName, "managed"),
                "--allow-root", root.FullName, "--scenario", Path.Combine(root.FullName, "scenario.json"), "--recording", file,
                "--timing", "recorded", "--secret-env", "first=" + first };
            File.Copy(Fixture("scenario.json"), Path.Combine(root.FullName, "scenario.json"));
            if (oversized) foreach (var key in new[] { "second", "third", "fourth" }) args.AddRange(["--secret-env", key + "=" + second]);
            using var output = new StringWriter(); using var error = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(args.ToArray(), output, error));
            Assert.DoesNotContain(marker, output.ToString() + error);
            Assert.Equal("{}", output.ToString().Trim());
            using var document = JsonDocument.Parse(output.ToString());
            Assert.Empty(Directory.GetFiles(root.FullName, "plan.json", SearchOption.AllDirectories));
        }
        finally { Environment.SetEnvironmentVariable(first, null); Environment.SetEnvironmentVariable(second, null); root.Delete(true); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PartialSecretFailureRetainsOneSafeJsonDocumentWhenInitialCandidatesCollide(bool whitespaceOnly, bool oversized)
    {
        var root = PrivateRoot();
        string[] secrets = whitespaceOnly ? ContainerOnlyPolicy() : ["{", "[", "n", "f", "t", "0", "1", "2"];
        if (oversized) secrets = secrets.Concat(new[] { new string(' ', 32767), new string(' ', 32767) }).ToArray();
        var variables = secrets.Select(_ => "GUA_JSON_" + Guid.NewGuid().ToString("N")).ToArray();
        try
        {
            var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("recording.json")))!;
            var template = recording["steps"]![0]!.DeepClone();
            template["sensitive"] = true; template["action"] = "set_value";
            var steps = (JsonArray)recording["steps"]!; steps.Clear();
            var args = new List<string> { "plan", "create", "--json", "--managed-root", Path.Combine(root.FullName, "managed"),
                "--allow-root", root.FullName, "--scenario", Path.Combine(root.FullName, "scenario.json"),
                "--recording", Path.Combine(root.FullName, "recording.json"), "--timing", "recorded" };
            for (var index = 0; index <= secrets.Length; index++)
            {
                var step = template.DeepClone(); step["secretKey"] = "key" + index; steps.Add(step);
                if (index == secrets.Length) continue; // Required final reference is deliberately unbound.
                Environment.SetEnvironmentVariable(variables[index], secrets[index]);
                args.AddRange(["--secret-env", "key" + index + "=" + variables[index]]);
            }
            File.Copy(Fixture("scenario.json"), Path.Combine(root.FullName, "scenario.json"));
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "recording.json"), recording.ToJsonString());
            using var output = new StringWriter(); using var error = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(args.ToArray(), output, error));
            Assert.NotEmpty(output.ToString());
            using var document = JsonDocument.Parse(output.ToString());
            foreach (var secret in secrets) Assert.DoesNotContain(secret, output.ToString() + error);
            Assert.Empty(Directory.GetFiles(root.FullName, "plan.json", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(root.FullName, "accepted.json", SearchOption.AllDirectories));
        }
        finally
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, null);
            root.Delete(true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentFreeJsonCanAvoidAllPrimitiveCandidatesAndEmptyString(bool whitespaceOnly)
    {
        string[] secrets = whitespaceOnly ? ContainerOnlyPolicy() : ["{", "[", "n", "f", "t", "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "\"\""];
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(2, await CommandOutput.WriteKnownFailureAsync(output, error, true, "Invalid", "SecretUnavailable", 2, secrets));
        Assert.NotEmpty(output.ToString());
        using var document = JsonDocument.Parse(output.ToString());
        foreach (var secret in secrets) Assert.DoesNotContain(secret, output.ToString() + error);
        var redactor = new PersistenceRedactor(secrets, []);
        var policyDocument = CommandOutput.PolicyFailureDocument(redactor);
        using var policy = JsonDocument.Parse(policyDocument);
        foreach (var secret in secrets) Assert.DoesNotContain(secret, policyDocument);
    }

    private static string[] ContainerOnlyPolicy()
        => new[] { "\"", "n", "f", "t", "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "{}", "[]" }
            .Concat(new[] { " ", "\t", "\r", "\n" }.SelectMany(space => new[] { "{" + space + "}", "[" + space + "]" })).ToArray();

    [Fact]
    public void ContentFreeJsonSearchRemainsBoundedAndRecognizesImpossiblePolicies()
    {
        var secrets = ContainerOnlyPolicy().Append(new string(' ', 65000)).ToArray();
        var redactor = new PersistenceRedactor(secrets, []);
        var elapsed = Stopwatch.StartNew();
        var value = redactor.CreateContentFreeJsonDocument();
        Assert.NotEmpty(value);
        using var document = JsonDocument.Parse(value);
        foreach (var secret in secrets) Assert.DoesNotContain(secret, value);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Empty(new PersistenceRedactor(["\"", "n", "f", "t", "0", "1", "2", "3", "4", "5", "6", "7", "8", "9", "{", "["], []).CreateContentFreeJsonDocument());
        var oversized = ContainerOnlyPolicy().Concat(new[] { new string(' ', 32767), new string(' ', 32767) }).ToArray();
        Assert.Throws<ArgumentException>(() => new PersistenceRedactor(oversized, []));
        var diagnostic = PersistenceRedactor.CreateContentFreeDiagnosticDocument(oversized);
        using var guarded = JsonDocument.Parse(diagnostic);
        foreach (var secret in oversized) Assert.DoesNotContain(secret, diagnostic);
    }

    [Fact]
    public async Task PartialSecretFailureBoundaryPreservesCancellationWithoutRevealingItsCode()
    {
        using var output = new StringWriter(); using var error = new StringWriter();
        Assert.Equal(4, await CommandOutput.WriteKnownFailureAsync(output, error, true, "Interrupted", "CommandInterrupted", 4, ["CommandInterrupted"]));
        Assert.DoesNotContain("CommandInterrupted", output.ToString() + error);
        using var document = JsonDocument.Parse(output.ToString());
    }

    [Fact]
    public async Task SavedReportDoesNotChangeSourceAndNeverOverwrites()
    {
        var root = Path.Combine(Repository, "TestResults", "cli-report-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var trace = await Probe("trace", Path.Combine(root, "trace"));
            Assert.Equal(0, trace.Exit); Assert.Empty(trace.Error);
            var source = trace.Output.Trim();
            var original = Directory.GetFiles(source, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
            var html = Path.Combine(root, "report.html");
            using var output = new StringWriter();
            Assert.Equal(0, await CliApplication.ExecuteAsync(["report", "--json", "--allow-root", root, "--trace", source, "--output", html], output));
            using var document = JsonDocument.Parse(output.ToString());
            Assert.Equal("CommandSucceeded", document.RootElement.GetProperty("status").GetString());
            var saved = await File.ReadAllBytesAsync(html);
            using var rejected = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["report", "--json", "--allow-root", root, "--trace", source, "--output", html], rejected));
            Assert.Contains("ReportOutputExists", rejected.ToString());
            Assert.Equal(saved, await File.ReadAllBytesAsync(html));
            using var nested = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["report", "--json", "--allow-root", root, "--trace", source, "--output", Path.Combine(source, "new.html")], nested));
            Assert.Contains("ReportOutputInsideSource", nested.ToString());
            var caseAlias = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileName(source).ToUpperInvariant());
            var sameDirectory = Directory.Exists(caseAlias);
            if (!sameDirectory) Directory.CreateDirectory(caseAlias);
            using var aliasResult = new StringWriter();
            var aliasOutput = Path.Combine(caseAlias, "alias-report.html");
            Assert.Equal(sameDirectory ? 2 : 0, await CliApplication.ExecuteAsync(["report", "--json", "--allow-root", root, "--trace", source, "--output", aliasOutput], aliasResult));
            if (sameDirectory)
            {
                Assert.Contains("ReportOutputInsideSource", aliasResult.ToString());
                Assert.False(File.Exists(aliasOutput));
            }
            Assert.Equal(original.Keys.Order(), Directory.GetFiles(source, "*", SearchOption.AllDirectories).Order());
            foreach (var (path, bytes) in original) Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GameChildReceivesLaunchSettingsWithoutPlannerCredentials()
    {
        var root = PrivateRoot();
        try
        {
            var result = await Probe("game-parent", Path.Combine(root.FullName, "child.json"));
            Assert.Equal(0, result.Exit);
            using var facts = JsonDocument.Parse(result.Output);
            Assert.True(facts.RootElement.GetProperty("ordinarySettings").GetBoolean());
            Assert.False(facts.RootElement.GetProperty("inheritedCredential").GetBoolean());
            Assert.False(facts.RootElement.GetProperty("overlaidCredential").GetBoolean());
            Assert.False(facts.RootElement.GetProperty("mixedCaseCredential").GetBoolean());
            Assert.True(facts.RootElement.GetProperty("parentRetained").GetBoolean());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task ActualNoisyChildCannotPolluteParentJsonOrStderr()
    {
        var result = await Probe("noisy-parent");
        Assert.Equal(0, result.Exit); Assert.True(string.IsNullOrEmpty(result.Error), $"Child stderr escaped ({result.Error.Length} chars)");
        using var document = JsonDocument.Parse(result.Output);
        Assert.Equal("NoisyChildIsolated", document.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Video_tool_timeout_interrupts_a_silent_pipe_and_releases_the_owned_process()
    {
        var root = PrivateRoot();
        var pid = Path.Combine(root.FullName, "process-id");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var (dotnet, dll) = ProbePaths();
        var operation = FfmpegVideoEncoder.ExecuteAsync(dotnet, root.FullName, 0, timeout.Token, dll, "build-child", pid);
        try
        {
            while (!File.Exists(pid) && !operation.IsCompleted) await Task.Delay(10, timeout.Token);
            if (operation.IsCompleted) await operation;
            using var child = Process.GetProcessById(int.Parse(File.ReadAllText(pid)));
            Assert.False(child.HasExited);
            timeout.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(8)));
            Assert.True(child.HasExited);
        }
        finally
        {
            timeout.Cancel();
            root.Delete(recursive: true);
        }
    }

    private static (string Dotnet, string Dll) ProbePaths()
    {
        var dotnet = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var dll = Path.Combine(Repository, "tests", "Gua.Playtest.ProcessProbe", "bin", configuration, "net10.0", "Gua.Playtest.ProcessProbe.dll");
        return (dotnet, dll);
    }

    private static async Task<(int Exit, string Output, string Error)> Probe(params string[] args)
    {
        var (dotnet, dll) = ProbePaths();
        var start = new ProcessStartInfo(dotnet) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Repository };
        start.ArgumentList.Add(dll); foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        return (process.ExitCode, await stdout, await stderr);
    }
}
