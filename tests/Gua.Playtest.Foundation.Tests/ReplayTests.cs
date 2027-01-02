using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Runner.Replay;
using Gua.Playtest.GuaIntegration;
using Gua.Runtime;
using Gua.Testing.Recording;
using System.Text.Json;
using Xunit;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Planning;
using Gua.Playtest.Cli;

namespace Gua.Playtest.Foundation.Tests;

// Gua worker reads block until the owner pump runs. Fixed physical deadlines must
// not compete with unrelated collections deliberately blocking thread-pool workers.
// The races inside each Replay test remain concurrent; no timeout is enlarged.
[CollectionDefinition("Replay owner timing", DisableParallelization = true)]
public sealed class ReplayOwnerTimingCollection { }

[Collection("Replay owner timing")]
public sealed class ReplayTests
{
    [Theory]
    [InlineData("scenario")]
    [InlineData("recording")]
    public async Task ManagedGraphRejectsSameByteReparseReferencesAfterGenuineTrial(string selected)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var directory = Path.GetDirectoryName(path)!;
        var nested = Directory.CreateDirectory(Path.Combine(directory, "inputs"));
        File.Move(Path.Combine(directory, selected + ".json"), Path.Combine(nested.FullName, selected + ".json"));
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        plan[selected]!["path"] = "inputs/" + selected + ".json";
        await File.WriteAllTextAsync(path, plan.ToJsonString());
        var id = await Trial(files, manager, path); // genuine full ReplayDriver/store trial before any link
        var sibling = Path.Combine(directory, "same-byte-sibling"); Directory.Move(nested.FullName, sibling);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var argument in new[] { "/c", "mklink", "/J", nested.FullName, sibling }) start.ArgumentList.Add(argument);
                using var child = System.Diagnostics.Process.Start(start)!;
                var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, child.ExitCode); await stdout; await stderr;
            }
            else Directory.CreateSymbolicLink(nested.FullName, sibling);
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", Path.Combine(files.Root, "managed"),
                "--plan", path, "--trial", id, "--approve", "--approve-expectations"], output));
            using var document = JsonDocument.Parse(output.ToString());
            Assert.False(File.Exists(Path.Combine(directory, "accepted.json")));
            await Assert.ThrowsAsync<InvalidDataException>(() => manager.IsAcceptedAsync(path).AsTask());
        }
        finally
        {
            if (Directory.Exists(nested.FullName)) Directory.Delete(nested.FullName);
            Directory.Move(sibling, nested.FullName);
        }
        Assert.False(await manager.IsAcceptedAsync(path));
    }
    [Theory]
    [InlineData("Accepted")]
    [InlineData("PlanAccepted")]
    public async Task PlanAcceptChecksCompleteResponseBeforePublishingAdoption(string secret)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        var redactor = new PersistenceRedactor([secret], []);
        bool ResponseAllowed(string reply)
        {
            using var document = JsonDocument.Parse(reply);
            var status = document.RootElement.GetProperty("status").GetString()!;
            var code = document.RootElement.TryGetProperty("code", out var value) ? value.GetString()! : "PlanAccepted";
            var result = CommandOutput.Serialize(status, code, document.RootElement);
            return redactor.Redact(result) == result;
        }
        using var output = new StringWriter();
        Assert.Equal(2, await PlanCommand.ExecuteAsync(["plan", "accept", "--managed-root", Path.Combine(files.Root, "managed"),
            "--plan", path, "--trial", id, "--approve", "--approve-expectations"], output, redactor,
            responseAllowed: ResponseAllowed));
        Assert.DoesNotContain(secret, output.ToString());
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json")));
        Assert.False(await manager.IsAcceptedAsync(path));
    }

    [Fact]
    public async Task PlanCancellationReplyAppliesPrivateSecretPolicy()
    {
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        using var output = new StringWriter();
        Assert.Equal(4, await PlanCommand.ExecuteAsync([], output, new PersistenceRedactor(["PlanInterrupted"], []), cancellation.Token));
        Assert.DoesNotContain("PlanInterrupted", output.ToString());
        using var document = JsonDocument.Parse(output.ToString());
    }

    [Fact]
    public async Task CliAcceptAuthorizesCaseAliasAndRejectsDistinctRootBeforeSnapshot()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        var aliasRoot = Path.Combine(files.Root, "MANAGED"); var same = Directory.Exists(aliasRoot);
        var directory = Path.Combine(aliasRoot, Path.GetFileName(Path.GetDirectoryName(path))!);
        var alias = Path.Combine(directory, "plan.json");
        if (!same)
        {
            Directory.CreateDirectory(directory);
            foreach (var name in new[] { "plan.json", "scenario.json", "recording.json" })
                File.Copy(Path.Combine(Path.GetDirectoryName(path)!, name), Path.Combine(directory, name));
        }
        var bytes = File.ReadAllBytes(path);
        using var output = new StringWriter();
        Assert.Equal(same ? 0 : 2, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", Path.Combine(files.Root, "managed"),
            "--plan", alias, "--trial", id, "--approve", "--approve-expectations"], output));
        Assert.Equal(same, await manager.IsAcceptedAsync(path)); Assert.Equal(bytes, File.ReadAllBytes(path));
        if (!same) Assert.False(File.Exists(Path.Combine(directory, "accepted.json")));
    }

    [Theory]
    [InlineData("Accepted", true)]
    [InlineData("PlanAccepted", true)]
    [InlineData("Accepted: PlanAccepted", false)]
    [InlineData("\n", true)]
    public async Task CliAdoptionPreflightsResolvedSecretAgainstEntireResponse(string secret, bool json)
    {
        using var files = new Fixture(steps: 1, gameInput: true, secretInput: true);
        var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        var variable = "GUA_TEST_REPLY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(variable, secret);
        try
        {
            using var output = new StringWriter(); using var diagnostics = new StringWriter();
            var args = new List<string> { "plan", "accept", "--managed-root", Path.Combine(files.Root, "managed"),
                "--plan", path, "--trial", id, "--approve", "--approve-expectations", "--secret-env", "input=" + variable };
            if (json) args.Add("--json");
            Assert.Equal(2, await CliApplication.ExecuteAsync(args.ToArray(), output, diagnostics));
            Assert.DoesNotContain(secret, output.ToString()); Assert.DoesNotContain(secret, diagnostics.ToString());
            if (json) { using var document = JsonDocument.Parse(output.ToString()); }
            Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json")));
            Assert.False(await manager.IsAcceptedAsync(path));
        }
        finally { Environment.SetEnvironmentVariable(variable, null); }
    }

    [Fact]
    public async Task CandidateResponsePolicyRunsBeforeDirectoryPublication()
    {
        using var files = new Fixture(); var redactor = new PersistenceRedactor(["PlanCandidateCreated"], []);
        var checkedCandidate = false;
        bool ResponseAllowed(string reply)
        {
            using var document = JsonDocument.Parse(reply);
            var status = document.RootElement.GetProperty("status").GetString()!;
            if (status == "Candidate") checkedCandidate = true;
            var code = document.RootElement.TryGetProperty("code", out var value) ? value.GetString()! : "PlanCandidateCreated";
            var result = CommandOutput.Serialize(status, code, document.RootElement);
            return redactor.Redact(result) == result;
        }
        var managed = Path.Combine(files.Root, "managed");
        var scenario = Path.Combine(files.Root, "scenario.json");
        var recording = Path.Combine(files.Root, "recording.json");
        using var output = new StringWriter();
        Assert.Equal(2, await PlanCommand.ExecuteAsync(["plan", "create", "--managed-root", managed, "--allow-root", files.Root,
            "--scenario", scenario, "--recording", recording, "--timing", "recorded"], output, redactor,
            responseAllowed: ResponseAllowed));
        Assert.DoesNotContain("PlanCandidateCreated", output.ToString());
        Assert.True(checkedCandidate);
        Assert.Empty(Directory.GetFiles(managed, "plan.json", SearchOption.AllDirectories));
    }
    private const string Assertion = """{"kind":"assertion","read":{"region":"standard","target":{"source":"ui","selector":{"id":{"value":"buy"}}},"field":"visible","valueType":{"type":"bool"}},"quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}""";
    private static ConditionObservationUnit Unit(bool value) => new([KeyValuePair.Create("$", new ConditionLeafObservation("source:epoch:scope", true,
        [new ConditionTargetObservation("source:epoch:buy", "{\"type\":\"bool\",\"value\":" + (value ? "true" : "false") + "}")], true))]);
    private sealed class Fixture : IDisposable
    {
        // Artifact storage rejects aliased roots. macOS /var temp is a symlink;
        // use the same physical test-output policy as ArtifactTests on every OS.
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "playtest-replay-" + Guid.NewGuid().ToString("N"));
        public string PlanPath => Path.Combine(Root, "plan.json");
        public Fixture(int steps = 2, string completion = "afterPlan", int[]? checkpoints = null, bool initial = false, bool failure = false, bool gameInput = false, int maxActions = 1000, bool secretInput = false)
        {
            Directory.CreateDirectory(Root);
            var scenario = new JsonObject
            {
                ["kind"] = "scenario", ["schemaVersion"] = 1, ["scenarioId"] = "purchase", ["definitionVersion"] = "v1", ["name"] = "purchase",
                ["goal"] = new JsonObject { ["objective"] = "purchase", ["success"] = JsonNode.Parse(Assertion) },
                ["constraints"] = new JsonObject { ["maxDurationMilliseconds"] = 10000, ["maxActions"] = maxActions }
            };
            if (failure) scenario["goal"]!["failure"] = JsonNode.Parse(Assertion);
            var recording = new JsonObject { ["schemaVersion"] = 1, ["steps"] = new JsonArray(Enumerable.Range(0, steps).Select(i => (JsonNode)new JsonObject
            {
                ["action"] = "click", ["target"] = new JsonObject { ["id"] = "buy" }, ["relativeMilliseconds"] = i,
                ["preRevision"] = i, ["postRevision"] = i + 1, ["sensitive"] = false
            }).ToArray()) };
            if (gameInput)
            {
                recording["schemaVersion"] = 2;
                for (var i = 0; i < steps; i++)
                {
                    var step = recording["steps"]![i]!.AsObject(); step.Remove("target");
                    step["action"] = "game_input"; step["operation"] = i == 0 ? "key_down" : "key_up";
                    step["relativeMilliseconds"] = 0; step["arguments"] = new JsonObject { ["code"] = "KeyA", ["leaseMs"] = 5000 };
                    if (secretInput) { step["operation"] = "text_input"; step["arguments"] = new JsonObject(); step["sensitive"] = true; step["secretKey"] = "input"; }
                }
            }
            File.WriteAllText(Path.Combine(Root, "scenario.json"), scenario.ToJsonString());
            File.WriteAllText(Path.Combine(Root, "recording.json"), recording.ToJsonString());
            var plan = new JsonObject
            {
                ["kind"] = "replayPlan", ["schemaVersion"] = 1, ["planId"] = "purchase-replay",
                ["scenario"] = Ref("scenario.json"), ["recording"] = Ref("recording.json"),
                ["timing"] = "conditionSynchronized", ["completion"] = completion,
                ["checkpoints"] = new JsonArray((checkpoints ?? []).Select(step => (JsonNode)new JsonObject
                { ["beforeStep"] = step, ["condition"] = JsonNode.Parse(Assertion), ["timeoutMilliseconds"] = 1000 }).ToArray())
            };
            if (initial) plan["initial"] = JsonNode.Parse(Assertion);
            File.WriteAllText(PlanPath, plan.ToJsonString());
        }
        public void SetOffsets(params long[] offsets)
        {
            var path = Path.Combine(Root, "recording.json");
            var recording = JsonNode.Parse(File.ReadAllText(path))!;
            for (int i = 0; i < offsets.Length; i++) recording["steps"]![i]!["relativeMilliseconds"] = offsets[i];
            File.WriteAllText(path, recording.ToJsonString());
            var plan = JsonNode.Parse(File.ReadAllText(PlanPath))!;
            plan["recording"] = Ref("recording.json");
            File.WriteAllText(PlanPath, plan.ToJsonString());
        }
        public void AddScenarioCheckpoint(bool recorded = false, bool timed = false)
        {
            var path = Path.Combine(Root, "scenario.json");
            var scenario = JsonNode.Parse(File.ReadAllText(path))!;
            var assertion = JsonNode.Parse(Assertion)!;
            scenario["checkpoints"] = new JsonArray(new JsonObject
            {
                ["id"] = "chest", ["name"] = "Chest", ["useForStagnation"] = true,
                ["condition"] = timed ? new JsonObject { ["kind"] = "time", ["forMilliseconds"] = 100, ["condition"] = assertion } : assertion
            });
            File.WriteAllText(path, scenario.ToJsonString());
            var plan = JsonNode.Parse(File.ReadAllText(PlanPath))!;
            plan["scenario"] = Ref("scenario.json");
            if (recorded) plan["timing"] = "recorded";
            File.WriteAllText(PlanPath, plan.ToJsonString());
        }
        private JsonObject Ref(string name) => new() { ["path"] = name, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Root, name)))) };
        public ValueTask<ResolvedReplay> Load() => ResolvedReplay.LoadAsync(PlanPath, [Root], new(10, 1000));
        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class Feed(IClock clock) : IReplayObservationFeed
    {
        public bool Goal = true, Failure, Checkpoint = true;
        public Action? OnCapture { get; set; }
        public Action? OnWait { get; set; }
        public Func<CancellationToken, ValueTask>? WaitForChange { get; set; }
        public ConditionObservationUnit? PointOverride { get; set; }
        public Func<ReplayObservation, ReplayObservation>? EnvelopeOverride { get; set; }
        public Func<CheckpointObservation>? Scenario { get; set; }
        public Func<PreparedCondition, CancellationToken, ValueTask>? BeforeCheckpointCapture { get; set; }
        public int CheckpointCaptures;
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            OnCapture?.Invoke();
            return ValueTask.FromResult(new RunObservation(clock.Elapsed, Unit(Goal), Unit(Failure)) { Checkpoints = Scenario?.Invoke() });
        }
        public async ValueTask<ReplayObservation> CaptureAsync(PreparedCondition point, CancellationToken token)
        { CheckpointCaptures++; if (BeforeCheckpointCapture is { } wait) await wait(point, token); var unit = new ReplayObservation(await CaptureAsync(token), PointOverride ?? Unit(Checkpoint)); return EnvelopeOverride?.Invoke(unit) ?? unit; }
        public ValueTask WaitForChangeAsync(CancellationToken token)
        {
            if (WaitForChange is { } wait) return wait(token);
            if (OnWait is { } wake) { wake(); return ValueTask.CompletedTask; }
            return new(Task.Delay(Timeout.InfiniteTimeSpan, token));
        }
    }
    private sealed class Playback : IReplayPlayback
    {
        public int Sends, Plays, Checks;
        public int? RejectAfter;
        public ReplayReceiptStatus Status = ReplayReceiptStatus.Succeeded;
        public ReplayReceipt? ReceiptOverride;
        public bool WrongWaitType;
        public bool PrivateRecheck;
        public bool Neutral = true, SkipSend, Duplicate, GuardTwice, OmitGuard;
        public Action? AfterPlayback;
        public Func<ReplayCheck>? PreflightOverride;
        public Func<bool>? ClockPolicy;
        public bool UsesSimulationClock => ClockPolicy?.Invoke() ?? false;
        public Action? OnSend { get; set; }
        public Func<CancellationToken, ValueTask>? BeforeResult { get; set; }
        public Func<CancellationToken, ValueTask>? BetweenSends { get; set; }
        public List<int> Order { get; } = [];
        public ReplayCheck Check(ReplayBatch batch, bool starting = true) { Checks++; return PreflightOverride is { } preflight ? preflight() : RejectAfter is { } at && Sends >= at ? ReplayCheck.PermissionDenied : ReplayCheck.Approved; }
        public async ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token)
        {
            Plays++;
            var prefix = 0;
            try
            {
            for (var i = 0; !SkipSend && i < batch.Count; i++)
            {
                if (WrongWaitType)
                    await calls.ReadAsync<bool>(() => throw new ReplayObservationTypeMismatchException(), token);
                var index = Duplicate ? 0 : i;
                await calls.SendAsync(index, beforeSend =>
                {
                    if (PrivateRecheck) throw new ReplayPrivateObservationException();
                    if (!OmitGuard) beforeSend(); if (GuardTwice) beforeSend();
                    Sends++; Order.Add(batch.BeforeStep + i); OnSend?.Invoke(); return new ReplaySend<bool>(true, true);
                }, token);
                prefix++;
                if (i == 0 && BetweenSends is { } between) await between(token);
            }
            }
            catch (ReplayDispatchClosedException) { return new(ReplayReceiptStatus.Succeeded, prefix, Neutral); }
            if (BeforeResult is { } wait) await wait(token);
            AfterPlayback?.Invoke();
            return ReceiptOverride ?? new(Status, batch.Count, Neutral);
        }
    }
    private static RunLimits Limits(long actions = 10, int duration = 10000) => new(TimeSpan.FromMilliseconds(duration), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), actions, 2, 1, 1024);
    private static async Task<ReplayOutcome> Run(ResolvedReplay replay, Feed feed, IReplayPlayback playback, IClock clock,
        OwnedCleanup? cleanup = null, long actions = 10, bool initial = true, CancellationToken token = default, IClock? conditionClock = null, Action<RunSession>? inspect = null,
        Func<RunSnapshot, CancellationToken, ValueTask<bool>>? confirmPrimary = null, RunArtifactStore? trialStore = null, int duration = 10000)
        => await new ReplayDriver().ExecuteAsync(replay, Limits(actions, duration), clock, conditionClock ?? clock, cleanup ?? new(), playback,
            async (run, _, cancellation) =>
            {
                inspect?.Invoke(run);
                var capture = run.ArmRunningBoundary(); var observation = await feed.CaptureAsync(cancellation);
                var boundary = capture.Certify(capture.RequestId, clock.Elapsed, observation, "fixture-synchronized", true);
                return new(new PreparedHost(boundary, feed, true), Unit(initial));
            }, token, confirmPrimary, trialStore);

    private static PlanManager Plans(Fixture files) => new(Path.Combine(files.Root, "managed"), new([], []));
    [Theory]
    [InlineData("scenario")]
    [InlineData("recording")]
    [InlineData("both")]
    [InlineData("root")]
    public async Task CandidateInputAuthorizationFollowsActualRootIdentity(string variant)
    {
        using var files = new Fixture(); var manager = Plans(files);
        var inputRoot = Path.Combine(files.Root, "Inputs"); Directory.CreateDirectory(inputRoot);
        foreach (var name in new[] { "scenario.json", "recording.json" })
            File.Move(Path.Combine(files.Root, name), Path.Combine(inputRoot, name));
        var alternate = Path.Combine(files.Root, "inputs"); var insensitive = Directory.Exists(alternate);
        if (!insensitive)
        {
            Directory.CreateDirectory(alternate);
            foreach (var name in new[] { "scenario.json", "recording.json" })
                File.Copy(Path.Combine(inputRoot, name), Path.Combine(alternate, name));
        }
        var scenario = Path.Combine(variant is "scenario" or "both" ? alternate : inputRoot, "scenario.json");
        var recording = Path.Combine(variant is "recording" or "both" ? alternate : inputRoot, "recording.json");
        var allowed = variant == "root" ? alternate : inputRoot;
        if (!insensitive)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => manager.CreateAsync(scenario, recording, [allowed], "recorded").AsTask());
            Assert.Empty(Directory.GetDirectories(Path.Combine(files.Root, "managed")));
            scenario = Path.Combine(inputRoot, "scenario.json"); recording = Path.Combine(inputRoot, "recording.json"); allowed = inputRoot;
        }
        var path = await manager.CreateAsync(scenario, recording, [allowed], "recorded");
        foreach (var name in new[] { "scenario.json", "recording.json" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(inputRoot, name)), File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, name)));
        Assert.True((await new StaticContractValidator([Path.GetDirectoryName(path)!]).ValidateFileAsync(path)).IsValid);
    }
    [Theory]
    [InlineData("conditionSynchronized", false)]
    [InlineData("recording.json", false)]
    [InlineData("timing", true)]
    public async Task GeneratedCandidateRejectsHostSecretCollisionsBeforePublication(string secret, bool sensitiveField)
    {
        using var files = new Fixture();
        File.Move(Path.Combine(files.Root, "scenario.json"), Path.Combine(files.Root, "original.json"));
        File.Move(Path.Combine(files.Root, "recording.json"), Path.Combine(files.Root, "capture.json"));
        var root = Path.Combine(files.Root, "managed");
        var manager = new PlanManager(root, sensitiveField ? new([], [secret]) : new([secret], []));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => manager.CreateAsync(
            Path.Combine(files.Root, "original.json"), Path.Combine(files.Root, "capture.json"), [files.Root], "conditionSynchronized").AsTask());
        Assert.Equal("PlanSecretCollision", error.Message);
        Assert.Empty(Directory.GetDirectories(root));
        Assert.False(File.Exists(Path.Combine(root, "plan.json")));
    }
    private static async Task<string> Candidate(Fixture files, PlanManager manager) => await manager.CreateAsync(
        Path.Combine(files.Root, "scenario.json"), Path.Combine(files.Root, "recording.json"), [files.Root], "conditionSynchronized");
    [Theory]
    [InlineData("secret", false)]
    [InlineData("secret", true)]
    [InlineData("profile", false)]
    [InlineData("profile", true)]
    [InlineData("summaryMaxBytes", false)]
    [InlineData("summaryMaxBytes", true)]
    [InlineData("payload", true)]
    [InlineData("signature", true)]
    [InlineData("trialId", true)]
    public async Task StoredTrialsHonorStrengthenedPolicyAtAdoptionAndReadback(string field, bool previouslyAccepted)
    {
        const string secret = "retained\nprivate";
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path, metadata: secret);
        if (previouslyAccepted) await manager.AcceptAsync(path, id, true, true);
        var stronger = new PlanManager(Path.Combine(files.Root, "managed"), field == "secret" ? new([secret], []) : new([], [field]));
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            if (previouslyAccepted) _ = await stronger.IsAcceptedAsync(path);
            else await stronger.AcceptAsync(path, id, true, true);
        });
        Assert.Equal("PlanSecretCollision", error.Message);
        Assert.Equal(previouslyAccepted, File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json")));
        Assert.Equal(previouslyAccepted, await manager.IsAcceptedAsync(path));
    }
    [Theory]
    [InlineData("payload")]
    [InlineData("signature")]
    [InlineData("summaryMaxBytes")]
    public async Task TrialEnvelopeRejectsSensitiveGeneratedFields(string field)
    {
        using var files = new Fixture();
        var manager = new PlanManager(Path.Combine(files.Root, "managed"), new([], [field]));
        var path = await Candidate(files, manager);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Trial(files, manager, path));
        Assert.Equal("PlanSecretCollision", error.Message);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(path)!, "*trial-*"));
    }

    [Theory]
    [InlineData("trialId")]
    [InlineData("evidence")]
    public async Task AcceptancePayloadRejectsSensitiveGeneratedFields(string field)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        var stronger = new PlanManager(Path.Combine(files.Root, "managed"), new([], [field]));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => stronger.AcceptAsync(path, id, true, true).AsTask());
        Assert.Equal("PlanSecretCollision", error.Message);
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json")));
        Assert.False(await manager.IsAcceptedAsync(path));
    }
    private static async Task<string> Trial(Fixture files, PlanManager manager, string path, bool cleanupFailure = false,
        string? wrongIdentity = null, string? changedSummary = null, bool cancelAfterPrimary = false, string? metadata = null,
        IReplayPlayback? playback = null)
    {
        // This managed trial authorizes its candidate directory. Use the same path
        // spelling for the static validator's lexical allowed-root contract.
        var replay = await ResolvedReplay.LoadAsync(path, [Path.GetDirectoryName(path)!], new(10, 1000));
        var store = RunArtifactStore.Create(Path.Combine(files.Root, "runs"), new(8 * 1024 * 1024, 32 * 1024 * 1024, 1000, 8 * 1024 * 1024), new([], []));
        var scenario = replay.CopyScenario();
        var identity = new RunIdentity(scenario.ScenarioId, scenario.DefinitionVersion, replay.ScenarioSha256, "build", new string('a', 64));
        var scenarioPath = Path.Combine(Path.GetDirectoryName(path)!, JsonNode.Parse(File.ReadAllText(path))!["scenario"]!["path"]!.GetValue<string>());
        var sourceBytes = File.ReadAllBytes(scenarioPath);
        using var fixedScenario = JsonDocument.Parse(sourceBytes);
        Assert.True(store.BeginReplayPreparation(new("public", metadata is null ? [] : [new("note", metadata, "public")], new Dictionary<string, string>(),
            [new("scenario", fixedScenario.RootElement, sourceBytes)]), identity).Saved);
        var clock = new MonotonicClock();
        using var cancellation = new CancellationTokenSource();
        var outcome = await Run(replay, new(clock), playback ?? new Playback(), clock,
            token: cancellation.Token, confirmPrimary: (snapshot, token) =>
            {
                var saved = store.ConfirmPrimary(snapshot, [], [], token).Saved;
                if (cancelAfterPrimary) cancellation.Cancel();
                return ValueTask.FromResult(saved);
            }, trialStore: store);
        if (cancelAfterPrimary)
        {
            Assert.Equal(0, outcome.Run.ExitCode);
            Assert.Contains(outcome.Run.PostProcessing, x => x.Reason == PostProcessingReason.Cancelled);
        }
        Assert.True(store.CompleteReplay(outcome, [new(ArtifactKind.Trace, cleanupFailure ? ArtifactState.SaveFailed : ArtifactState.NotExecuted),
            new(ArtifactKind.Recording, ArtifactState.NotExecuted)], [], DateTimeOffset.UtcNow).Saved);
        if (changedSummary is not null)
        {
            var summaryPath = Path.Combine(store.DirectoryPath, changedSummary);
            var summary = JsonNode.Parse(File.ReadAllText(summaryPath))!;
            if (changedSummary == "result.json") summary["phase"] = "Preparation";
            else if (changedSummary == "run.json") summary["profile"] = "changed-profile";
            else summary["artifacts"]![0]!["state"] = "SaveFailed";
            File.WriteAllText(summaryPath, summary.ToJsonString());
        }
        var claimedIdentity = wrongIdentity switch { "build" => identity with { BuildId = "other" },
            "environment" => identity with { EnvironmentSha256 = new string('b', 64) }, _ => identity };
        var id = await manager.RecordTrialAsync(path, store, outcome, claimedIdentity);
        Directory.Delete(store.DirectoryPath, true);
        return id;
    }

    [Fact]
    public async Task SuccessfulMandatoryCleanupWithLateCancellationCanBeAdopted()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path, cancelAfterPrimary: true);
        await manager.AcceptAsync(path, id, true, true); Assert.True(await manager.IsAcceptedAsync(path));
    }

    [Theory]
    [InlineData("private-note")]
    [InlineData("private\nnote")]
    public async Task TrialRespectsStrongerManagerSecretPolicyBeforeCopying(string secret)
    {
        using var files = new Fixture(); var manager = new PlanManager(Path.Combine(files.Root, "managed"), new([secret], []));
        var path = await Candidate(files, manager);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Trial(files, manager, path, metadata: secret));
        Assert.Equal("PlanSecretCollision", error.Message);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(path)!, "*trial-*"));
    }

    [Fact]
    public async Task TrialRetainsSummariesAbovePlanSourceLimitWithinArtifactPolicy()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path, metadata: new string('x', 4 * 1024 * 1024 + 1));
        Assert.True(new FileInfo(Path.Combine(Path.GetDirectoryName(path)!, "trial-" + id, "run.json")).Length > 4 * 1024 * 1024);
        await manager.AcceptAsync(path, id, true, true); Assert.True(await manager.IsAcceptedAsync(path));
    }

    [Fact]
    public async Task AdoptionPreservesNestedManagedReferences()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var directory = Path.GetDirectoryName(path)!; Directory.CreateDirectory(Path.Combine(directory, "inputs"));
        var plan = JsonNode.Parse(File.ReadAllText(path))!;
        foreach (var name in new[] { "scenario", "recording" })
        {
            File.Move(Path.Combine(directory, name + ".json"), Path.Combine(directory, "inputs", name + ".json"));
            plan[name]!["path"] = "inputs/" + name + ".json";
        }
        File.WriteAllText(path, plan.ToJsonString());
        var id = await Trial(files, manager, path); await manager.AcceptAsync(path, id, true, true);
        var envelope = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "accepted.json")))!;
        var evidence = JsonNode.Parse(Convert.FromBase64String(envelope["payload"]!.GetValue<string>()))!["evidence"]!;
        Assert.Equal("inputs/scenario.json", evidence["scenario"]!["path"]!.GetValue<string>());
        Assert.Equal("inputs/recording.json", evidence["recording"]!["path"]!.GetValue<string>());
        var export = Path.Combine(directory, "adoption.json");
        File.WriteAllText(export, evidence.ToJsonString());
        Assert.True((await new StaticContractValidator([directory]).ValidateFileAsync(export)).IsValid);
        Assert.True(await manager.IsAcceptedAsync(path));

        var nested = Path.Combine(directory, "inputs", "scenario.json");
        var original = File.ReadAllBytes(nested);
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(
            ["format", "--write", "--json", "--allow-root", Path.GetDirectoryName(nested)!, nested], output));
        Assert.Equal("FormatWriteRejected", (string?)JsonNode.Parse(output.ToString())!["code"]);
        Assert.Equal(original, File.ReadAllBytes(nested));
        Assert.True(await manager.IsAcceptedAsync(path));
    }

    [Fact]
    public async Task ManagedPathCasingFollowsActualFilesystemIdentity()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var alternatePath = Path.Combine(Path.GetDirectoryName(path)!, "PLAN.JSON");
        if (File.Exists(alternatePath))
        {
            // Executes on insensitive Windows/macOS volumes rather than guessing by OS.
            var alternate = new PlanManager(Path.Combine(files.Root, "managed").ToUpperInvariant(), new([], []));
            var id = await Trial(files, alternate, path.ToUpperInvariant());
            await alternate.AcceptAsync(path.ToUpperInvariant(), id, true, true);
            Assert.True(await alternate.IsAcceptedAsync(path));
        }
        else
        {
            // Equal contents at another case-sensitive pathname are still a different object.
            File.WriteAllBytes(alternatePath, File.ReadAllBytes(path));
            var error = await Assert.ThrowsAsync<InvalidDataException>(() => manager.IsAcceptedAsync(alternatePath).AsTask());
            Assert.Equal("ManagedPlanRequired", error.Message);
            var id = await Trial(files, manager, path);
            await manager.AcceptAsync(path, id, true, true); Assert.True(await manager.IsAcceptedAsync(path));
        }
    }

    [Theory]
    [InlineData("scenarioId", "purchase")]
    [InlineData("definitionVersion", "v1")]
    [InlineData("buildId", "build")]
    [InlineData("scenarioSha256", "cccc")]
    [InlineData("environmentSha256", "aaaa")]
    public void ReplayPreparationSeparatesInputIdentitySecretsFromGeneratedDigests(string field, string secret)
    {
        using var files = new Fixture();
        var sourceBytes = File.ReadAllBytes(Path.Combine(files.Root, "scenario.json"));
        using var fixedScenario = JsonDocument.Parse(sourceBytes);
        var sourceHash = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        if (field == "scenarioSha256") secret = sourceHash[..4];
        var store = RunArtifactStore.Create(Path.Combine(files.Root, "runs"), new(65536, 1048576, 1000, 8192), new([secret], []));
        var identity = new RunIdentity("purchase", "v1", sourceHash, "build", new string('a', 64));
        var result = store.BeginReplayPreparation(new("public", [], new Dictionary<string, string>(),
            [new("scenario", fixedScenario.RootElement, sourceBytes)]), identity);
        if (field is "scenarioSha256" or "environmentSha256")
        {
            Assert.True(result.Saved);
            using var saved = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(store.DirectoryPath, "run.json")));
            Assert.Equal(field == "scenarioSha256" ? sourceHash : identity.EnvironmentSha256,
                saved.RootElement.GetProperty("identity").GetProperty(field).GetString());
        }
        else
        {
            Assert.Equal(PersistenceFailure.InvalidEvidence, result.Failure);
            Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "run.json")), field);
        }
    }

    [Theory]
    [InlineData("failed-run", "PlanCandidateCreated")]
    [InlineData("scenario-whitespace", "RunScenarioMismatch")]
    [InlineData("missing", "SavedRecordingRequired")]
    [InlineData("different-bytes", "SavedRecordingRequired")]
    [InlineData("different-run", "SavedRecordingRequired")]
    [InlineData("different-entry", "SavedRecordingRequired")]
    [InlineData("duplicate-input", "CommandArgumentsRequired")]
    [InlineData("temporary-destination", "ManagedRootInsideRun")]
    public async Task CandidateFromRunUsesOnlySavedBytesAndSuppliedExpectations(string mode, string code)
    {
        using var files = new Fixture();
        var source = await files.Load();
        var scenario = Path.Combine(files.Root, "scenario.json");
        var bytes = File.ReadAllBytes(scenario);
        using var document = JsonDocument.Parse(bytes);
        var store = RunArtifactStore.Create(Path.Combine(files.Root, "temporary"), new(65536, 1048576, 1000, 8192), new([], []));
        var identity = new RunIdentity("purchase", "v1", source.ScenarioSha256, "build", new string('b', 64));
        Assert.True(store.BeginPreparation(new("Player", [], new Dictionary<string, string>(),
            [new("scenario", document.RootElement, bytes)], identity, DateTimeOffset.UtcNow)).Saved);
        var failure = new PrimaryResult(ResultStatus.Failed, new(RunReason.FailureCondition, RunPhase.Execution, RunOrigin.Condition));
        Assert.True(store.ConfirmPrimary(failure, [], [], []).Saved);
        var entry = mode == "different-entry" ? "recording/other.json" : "recording/recording.json";
        var saved = Path.Combine(store.DirectoryPath, entry);
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        var recording = File.ReadAllBytes(Path.Combine(files.Root, "recording.json"));
        File.WriteAllBytes(saved, recording);
        Assert.True(store.Complete(new(failure, [], [], []), [new(ArtifactKind.Trace, ArtifactState.NotExecuted),
            new(ArtifactKind.Recording, ArtifactState.Saved, entry, recording.Length, source.RecordingSha256)], [], DateTimeOffset.UtcNow).Saved);
        var managed = Path.Combine(mode == "temporary-destination" ? store.DirectoryPath : files.Root, "managed");
        var args = new List<string> { "plan", "create", "--json", "--managed-root", managed, "--allow-root", files.Root,
            "--scenario", scenario, "--from-run", store.DirectoryPath, "--timing", "conditionSynchronized" };
        switch (mode)
        {
            case "scenario-whitespace": File.AppendAllText(scenario, " "); break;
            case "missing": File.Delete(saved); break;
            case "different-bytes": File.WriteAllText(saved, File.ReadAllText(saved).Replace("buy", "bug")); break;
            case "different-run":
                var completion = Path.Combine(store.DirectoryPath, "completion.json");
                File.WriteAllText(completion, File.ReadAllText(completion).Replace(store.RunId, Guid.NewGuid().ToString("N")));
                break;
            case "duplicate-input": args.AddRange(["--recording", saved]); break;
        }
        using var output = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(args.ToArray(), output);
        using var response = JsonDocument.Parse(output.ToString());
        Assert.Equal(code, response.RootElement.GetProperty("code").GetString());
        if (mode != "failed-run")
        {
            Assert.Equal(2, exit);
            Assert.False(Directory.Exists(managed));
            return;
        }
        Assert.Equal(0, exit);
        var path = response.RootElement.GetProperty("details").GetProperty("plan").GetString()!;
        Directory.Delete(store.DirectoryPath, recursive: true);
        File.Delete(scenario);
        var candidate = await ResolvedReplay.LoadAsync(path, [managed], new(10, 1000));
        Assert.Equal(source.ScenarioSha256, candidate.ScenarioSha256);
        Assert.Equal(source.RecordingSha256, candidate.RecordingSha256);
        Assert.Empty(candidate.Checkpoints);
        Assert.Null(candidate.Initial);
        var manager = Plans(files);
        Assert.False(await manager.IsAcceptedAsync(path));
        using var refused = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", managed, "--plan", path,
            "--trial", store.RunId, "--approve", "--approve-expectations"], refused));
        Assert.Contains("PlanRejected", refused.ToString());
        Assert.False(await manager.IsAcceptedAsync(path));
        var trial = await Trial(files, manager, path);
        await manager.AcceptAsync(path, trial, true, true);
        Assert.True(await manager.IsAcceptedAsync(path));
    }

    [Fact]
    public async Task ManagedCandidateSurvivesOriginalRemovalAndRequiresExplicitAdoption()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var original = File.ReadAllBytes(Path.Combine(files.Root, "recording.json"));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, "recording.json")));
        File.Delete(Path.Combine(files.Root, "recording.json")); File.Delete(Path.Combine(files.Root, "scenario.json"));
        Assert.False(await manager.IsAcceptedAsync(path));
        var id = await Trial(files, manager, path);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, id, false, true).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, id, true, false).AsTask());
        await manager.AcceptAsync(path, id, true, true);
        Assert.True(await new PlanManager(Path.Combine(files.Root, "managed"), new([], [])).IsAcceptedAsync(path));
        await Assert.ThrowsAsync<IOException>(() => manager.AcceptAsync(path, id, true, true).AsTask());
    }

    [Theory]
    [InlineData("plan.json")]
    [InlineData("scenario.json")]
    [InlineData("recording.json")]
    public async Task ChangedExactBytesRejectOldTrial(string name)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(path)!, name), " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, id, true, true).AsTask());
    }

    [Fact]
    public async Task TrialAndReplayCannotRecreateLostAuthority()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        var managed = Path.Combine(files.Root, "managed");
        var replay = await ResolvedReplay.LoadAsync(path, [managed], new(10, 1000));
        var key = Path.Combine(managed, ".plan-authority");
        File.Delete(key);
        using var review = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "review", "--json", "--managed-root", managed,
            "--plan", path, "--trial", id], review));
        Assert.DoesNotContain(id, review.ToString());
        Assert.False(File.Exists(key));
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", managed,
            "--plan", path, "--trial", id, "--approve", "--approve-expectations"], output));
        Assert.Contains("PlanRejected", output.ToString());
        Assert.False(File.Exists(key));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReplayRunCommand.CheckAdoptionAsync(
            managed, path, replay, new([], []), true, default));
        Assert.False(File.Exists(key));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json")));
    }

    [Theory]
    [InlineData("timing")]
    [InlineData("initial")]
    [InlineData("completion")]
    public async Task StaleTrialAndApprovalCannotBeReusedEvenWithCandidateConsent(string field)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var managed = Path.Combine(files.Root, "managed");
        var trial = await Trial(files, manager, path);
        var original = File.ReadAllBytes(path);
        var retained = await ResolvedReplay.LoadAsync(path, [managed], new(10, 1000));
        var model = JsonNode.Parse(original)!;
        if (field == "timing") model[field] = "recorded";
        else if (field == "initial") model[field] = JsonNode.Parse(Assertion);
        else model[field] = "onGoal";
        var edit = model.ToJsonString();
        File.WriteAllText(path, edit);
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, trial, true, true).AsTask());
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => ReplayRunCommand.CheckAdoptionAsync(
            managed, path, retained, new([], []), true, default));
        Assert.Equal("ReplayInputChanged", mismatch.Message);
        File.WriteAllBytes(path, original);
        await manager.AcceptAsync(path, trial, true, true);
        var marker = Path.Combine(Path.GetDirectoryName(path)!, "accepted.json");
        var evidence = File.ReadAllBytes(marker);
        File.WriteAllText(path, edit);
        var changed = await ResolvedReplay.LoadAsync(path, [managed], new(10, 1000));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReplayRunCommand.CheckAdoptionAsync(
            managed, path, changed, new([], []), true, default));
        Assert.Equal(evidence, File.ReadAllBytes(marker));
        File.WriteAllBytes(path, original);
        Assert.True(await manager.IsAcceptedAsync(path));
    }

    [Fact]
    public async Task ReviewShowsVerifiedTrialAndAdoptionWithoutChangingOrPublishingInputs()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var managed = Path.Combine(files.Root, "managed");
        var model = JsonNode.Parse(File.ReadAllText(path))!;
        model["initial"] = JsonNode.Parse(Assertion);
        model["checkpoints"]!.AsArray().Add(new JsonObject
        { ["beforeStep"] = 1, ["condition"] = JsonNode.Parse(Assertion), ["timeoutMilliseconds"] = 700 });
        File.WriteAllText(path, model.ToJsonString());
        var replay = await ResolvedReplay.LoadAsync(path, [managed], new(10, 1000));
        string[] command = ["plan", "review", "--managed-root", managed, "--plan", path];
        async Task<JsonElement> Review(params string[] extra)
        {
            using var output = new StringWriter();
            Assert.Equal(0, await CliApplication.ExecuteAsync([.. command, "--json", .. extra], output));
            Assert.DoesNotContain(files.Root, output.ToString());
            Assert.DoesNotContain("buy", output.ToString());
            Assert.DoesNotContain("expected", output.ToString());
            using var json = JsonDocument.Parse(output.ToString());
            Assert.Equal("PlanReviewed", json.RootElement.GetProperty("code").GetString());
            var details = json.RootElement.GetProperty("details");
            Assert.Equal(replay.PlanSha256, details.GetProperty("planSha256").GetString());
            Assert.Equal(replay.ScenarioSha256, details.GetProperty("scenarioSha256").GetString());
            Assert.Equal(replay.RecordingSha256, details.GetProperty("recordingSha256").GetString());
            Assert.True(details.GetProperty("hasInitial").GetBoolean());
            Assert.True(details.GetProperty("hasSuccess").GetBoolean());
            Assert.Equal(2, details.GetProperty("stepCount").GetInt32());
            var point = Assert.Single(details.GetProperty("checkpoints").EnumerateArray());
            Assert.Equal(1, point.GetProperty("beforeStep").GetInt32());
            Assert.Equal(700, point.GetProperty("timeoutMilliseconds").GetInt32());
            return details.Clone();
        }
        var pending = await Review();
        Assert.Equal(JsonValueKind.Null, pending.GetProperty("trial").ValueKind);
        Assert.False(pending.GetProperty("readyForApproval").GetBoolean());
        var id = await Trial(files, manager, path);
        var candidate = await Review("--trial", id);
        Assert.False(candidate.GetProperty("accepted").GetBoolean());
        Assert.True(candidate.GetProperty("readyForApproval").GetBoolean());
        var trial = candidate.GetProperty("trial");
        Assert.Equal(id, trial.GetProperty("trialId").GetString());
        Assert.Equal(1, trial.GetProperty("progress").GetProperty("completedCheckpoints").GetInt32());
        var marker = Path.Combine(Path.GetDirectoryName(path)!, "accepted.json");
        Assert.False(File.Exists(marker));
        using var rejected = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync([.. command, "--trial", id, "--approve"], rejected));
        Assert.False(File.Exists(marker));
        await manager.AcceptAsync(path, id, true, true);
        var bytes = File.ReadAllBytes(marker);
        var adopted = await Review();
        Assert.True(adopted.GetProperty("accepted").GetBoolean());
        Assert.False(adopted.GetProperty("readyForApproval").GetBoolean());
        Assert.Equal(id, adopted.GetProperty("acceptedTrialId").GetString());
        Assert.Equal(trial.GetProperty("runId").GetString(), adopted.GetProperty("acceptedRunId").GetString());
        using var text = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(command, text));
        Assert.Contains(replay.PlanSha256, text.ToString());
        Assert.Contains(id, text.ToString());
        File.AppendAllText(path, " ");
        using var stale = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync([.. command, "--json", "--trial", id], stale));
        Assert.DoesNotContain(id, stale.ToString());
        Assert.Equal(bytes, File.ReadAllBytes(marker));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreIdTrialRequiresExistingSignedAdoption(bool accepted)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        if (accepted) await manager.AcceptAsync(path, id, true, true);
        // Generate the previous local format with the fixture's own private authority.
        var folder = Path.GetDirectoryName(path)!;
        var proofPath = Path.Combine(folder, "trial-" + id, "proof.json");
        var envelope = JsonNode.Parse(File.ReadAllBytes(proofPath))!;
        var payload = JsonNode.Parse(Convert.FromBase64String(envelope["payload"]!.GetValue<string>()))!.AsObject();
        Assert.True(payload.Remove("trialId"));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        var key = File.ReadAllBytes(Path.Combine(files.Root, "managed", ".plan-authority"));
        envelope["payload"] = Convert.ToBase64String(bytes);
        envelope["signature"] = Convert.ToHexStringLower(HMACSHA256.HashData(key, bytes));
        File.WriteAllText(proofPath, envelope.ToJsonString());
        if (accepted)
        {
            Assert.True(await manager.IsAcceptedAsync(path));
            Assert.Equal(id, (await manager.ReviewAsync(path)).AcceptedTrialId);
            return;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, id, true, true).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.ReviewAsync(path, id).AsTask());
        Assert.False(File.Exists(Path.Combine(folder, "accepted.json")));
    }

    [Fact]
    public async Task SelectedTrialCannotBeReplacedByAnotherSuccessfulRunOfTheSamePlan()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var selected = await Trial(files, manager, path);
        var other = await Trial(files, manager, path);
        var directory = Path.GetDirectoryName(path)!;
        var trial = Path.Combine(directory, "trial-" + selected);
        var replacement = Path.Combine(directory, "trial-" + other);
        string RunId(string folder) => JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "run.json")))!["runId"]!.GetValue<string>();
        var originalRun = RunId(trial);
        Assert.NotEqual(originalRun, RunId(replacement));
        Directory.Move(trial, trial + ".held");
        Directory.Move(replacement, trial);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => manager.ReviewAsync(path, selected).AsTask());
        Assert.Equal("TrialIdentityMismatch", error.Message);
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["plan", "accept", "--json", "--managed-root", Path.Combine(files.Root, "managed"),
            "--plan", path, "--trial", selected, "--approve", "--approve-expectations"], output));
        Assert.Contains("PlanRejected", output.ToString());
        var marker = Path.Combine(directory, "accepted.json");
        Assert.False(File.Exists(marker));
        Directory.Move(trial, replacement);
        Directory.Move(trial + ".held", trial);
        await manager.AcceptAsync(path, selected, true, true);
        Assert.True(await manager.IsAcceptedAsync(path));
        var envelope = JsonNode.Parse(File.ReadAllBytes(marker))!;
        var acceptance = JsonNode.Parse(Convert.FromBase64String(envelope["payload"]!.GetValue<string>()))!;
        Assert.Equal(originalRun, acceptance["evidence"]!["testRunId"]!.GetValue<string>());
    }

    [Fact]
    public async Task DamagedAdoptionMarkerCannotBecomeAnUnapprovedCandidate()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var managed = Path.Combine(files.Root, "managed");
        var retained = await ResolvedReplay.LoadAsync(path, [managed], new(10, 1000));
        Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "accepted.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => ReplayRunCommand.CheckAdoptionAsync(
            managed, path, retained, new([], []), true, default));
    }

    [Fact]
    public async Task MissingRecordingAndForgedEvidenceCannotAuthorizeAdoption()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path); var directory = Path.GetDirectoryName(path)!;
        File.WriteAllText(Path.Combine(directory, "accepted.json"), "{\"payload\":\"e30=\",\"signature\":\"" + new string('0', 64) + "\"}");
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.IsAcceptedAsync(path).AsTask());
        File.Delete(Path.Combine(directory, "accepted.json")); File.Delete(Path.Combine(directory, "recording.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, id, true, true).AsTask());
    }

    [Theory]
    [InlineData("result.json")]
    [InlineData("completion.json")]
    [InlineData("proof.json")]
    [InlineData("run.json")]
    public async Task TrialTamperingIsRejected(string name)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path); var target = Path.Combine(Path.GetDirectoryName(path)!, "trial-" + id, name);
        if (name == "proof.json")
        {
            var json = JsonNode.Parse(File.ReadAllText(target))!;
            json["signature"] = new string('0', 64); File.WriteAllText(target, json.ToJsonString());
        }
        else File.AppendAllText(target, " ");
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.AcceptAsync(path, id, true, true).AsTask());
    }

    [Fact]
    public async Task PersistenceFailureCannotBeCertifiedAsTrial()
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        await Assert.ThrowsAsync<InvalidDataException>(() => Trial(files, manager, path, cleanupFailure: true));
    }

    [Fact]
    public async Task OnGoalDriverOutcomeCannotBeCertifiedEvenIfPassed()
    {
        using var files = new Fixture(completion: "onGoal"); var manager = Plans(files); var path = await Candidate(files, manager);
        var clock = new MonotonicClock(); var replay = await files.Load();
        var outcome = await Run(replay, new(clock), new Playback(), clock);
        Assert.Equal(ResultStatus.Passed, outcome.Run.Primary.Status); Assert.False(outcome.Progress.PlanCompleted);
        var store = RunArtifactStore.Create(Path.Combine(files.Root, "runs"), new(65536, 1048576, 1000, 8192), new([], []));
        await Assert.ThrowsAsync<InvalidDataException>(() => manager.RecordTrialAsync(path, store, outcome,
            new("purchase", "v1", replay.ScenarioSha256, "build", new string('a', 64))).AsTask());
    }

    [Fact]
    public async Task EscapedResolvedSecretsAreRejectedBeforeCandidatePublication()
    {
        using var files = new Fixture();
        var path = Path.Combine(files.Root, "scenario.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"objective\":\"purchase\"", "\"objective\":\"private\\u002Dsecret\""));
        var manager = new PlanManager(Path.Combine(files.Root, "managed"), new(["private-secret"], []));
        await Assert.ThrowsAsync<InvalidDataException>(() => Candidate(files, manager));
        Assert.Empty(Directory.GetDirectories(Path.Combine(files.Root, "managed")));
    }

    [Fact]
    public async Task AnotherRunStoreCannotClaimDriverCompletion()
    {
        using var files = new Fixture(); var clock = new MonotonicClock();
        var outcome = await Run(await files.Load(), new(clock), new Playback(), clock);
        Assert.True(outcome.Progress.PlanCompleted);
        var other = RunArtifactStore.Create(Path.Combine(files.Root, "runs"), new(65536, 1048576, 1000, 8192), new([], []));
        Assert.True(other.BeginPreparation(new("public", [], new Dictionary<string, string>(), [])).Saved);
        Assert.True(other.ConfirmPrimary(outcome.Run.Primary, [], [], []).Saved);
        Assert.Equal(PersistenceFailure.InvalidEvidence, other.CompleteReplay(outcome,
            [new(ArtifactKind.Trace, ArtifactState.NotExecuted), new(ArtifactKind.Recording, ArtifactState.NotExecuted)], [], DateTimeOffset.UtcNow).Failure);
        Assert.False(File.Exists(Path.Combine(other.DirectoryPath, "result.json")));
    }

    [Theory]
    [InlineData("build")]
    [InlineData("environment")]
    public async Task TrialCannotReplacePreparationIdentity(string changed)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        await Assert.ThrowsAsync<InvalidDataException>(() => Trial(files, manager, path, wrongIdentity: changed));
    }

    [Fact]
    public async Task PreparationWithoutIdentityCannotBindTrialStore()
    {
        using var files = new Fixture(); var store = RunArtifactStore.Create(Path.Combine(files.Root, "runs"), new(65536, 1048576, 1000, 8192), new([], []));
        Assert.True(store.BeginPreparation(new("public", [], new Dictionary<string, string>(), [])).Saved);
        var replay = await files.Load(); var clock = new MonotonicClock();
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(replay, new(clock), new Playback(), clock, trialStore: store));
    }

    [Fact]
    public async Task ManagedRootTrailingSeparatorSupportsFullAdoption()
    {
        using var files = new Fixture();
        var manager = new PlanManager(Path.Combine(files.Root, "managed") + Path.DirectorySeparatorChar, new([], []));
        var path = await Candidate(files, manager); var id = await Trial(files, manager, path);
        await manager.AcceptAsync(path, id, true, true); Assert.True(await manager.IsAcceptedAsync(path));
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("changed")]
    [InlineData("missing")]
    public async Task CliReturnsOneJsonForAdoptionRefusals(string refusal)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var id = await Trial(files, manager, path);
        if (refusal == "outside") path = files.PlanPath;
        if (refusal == "changed") File.AppendAllText(path, " ");
        if (refusal == "missing") File.Delete(Path.Combine(Path.GetDirectoryName(path)!, "recording.json"));
        using var output = new StringWriter();
        var exit = await Gua.Playtest.Cli.PlanCommand.ExecuteAsync(["plan", "accept", "--managed-root", Path.Combine(files.Root, "managed"),
            "--plan", path, "--trial", id, "--approve", "--approve-expectations"], output, new([], []));
        Assert.Equal(2, exit); using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("PlanRejected", json.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain(files.Root, output.ToString());
    }

    [Fact]
    public async Task CancelledPlanCommandProducesInterruptionJson()
    {
        using var output = new StringWriter(); using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        var exit = await Gua.Playtest.Cli.PlanCommand.ExecuteAsync(["plan", "accept"], output, new([], []), cancelled.Token);
        Assert.Equal(4, exit); using var json = JsonDocument.Parse(output.ToString());
        Assert.Equal("PlanInterrupted", json.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("run.json")]
    [InlineData("result.json")]
    [InlineData("completion.json")]
    public async Task PublishedSummariesCannotBeChangedBeforeTrialSignature(string summary)
    {
        using var files = new Fixture(); var manager = Plans(files); var path = await Candidate(files, manager);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Trial(files, manager, path, changedSummary: summary));
        Assert.Equal("TrialSummaryChanged", error.Message);
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(path)!, "trial-*"));
    }

    [Fact]
    public async Task RetainedBytesDoNotRereadMutatedRecordingAndHashesDetectNewLoads()
    {
        using var files = new Fixture(); var replay = await files.Load(); var before = replay.CopyRecording().ToJsonString();
        File.AppendAllText(Path.Combine(files.Root, "recording.json"), " ");
        Assert.Equal(before, replay.CopyRecording().ToJsonString());
        var error = await Assert.ThrowsAsync<ArgumentException>(() => files.Load().AsTask()); Assert.Equal("HashMismatch", error.Message);
        var copy = replay.CopyScenario(); copy.Goal.Success!.Clear(); Assert.NotEmpty(replay.CopyScenario().Goal.Success!);
    }
    [Fact]
    public async Task ScenarioCheckpointIsNotAReplayWaitAndRetainedDefinitionsAreIsolated()
    {
        using var files = new Fixture(checkpoints: [1]);
        var path = Path.Combine(files.Root, "scenario.json");
        var scenario = JsonNode.Parse(File.ReadAllText(path))!;
        var never = JsonNode.Parse(Assertion)!;
        never["expected"]!["value"] = false;
        scenario["checkpoints"] = new JsonArray(new JsonObject
        {
            ["id"] = "review", ["name"] = "Optional", ["condition"] = never, ["exposeToPlanner"] = true
        });
        File.WriteAllText(path, scenario.ToJsonString());
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!;
        plan["scenario"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var replay = await files.Load();
        var copy = replay.CopyScenario();
        copy.Checkpoints![0].Condition.Clear();
        copy.Checkpoints[0] = copy.Checkpoints[0] with { Id = "changed" };
        var original = Assert.Single(replay.CopyScenario().Checkpoints!);
        Assert.Equal("review", original.Id);
        Assert.True(JsonNode.DeepEquals(never, original.Condition));
        var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(replay, new Feed(clock), playback, clock);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status);
        Assert.Equal([0, 1], playback.Order);
        Assert.Equal(1, result.Progress.CompletedCheckpoints);
        Assert.True(result.Progress.PlanCompleted);
        var point = Assert.Single(result.Run.Checkpoints);
        Assert.Equal(CheckpointStatus.NotEvaluated, point.Status);
        Assert.True(point.MissingSamples > 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScenarioCheckpointViolationSurvivesPlanInitialDecision(bool ready)
    {
        using var files = new Fixture(completion: "onGoal", initial: true);
        files.AddScenarioCheckpoint();
        var clock = new MonotonicClock();
        var malformed = new ConditionObservationUnit([KeyValuePair.Create("$", new ConditionLeafObservation("scope", true,
            [new ConditionTargetObservation("chest", """{"type":"bool","value":"bad"}""")], true))]);
        var feed = new Feed(clock) { Scenario = () => new([new("chest", malformed)]) };
        var playback = new Playback();
        var outcome = await Run(await files.Load(), feed, playback, clock, initial: ready);
        Assert.Equal(ResultStatus.Invalid, outcome.Run.Primary.Status);
        Assert.Equal(new RunEvent(RunReason.ObservationContractViolation, ready ? RunPhase.Execution : RunPhase.Preparation,
            RunOrigin.Contract), outcome.Run.Primary.Cause);
        Assert.Single(outcome.Run.Events, item => item.Reason == RunReason.ObservationContractViolation);
        Assert.Equal(!ready, outcome.Run.Events.Any(item => item.Reason == RunReason.GoalImpossible));
        Assert.Equal(ready ? CheckpointStatus.Indeterminate : CheckpointStatus.NotEvaluated, Assert.Single(outcome.Run.Checkpoints).Status);
        Assert.Equal(0, playback.Plays);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScenarioCheckpointIsFrozenEvenWhenInitialGoalOrPreparationStopsPlayback(bool ready)
    {
        using var files = new Fixture(completion: "onGoal", initial: true);
        files.AddScenarioCheckpoint();
        var clock = new MonotonicClock();
        var feed = new Feed(clock) { Scenario = () => new([new("chest", Unit(true), ["initial-state"])]) };
        var playback = new Playback();
        RunSnapshot? primary = null;
        var outcome = await Run(await files.Load(), feed, playback, clock, initial: ready,
            confirmPrimary: (snapshot, _) => { primary = snapshot; return ValueTask.FromResult(true); });
        Assert.Equal(ready ? RunReason.GoalSatisfied : RunReason.GoalImpossible, outcome.Run.Primary.Cause.Reason);
        Assert.Equal(0, playback.Plays);
        Assert.Same(primary!.Checkpoints, outcome.Run.Checkpoints);
        var point = Assert.Single(outcome.Run.Checkpoints);
        Assert.Equal(ready ? CheckpointStatus.InitiallyReached : CheckpointStatus.NotEvaluated, point.Status);
        Assert.Equal(0, point.ReachCount); Assert.Empty(point.Reaches);
        if (ready)
        {
            Assert.Equal(TimeSpan.Zero, point.Initial!.RunElapsed);
            Assert.Equal("initial-state", Assert.Single(point.Initial.TraceObservationIds));
        }
    }

    [Fact]
    public async Task ScenarioCheckpointAtAPlanBoundaryAndFinalGoalKeepsTwoIndependentReaches()
    {
        using var files = new Fixture(checkpoints: [1]);
        files.AddScenarioCheckpoint();
        var clock = new MonotonicClock();
        var feed = new Feed(clock) { Goal = false };
        var playback = new Playback();
        feed.Scenario = () => new([new("chest", Unit(feed.Goal))]);
        feed.EnvelopeOverride = point => point with
        {
            Run = point.Run with { Checkpoints = new([new("chest", Unit(true), ["plan-boundary"])]) }
        };
        feed.OnWait = () => { if (playback.Sends == 2) feed.Goal = true; };
        var outcome = await Run(await files.Load(), feed, playback, clock);
        Assert.Equal(ResultStatus.Passed, outcome.Run.Primary.Status);
        Assert.Equal([0, 1], playback.Order);
        Assert.Equal(1, outcome.Progress.CompletedCheckpoints);
        Assert.Equal(2, outcome.Progress.CompletedSteps);
        Assert.Collection(Assert.Single(outcome.Run.Checkpoints).Reaches,
            first => { Assert.Equal(1, first.PreviousActionNumber); Assert.Equal("plan-boundary", Assert.Single(first.TraceObservationIds)); },
            last => Assert.Equal(2, last.PreviousActionNumber));
    }

    private sealed class CheckpointTimer : IClock
    {
        public TimeSpan Elapsed { get; private set; }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(100), duration);
            token.ThrowIfCancellationRequested();
            Elapsed += duration;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ScenarioCheckpointWakesForHoldCompletionWhileReplayWaitsForGoalWithoutNotifications()
    {
        using var files = new Fixture(steps: 0);
        files.AddScenarioCheckpoint(timed: true);
        var clock = new CheckpointTimer();
        var held = new ConditionObservationUnit([KeyValuePair.Create("$/condition", Unit(true).Leaves["$"])]);
        var feed = new Feed(clock) { Scenario = () => new([new("chest", held)]) };
        feed.OnCapture = () => feed.Goal = clock.Elapsed >= TimeSpan.FromMilliseconds(100);
        var outcome = await Run(await files.Load(), feed, new Playback(), new MonotonicClock(), conditionClock: clock);
        Assert.Equal(ResultStatus.Passed, outcome.Run.Primary.Status);
        var point = Assert.Single(outcome.Run.Checkpoints);
        Assert.False(point.InitiallyReached);
        Assert.Equal(TimeSpan.FromMilliseconds(100), Assert.Single(point.Reaches).ConditionElapsed);
        Assert.Equal(0, feed.CheckpointCaptures);
    }

    [Fact]
    public async Task ScenarioCheckpointDuringRecordedHoldDoesNotChangeGuaScheduleOrAddPlanWaits()
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 120);
        files.AddScenarioCheckpoint(recorded: true);
        var replay = await files.Load();
        var clock = new MonotonicClock();
        var simulationAtSend = new List<double>();
        var host = new SimulationHost();
        host.OnSend = () => simulationAtSend.Add(host.SimulationMilliseconds);
        var feed = new Feed(clock)
        {
            Scenario = () =>
            {
                bool held = host.Sends == 1;
                // Let the scheduler check the press's send deadline before advancing the
                // simulation. The Recording alone determines both dispatch offsets.
                if (held && host.OrdinaryReceipts == 1) host.SimulationMilliseconds = 120;
                return new([new("chest", Unit(held), ["while-held"])]);
            }
        };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var outcome = await Run(replay, feed, playback, clock);
        Assert.True(outcome.Run.Primary.Status == ResultStatus.Passed,
            $"{outcome.Run.Primary}, sends={host.Sends}, playback={JsonSerializer.Serialize(playback.LastResult)}");
        Assert.Equal(2, host.Sends); Assert.Equal(1, host.Begins); Assert.Equal(1, host.Ends);
        Assert.Equal([0L, 120L], playback.LastResult!.Inputs.Select(input => input.ScheduledMilliseconds));
        Assert.Equal([0d, 120d], simulationAtSend);
        Assert.True(playback.LastResult.NeutralConfirmed);
        Assert.Equal(0, feed.CheckpointCaptures); Assert.Equal(0, outcome.Progress.CompletedCheckpoints);
        var reach = Assert.Single(Assert.Single(outcome.Run.Checkpoints).Reaches);
        Assert.Equal(1, reach.PreviousActionNumber);
        Assert.Equal("while-held", Assert.Single(reach.TraceObservationIds));
    }

    [Fact]
    public async Task AfterPlanRetainsInitialGoalAndRunsWholeRecordingAndRepeatedFinalCheckpoints()
    {
        using var files = new Fixture(checkpoints: [0, 1, 2, 2]); var replay = await files.Load();
        var clock = new MonotonicClock(); var feed = new Feed(clock); var playback = new Playback();
        var result = await Run(replay, feed, playback, clock, actions: 2);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.Equal(new[] { 0, 1 }, playback.Order);
        Assert.True(result.Progress.PlanCompleted); Assert.Equal(4, result.Progress.CompletedCheckpoints);
        Assert.Equal(2, result.Progress.CompletedSteps); Assert.Null(result.Progress.OmittedFromStep);
    }
    [Fact]
    public async Task OnGoalInitialSuccessExplicitlyOmitsEntireSuffix()
    {
        using var files = new Fixture(completion: "onGoal"); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.Equal(0, playback.Plays);
        Assert.False(result.Progress.PlanCompleted); Assert.Equal(0, result.Progress.OmittedFromStep);
    }
    [Fact]
    public async Task EmptyOnGoalHasNoOmittedSuffix()
    {
        using var files = new Fixture(0, completion: "onGoal"); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.Equal(0, playback.Plays);
        Assert.True(result.Progress.PlanCompleted); Assert.Null(result.Progress.OmittedFromStep);
    }
    [Fact]
    public async Task IndivisibleBatchCannotSpendMoreThanRemainingBudget()
    {
        using var files = new Fixture(3, checkpoints: [1]); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock), playback, clock, actions: 2);
        Assert.Equal(RunReason.ActionsExhausted, result.Run.Primary.Cause.Reason);
        Assert.Equal(1, result.Progress.CompletedCheckpoints); Assert.Equal(1, result.Progress.CompletedSteps);
        Assert.Equal(1, playback.Plays); Assert.Equal(1, playback.Sends);
        Assert.False(result.Progress.PlanCompleted);
    }
    [Fact]
    public async Task FailedPlanReleaseCannotBeHiddenByEarlierGoal()
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); var playback = new Playback { Neutral = false };
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(RunReason.ActionFailed, result.Run.Primary.Cause.Reason); Assert.True(result.Progress.GoalVerified);
        Assert.False(result.Progress.PlanCompleted);
    }
    [Fact]
    public async Task InitialMismatchPreventsEveryPlayRequest()
    {
        using var files = new Fixture(initial: true); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock), playback, clock, initial: false);
        Assert.Equal(RunReason.GoalImpossible, result.Run.Primary.Cause.Reason); Assert.Equal(RunPhase.Preparation, result.Run.Primary.Cause.Phase);
        Assert.Equal(0, playback.Sends);
    }
    [Fact]
    public async Task RevokedPermissionStopsPartialBatchWithoutRetryOrRouteRepair()
    {
        using var files = new Fixture(3); var clock = new MonotonicClock(); var playback = new Playback { RejectAfter = 1 };
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status); Assert.Equal(1, playback.Sends); Assert.Equal(1, playback.Plays);
        Assert.Equal(1, result.Progress.DispatchedSteps); Assert.False(result.Progress.PlanCompleted);
    }
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task DuplicateDispatchAndDoubleBoundaryFailClosed(bool duplicate, bool twice)
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); var playback = new Playback { Duplicate = duplicate, GuardTwice = twice };
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(ResultStatus.Invalid, result.Run.Primary.Status); Assert.True(playback.Sends <= 1);
    }
    [Fact]
    public async Task FakeSuccessWithoutDispatchCannotCompletePlan()
    {
        using var files = new Fixture(); var clock = new MonotonicClock();
        var result = await Run(await files.Load(), new(clock), new Playback { SkipSend = true }, clock);
        Assert.Equal(ResultStatus.Invalid, result.Run.Primary.Status); Assert.False(result.Progress.PlanCompleted);
        Assert.Equal(0, result.Progress.CompletedSteps); Assert.Equal(0, result.Progress.DispatchedSteps);
    }
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task RealtimeRecordingCannotStartAHoldThatCannotFitItsRelease(int loseTimeOnCheck)
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 11);
        var clock = new CheckpointBoundaryClock();
        var playback = new Playback();
        playback.PreflightOverride = () =>
        {
            // At preflight only the 10s Run ceiling exists. After approval
            // the 1s action deadline is the stricter bound.
            if (playback.Checks == loseTimeOnCheck) clock.MoveTo(TimeSpan.FromMilliseconds(loseTimeOnCheck == 1 ? 9990 : 990));
            return ReplayCheck.Approved;
        };
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(0, playback.Sends);
        Assert.Equal(0, result.Progress.DispatchedSteps);
        Assert.False(result.Progress.PlanCompleted);
        Assert.Equal(RunOrigin.Budget, result.Run.Primary.Cause.Origin);
        Assert.DoesNotContain(result.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
    }

    [Theory]
    [InlineData(false, ResultStatus.TimedOut, RunReason.MaxDuration)]
    [InlineData(true, ResultStatus.Aborted, RunReason.Cancelled)]
    public async Task ClosingDuringInitialReplayCheckKeepsTheTerminalReason(bool cancel, ResultStatus status, RunReason reason)
    {
        using var files = new Fixture(gameInput: true);
        var clock = new CheckpointBoundaryClock();
        using var caller = new CancellationTokenSource();
        var playback = new Playback
        {
            PreflightOverride = () =>
            {
                if (cancel) caller.Cancel();
                else clock.MoveTo(TimeSpan.FromSeconds(10));
                return ReplayCheck.Approved;
            }
        };
        var outcome = await Run(await files.Load(), new(clock), playback, clock, token: caller.Token);
        Assert.Equal(1, playback.Checks);
        Assert.Equal(0, playback.Plays);
        Assert.Equal(0, outcome.Progress.DispatchedSteps);
        Assert.False(outcome.Progress.PlanCompleted);
        Assert.Equal(status, outcome.Run.Primary.Status);
        Assert.Equal(reason, outcome.Run.Primary.Cause.Reason);
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason is RunReason.ExecutionError or RunReason.ActionUnconfirmed);
    }

    [Fact]
    public async Task ClosingAtUiEnqueuePreservesTheUnsentWaitExpiry()
    {
        using var files = new Fixture();
        var clock = new CheckpointBoundaryClock();
        var playback = new Playback();
        playback.PreflightOverride = () =>
        {
            if (playback.Checks == 3) clock.MoveTo(TimeSpan.FromSeconds(1));
            return ReplayCheck.Approved;
        };
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(0, playback.Sends);
        Assert.Equal(RunReason.WaitExpired, outcome.Run.Primary.Cause.Reason);
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason is RunReason.ActionUnconfirmed or RunReason.ExecutionError);
    }

    [Fact]
    public async Task CancellationDuringFinalReplayCheckAbortsWithoutHostFailure()
    {
        using var files = new Fixture();
        var clock = new CheckpointBoundaryClock();
        using var caller = new CancellationTokenSource();
        var playback = new Playback();
        playback.PreflightOverride = () =>
        {
            if (playback.Checks == 3) caller.Cancel();
            return ReplayCheck.Approved;
        };
        var outcome = await Run(await files.Load(), new(clock), playback, clock, token: caller.Token);
        Assert.Equal(3, playback.Checks);
        Assert.Equal(0, playback.Sends);
        Assert.Equal(0, outcome.Progress.DispatchedSteps);
        Assert.Equal(ResultStatus.Aborted, outcome.Run.Primary.Status);
        Assert.Equal(RunReason.Cancelled, outcome.Run.Primary.Cause.Reason);
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason is RunReason.ExecutionError or RunReason.ActionUnconfirmed);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("approval")]
    [InlineData("probe")]
    [InlineData("schedule")]
    public async Task UnsentReplayCancellationSurvivesEveryDispatchProbe(string stage)
    {
        var clock = new CheckpointBoundaryClock();
        var run = new RunSession(Limits(), clock, clock);
        using var caller = new CancellationTokenSource();
        run.BindCancellation(caller.Token);
        run.BeginPreparation();
        var capture = run.ArmRunningBoundary();
        var boundary = capture.Certify(capture.RequestId, clock.Elapsed, new(clock.Elapsed, Unit(false), Unit(false)),
            "replay-cancel-probe", true);
        var armed = false;
        var checks = 0;
        boundary.InitialLifecycleFailure = () =>
        {
            if (armed && (stage == "queue" || stage == "probe" && checks == 2)) caller.Cancel();
            return null;
        };
        run.BeginRunning(boundary);
        var operation = run.ApproveReplay(1, TimeSpan.FromSeconds(1), default)!;
        using var calls = new ReplayCalls(run, operation, () =>
        {
            if (++checks == 2 && stage == "approval") caller.Cancel();
            return ReplayCheck.Approved;
        }, () => Assert.Fail("Unexpected dispatch"));
        // The owner may see the caller's cancellation before the scheduler token is cancelled.
        var send = calls.SendTimedAsync(0, begin =>
        {
            begin(() => { if (stage == "schedule") caller.Cancel(); });
            return new ReplaySend<bool>(true, true);
        }, default);
        armed = true;
        calls.Pump(default);
        var error = await Record.ExceptionAsync(() => send.AsTask());
        Assert.True(caller.IsCancellationRequested);
        Assert.Equal(RunReason.Cancelled, run.Evaluate(cancelled: true)!.Cause.Reason);
        Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);
        Assert.Equal(0, run.Budget.Snapshot.Actions);
        Assert.DoesNotContain(run.Events, e => e.Reason is RunReason.ExecutionError or RunReason.ActionFailed or RunReason.ActionUnconfirmed);
    }

    [Theory]
    [InlineData(ReplayCheck.Approved, RunReason.WaitExpired, RunOrigin.Host)]
    [InlineData(ReplayCheck.PermissionDenied, RunReason.ActionFailed, RunOrigin.Host)]
    [InlineData(ReplayCheck.InsufficientTime, RunReason.ActionFailed, RunOrigin.Budget)]
    public async Task ClosingAtTimedEnqueuePreservesDeadlineOrAdmissionRefusal(ReplayCheck finalCheck, RunReason reason, RunOrigin origin)
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 0);
        var clock = new CheckpointBoundaryClock();
        var atBoundary = false;
        var host = new SimulationHost { BeforeSend = () =>
        {
            atBoundary = true;
            if (finalCheck == ReplayCheck.Approved) clock.MoveTo(TimeSpan.FromMilliseconds(1000));
        } };
        var playback = new GuaTimedReplay(host, (_, _) => atBoundary ? finalCheck : ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.True(atBoundary);
        Assert.Equal(1, host.Begins);
        Assert.Equal(0, host.Sends);
        Assert.Equal(0, outcome.Progress.DispatchedSteps);
        Assert.Equal(reason, outcome.Run.Primary.Cause.Reason);
        Assert.Equal(origin, outcome.Run.Primary.Cause.Origin);
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason is RunReason.ExecutionError or RunReason.ActionUnconfirmed);
    }

    [Theory]
    [InlineData(GuaSegmentClock.Realtime, true)]
    [InlineData(GuaSegmentClock.Realtime, false)]
    [InlineData(GuaSegmentClock.Simulation, true)]
    [InlineData(GuaSegmentClock.Simulation, false)]
    public async Task TimedReplayReservesGuaCleanupBeforeStartingAHold(GuaSegmentClock mode, bool atApproval)
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 0);
        var clock = new CheckpointBoundaryClock();
        var host = new SimulationHost();
        if (!atApproval) host.BeforeSend = () => clock.MoveTo(TimeSpan.FromMilliseconds(950));
        var playback = new GuaTimedReplay(host, (_, starting) =>
        {
            if (atApproval && starting) clock.MoveTo(TimeSpan.FromMilliseconds(9950));
            return ReplayCheck.Approved;
        }, new(1000, 100, 100, mode, false, false));
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(0, host.Sends);
        Assert.Equal(atApproval ? 0 : 1, host.Begins);
        Assert.Equal(0, outcome.Progress.DispatchedSteps);
        Assert.Equal(RunOrigin.Budget, outcome.Run.Primary.Cause.Origin);
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
    }

    private sealed class SimulationBoundaryPlayback(CheckpointBoundaryClock clock, int receiptAt, int advanceAt) : IReplayPlayback
    {
        public bool UsesSimulationClock => true;
        public TimeSpan CleanupTimeout => TimeSpan.FromMilliseconds(600);
        public int Receipts, Advances, Cleanups;
        public ReplayCheck Check(ReplayBatch batch, bool starting = true) => ReplayCheck.Approved;
        public async ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token)
        {
            try
            {
                // Begin starts later than Runner approval. Its delay cannot extend the execution window.
                clock.MoveTo(TimeSpan.FromMilliseconds(100));
                for (int i = 0; i < batch.Count; i++)
                {
                    await calls.SendTimedAsync(i, begin =>
                    {
                        begin(() => { });
                        return new ReplaySend<bool>(true, true);
                    }, token);
                    var reply = await calls.PollAsync(i, () =>
                    {
                        if (i == 0) clock.MoveTo(TimeSpan.FromMilliseconds(receiptAt));
                        return (true, true, true);
                    }, token);
                    if (!reply.Found) return new(ReplayReceiptStatus.Unconfirmed, Receipts, true);
                    Receipts++;
                    if (i != 0) continue;
                    bool allowed = await calls.ReadAsync(() =>
                    {
                        clock.MoveTo(TimeSpan.FromMilliseconds(advanceAt));
                        try { calls.VerifyStepBoundary(); return true; }
                        catch (InvalidOperationException error) when (error.Message == "StepWindowClosed") { return false; }
                    }, token);
                    if (!allowed) return new(ReplayReceiptStatus.Failed, Receipts, true);
                    Advances++;
                }
                return new(ReplayReceiptStatus.Succeeded, Receipts, true);
            }
            finally { Cleanups++; }
        }
    }

    [Theory]
    [InlineData(399, 399, 2, 1)]
    [InlineData(400, 400, 0, 0)]
    [InlineData(450, 450, 0, 0)]
    [InlineData(399, 400, 1, 0)]
    [InlineData(399, 450, 1, 0)]
    public async Task SimulationReplayKeepsCleanupOutsideConfirmationAndAdvance(int receiptAt, int advanceAt, int receipts, int advances)
    {
        using var files = new Fixture(gameInput: true);
        var clock = new CheckpointBoundaryClock();
        var playback = new SimulationBoundaryPlayback(clock, receiptAt, advanceAt);
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(1, playback.Cleanups);
        Assert.Equal(receipts, playback.Receipts);
        Assert.Equal(advances, playback.Advances);
        Assert.Equal(advances == 1 ? 2 : 1, outcome.Progress.DispatchedSteps);
        Assert.Equal(advances == 1, outcome.Run.Primary.Status == ResultStatus.Passed);
    }

    [Fact]
    public async Task InsufficientCleanupAtEnqueueCannotCreatePhantomTimedSend()
    {
        using var files = new Fixture(gameInput: true);
        var batch = (await files.Load()).Batch(0, 2, TimeSpan.FromSeconds(1));
        var clock = new CheckpointBoundaryClock();
        var host = new SimulationHost { BeforeSend = () => clock.MoveTo(TimeSpan.FromMilliseconds(950)) };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning();
        var operation = run.ApproveReplay(2, batch.Timeout, new(playback.CleanupTimeout, playback.CleanupTimeout))!;
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => Assert.Fail("Unexpected send"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var work = playback.PlayAsync(batch, calls, timeout.Token).AsTask();
        while (!work.IsCompleted)
        {
            calls.Pump(timeout.Token);
            await Task.Delay(1, timeout.Token);
        }
        var receipt = await work;
        Assert.Equal(0, host.Sends);
        Assert.All(operation.Actions!.Deliveries, d => Assert.Equal(DeliveryState.Reserved, d));
        Assert.Equal(RunOrigin.Budget, Assert.IsType<RunFailureException>(receipt.OriginalException).Cause.Origin);
        Assert.All(playback.LastResult!.Inputs, input => Assert.Null(input.SentMilliseconds));
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status);
        Assert.True(receipt.NeutralConfirmed);
        Assert.True(playback.LastResult.CleanupSucceeded);
        operation.Complete();
        Assert.Equal(0, run.Budget.Snapshot.Actions);
        // The scheduler can finish before the owner drains the refusal posted by Pump.
        // Evaluate both in one turn, without relying on thread scheduling.
        var events = ReplayDriver.ReceiptEvents(receipt, batch.Count, calls, 0, false);
        Assert.Equal(new RunEvent(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Budget),
            run.Evaluate(candidates: events)!.Cause);
    }

    [Theory]
    [InlineData(ReplayCheck.InsufficientTime, RunReason.ActionFailed, RunOrigin.Budget)]
    [InlineData(ReplayCheck.Approved, RunReason.WaitExpired, RunOrigin.Host)]
    [InlineData(ReplayCheck.PermissionDenied, RunReason.ActionFailed, RunOrigin.Host)]
    public async Task UnsentReceiptCannotReclassifyTheOwnersRefusal(ReplayCheck finalCheck, RunReason reason, RunOrigin origin)
    {
        var clock = new CheckpointBoundaryClock();
        var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning();
        var operation = run.ApproveReplay(1, TimeSpan.FromSeconds(1), default)!;
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => Assert.Fail("Unexpected dispatch"));
        var send = calls.SendTimedAsync<bool>(0, begin =>
        {
            if (finalCheck != ReplayCheck.Approved) throw new ReplayAdmissionException(finalCheck);
            clock.MoveTo(operation.ResultDeadline);
            begin(() => Assert.Fail("Unexpected schedule stamp"));
            return new(true, true);
        }, default);
        calls.Pump(default);
        var error = await Assert.ThrowsAsync<RunFailureException>(() => send.AsTask());
        var expected = new RunEvent(reason, RunPhase.Execution, origin);
        Assert.Equal(expected, error.Cause);
        var receipt = new ReplayReceipt(ReplayReceiptStatus.Failed, 0, true);
        IReadOnlyList<RunEvent> Events(ReplayReceipt reply, int sent = 0) =>
            ReplayDriver.ReceiptEvents(reply, 1, calls, sent, false);
        var hostFailure = new RunEvent(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host);
        Assert.Equal(hostFailure, Assert.Single(Events(receipt with { NeutralConfirmed = false })));
        Assert.Equal(hostFailure, Assert.Single(Events(receipt, 1)));
        Assert.Equal(RunReason.ActionUnconfirmed, Assert.Single(Events(receipt with { Status = ReplayReceiptStatus.Unconfirmed })).Reason);
        Assert.Equal(RunReason.ReplayTimingViolation, Assert.Single(Events(receipt with { TimingViolation = true })).Reason);
        Assert.Equal(RunReason.ObservationContractViolation, Assert.Single(Events(receipt with { CompletedSteps = 1 })).Reason);
        Assert.Equal(expected, run.Evaluate(candidates: Events(receipt))!.Cause);
    }

    [Theory]
    [InlineData(750, true)]
    [InlineData(500, false)]
    public async Task InitialLeaseCheckUsesTheActualRunWindow(int lease, bool valid)
    {
        using var files = new Fixture(gameInput: true);
        var recording = Path.Combine(files.Root, "recording.json");
        var json = JsonNode.Parse(File.ReadAllText(recording))!;
        json["steps"]![0]!["arguments"]!["leaseMs"] = lease;
        File.WriteAllText(recording, json.ToJsonString());
        files.SetOffsets(0, 0);
        var clock = new CheckpointBoundaryClock();
        var host = new SimulationHost();
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var outcome = await Run(await files.Load(), new(clock), playback, clock, duration: 500);
        Assert.Equal(valid ? 2 : 0, host.Sends);
        Assert.Equal(valid, outcome.Progress.PlanCompleted);
        if (valid)
        {
            Assert.Equal(ResultStatus.Passed, outcome.Run.Primary.Status);
            Assert.Equal(400, playback.LastResult!.ExecutionTimeoutMilliseconds);
        }
        else
        {
            Assert.Equal(0, host.Begins);
            Assert.Equal(RunReason.ActionFailed, outcome.Run.Primary.Cause.Reason);
        }
    }

    [Theory]
    [InlineData(501, false, RunOrigin.Budget)]
    [InlineData(300, false, RunOrigin.Budget)]
    [InlineData(0, false, RunOrigin.Host)]
    [InlineData(0, true, RunOrigin.Host)]
    public async Task TimedReplayDistinguishesInsufficientWindowFromHostRefusal(int duration, bool shrink, RunOrigin origin)
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, duration);
        var clock = new CheckpointBoundaryClock();
        var host = new SimulationHost();
        var playback = new GuaTimedReplay(host, (_, starting) =>
        {
            if (!starting) return ReplayCheck.Unsupported;
            if (shrink) clock.MoveTo(TimeSpan.FromMilliseconds(9500));
            return ReplayCheck.Approved;
        }, new(1000, 100, 100, GuaSegmentClock.Realtime, duration == 0 && !shrink, false));
        var outcome = await Run(await files.Load(), new(clock), playback, clock, duration: shrink ? 10000 : 500);
        Assert.Equal(0, host.Begins);
        Assert.Equal(0, host.Sends);
        Assert.Equal(RunReason.ActionFailed, outcome.Run.Primary.Cause.Reason);
        Assert.Equal(origin, outcome.Run.Primary.Cause.Origin);
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(200, false)]
    public async Task TimedReplayHonorsTheShorterRunWindowIncludingGuaLateness(int remaining, bool fits)
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 0);
        var clock = new CheckpointBoundaryClock();
        var host = new SimulationHost();
        var playback = new GuaTimedReplay(host, (_, starting) =>
        {
            if (starting) clock.MoveTo(TimeSpan.FromMilliseconds(10000 - remaining));
            return ReplayCheck.Approved;
        }, new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(fits ? 2 : 0, host.Sends);
        Assert.Equal(fits, outcome.Progress.PlanCompleted);
        if (fits)
        {
            Assert.Equal(ResultStatus.Passed, outcome.Run.Primary.Status);
            Assert.Equal(remaining - 100, playback.LastResult!.ExecutionTimeoutMilliseconds);
            Assert.Equal(100, playback.LastResult.CleanupTimeoutMilliseconds);
        }
        else
        {
            Assert.Equal(0, host.Begins);
            Assert.Equal(RunOrigin.Budget, outcome.Run.Primary.Cause.Origin);
        }
    }

    [Fact]
    public async Task WholeBatchBudgetRejectionNeverPartiallyStarts()
    {
        using var files = new Fixture(3); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock), playback, clock, actions: 2);
        Assert.Equal(0, playback.Sends); Assert.False(result.Progress.PlanCompleted); Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status);
    }
    [Fact]
    public async Task MandatoryFailureMonitoringContinuesAfterInitialGoal()
    {
        using var files = new Fixture(failure: true); var clock = new MonotonicClock(); var feed = new Feed(clock);
        var playback = new Playback { AfterPlayback = () => feed.Failure = true };
        var result = await Run(await files.Load(), feed, playback, clock);
        Assert.Equal(RunReason.FailureCondition, result.Run.Primary.Cause.Reason); Assert.True(result.Progress.GoalVerified);
    }
    [Fact]
    public async Task OnGoalRetainsSuccessUntilQueuedActionReceiptSettles()
    {
        using var files = new Fixture(1, completion: "onGoal"); var clock = new MonotonicClock();
        var feed = new Feed(clock) { Goal = false };
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playback = new Playback { OnSend = () => feed.Goal = true,
            BeforeResult = async token => { await captured.Task.WaitAsync(token); await Task.Delay(50, token); } };
        feed.OnCapture = () => { if (feed.Goal) captured.TrySetResult(); };
        var result = await Run(await files.Load(), feed, playback, clock, actions: 1);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status);
        Assert.True(result.Progress.GoalVerified); Assert.Equal(1, playback.Sends);
        Assert.True(result.Progress.PlanCompleted); Assert.Null(result.Progress.OmittedFromStep);
    }
    [Theory]
    [InlineData(0, "afterPlan", true)]
    [InlineData(2, "onGoal", true)]
    [InlineData(2, "afterPlan", false)]
    public async Task ZeroScenarioActionCeilingNeverDispatches(int steps, string completion, bool passes)
    {
        using var files = new Fixture(steps, completion, maxActions: 0); var clock = new MonotonicClock();
        var playback = new Playback();
        var result = await Run(await files.Load(), new(clock), playback, clock, actions: 1);
        Assert.Equal(passes ? ResultStatus.Passed : ResultStatus.Failed, result.Run.Primary.Status);
        Assert.Equal(0, playback.Sends); Assert.Equal(0, result.Progress.DispatchedSteps);
        if (!passes) Assert.Equal(RunReason.ActionsExhausted, result.Run.Primary.Cause.Reason);
    }
    [Fact]
    public async Task AlreadyFaultedLosingNotificationCannotPassAfterQueueWake()
    {
        var clock = new MonotonicClock(); var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning();
        var losing = new IOException("authoritative observation notification failed");
        Func<CancellationToken, ValueTask>[] waits = [ _ => ValueTask.CompletedTask, _ => new(Task.FromException(losing)) ];
        var method = typeof(ReplayDriver).GetMethod("WaitAnyAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        await ((ValueTask)method.Invoke(null, [run, CancellationToken.None, waits])!);
        run.Evaluate();
        Assert.Equal(ResultStatus.Failed, run.Primary?.Status);
        Assert.Equal(RunReason.ExecutionError, run.Primary?.Cause.Reason);
        Assert.Contains(run.Exceptions, e => e.Type == typeof(IOException).FullName);
    }
    [Fact]
    public async Task CompletedRecordingWithoutGoalCannotPass()
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock) { Goal = false }, playback, clock, actions: 2);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status); Assert.True(result.Progress.PlanCompleted);
        Assert.Equal(2, result.Progress.CompletedSteps); Assert.False(result.Progress.GoalVerified);
    }
    [Fact]
    public async Task GoalCanArriveAfterFinalActionBudgetIsExhausted()
    {
        using var files = new Fixture();
        var clock = new CheckpointBoundaryClock();
        var feed = new Feed(clock) { Goal = false };
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playback = new Playback { AfterPlayback = () => finished.TrySetResult() };
        feed.WaitForChange = async token =>
        {
            await finished.Task.WaitAsync(token);
            Volatile.Write(ref feed.Goal, true);
        };
        var result = await Run(await files.Load(), feed, playback, clock, actions: 2).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.True(result.Progress.PlanCompleted);
        Assert.True(result.Progress.GoalVerified); Assert.Equal(2, playback.Sends);
    }
    [Fact]
    public async Task FailedIntermediateCheckpointDoesNotPlayLaterSuffix()
    {
        using var files = new Fixture(checkpoints: [1]); var clock = new MonotonicClock(); var playback = new Playback();
        var result = await Run(await files.Load(), new(clock) { Checkpoint = false }, playback, clock);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status); Assert.Equal(1, playback.Sends);
        Assert.Equal(0, result.Progress.CompletedCheckpoints); Assert.False(result.Progress.PlanCompleted);
    }
    [Fact]
    public async Task SameCaptureMalformedCheckpointCannotBeHiddenByOnGoalSuccess()
    {
        using var files = new Fixture(completion: "onGoal", checkpoints: [0]); var replay = await files.Load();
        var malformed = new ConditionObservationUnit([KeyValuePair.Create("$", new ConditionLeafObservation("source:epoch:scope", true,
            [new ConditionTargetObservation("source:epoch:buy", "{\"type\":\"bool\",\"value\":\"bad\"}")], true))]);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var clock = new MonotonicClock(); var feed = new Feed(clock) { Goal = false, PointOverride = malformed };
            feed.OnCapture = () => { if (feed.CheckpointCaptures > 0) feed.Goal = true; };
            var playback = new Playback(); var result = await Run(replay, feed, playback, clock);
            Assert.Equal(ResultStatus.Invalid, result.Run.Primary.Status); Assert.Equal(0, playback.Sends);
        }
    }
    [Theory]
    [InlineData("future")]
    [InlineData("beforeArrival")]
    [InlineData("nullCheckpoint")]
    [InlineData("nullRun")]
    public async Task InvalidCheckpointEnvelopeIsContractFailure(string fault)
    {
        using var files = new Fixture(checkpoints: [0]); var clock = new MonotonicClock();
        var feed = new Feed(clock)
        {
            EnvelopeOverride = unit => fault switch
            {
                "future" => unit with { Run = unit.Run with { CapturedAt = TimeSpan.FromDays(1) } },
                "beforeArrival" => unit with { Run = unit.Run with { CapturedAt = TimeSpan.Zero } },
                "nullCheckpoint" => unit with { Checkpoint = null! },
                _ => unit with { Run = null! }
            }
        };
        var playback = new Playback(); var result = await Run(await files.Load(), feed, playback, clock);
        Assert.Equal(ResultStatus.Invalid, result.Run.Primary.Status);
        Assert.Equal(RunReason.ObservationContractViolation, result.Run.Primary.Cause.Reason);
        Assert.Equal(0, playback.Sends);
    }
    private sealed class EarlyFrozenClock : IClock
    {
        public TimeSpan Elapsed => TimeSpan.Zero;
        public int Delays;
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token = default)
        { token.ThrowIfCancellationRequested(); Delays++; return ValueTask.CompletedTask; }
    }
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task LateTrueCheckpointCaptureCannotExtendPrivateDeadline(int boundary)
    {
        using var files = new Fixture(checkpoints: [boundary]);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!;
        plan["checkpoints"]![0]!["timeoutMilliseconds"] = 20;
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var clock = new MonotonicClock(); var playback = new Playback();
        var feed = new Feed(clock) { BeforeCheckpointCapture = (_, token) => new(Task.Delay(100, token)) };
        var result = await Run(await files.Load(), feed, playback, clock);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status);
        Assert.Equal(RunReason.WaitExpired, result.Run.Primary.Cause.Reason);
        Assert.Equal(boundary, playback.Sends); Assert.Equal(0, result.Progress.CompletedCheckpoints);
        Assert.False(result.Progress.PlanCompleted);
    }
    [Fact]
    public async Task AcknowledgedSendWithoutGuardConsumesUncertainAttempt()
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); var playback = new Playback { OmitGuard = true };
        RunSession? owner = null;
        var result = await Run(await files.Load(), new(clock), playback, clock, inspect: run => owner = run);
        Assert.Equal(ResultStatus.Invalid, result.Run.Primary.Status);
        Assert.Equal(1, owner!.Budget.Snapshot.Actions); Assert.Equal(0, owner.Budget.Snapshot.ReservedActions);
        Assert.Equal(1, result.Progress.DispatchedSteps); Assert.Equal(0, result.Progress.CompletedSteps);
        Assert.Equal(1, playback.Sends); Assert.False(result.Progress.PlanCompleted);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task RepeatedReachedCheckpointsEachHaveFreshFiniteWindow(int boundary)
    {
        using var files = new Fixture(checkpoints: [boundary, boundary]);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!;
        foreach (var point in plan["checkpoints"]!.AsArray()) point!["timeoutMilliseconds"] = 1500;
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var delayed = new HashSet<PreparedCondition>();
        var clock = new CheckpointBoundaryClock(); var feed = new Feed(clock)
        { BeforeCheckpointCapture = (point, _) => { if (delayed.Add(point)) clock.MoveTo(clock.Elapsed + TimeSpan.FromMilliseconds(1100)); return ValueTask.CompletedTask; } };
        var result = await Run(await files.Load(), feed, new Playback(), clock, actions: 2);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status);
        Assert.Equal(2, result.Progress.CompletedCheckpoints); Assert.True(result.Progress.PlanCompleted);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnGoalMustSettleAlreadyReachedCheckpoint(bool satisfies)
    {
        using var files = new Fixture(completion: "onGoal", checkpoints: [0]);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!;
        plan["checkpoints"]![0]!["timeoutMilliseconds"] = 1000; File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var clock = new CheckpointBoundaryClock(); var feed = new Feed(clock) { Goal = false, Checkpoint = false };
        feed.OnCapture = () => { if (feed.CheckpointCaptures > 0) feed.Goal = true; };
        feed.OnWait = () => { clock.MoveTo(satisfies ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromMilliseconds(1000)); feed.Checkpoint = satisfies; };
        var playback = new Playback(); var result = await Run(await files.Load(), feed, playback, clock);
        Assert.Equal(satisfies ? ResultStatus.Passed : ResultStatus.Failed, result.Run.Primary.Status);
        if (!satisfies) Assert.Equal(RunReason.WaitExpired, result.Run.Primary.Cause.Reason);
        else Assert.Equal(0, result.Progress.OmittedFromStep);
        Assert.Equal(satisfies ? 1 : 0, result.Progress.CompletedCheckpoints); Assert.Equal(0, playback.Sends);
    }
    private sealed class CheckpointBoundaryClock : IClock
    {
        public TimeSpan Elapsed { get; private set; }
        public void MoveTo(TimeSpan boundary) => Elapsed = boundary;
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token)
            => new(Task.Delay(Timeout.InfiniteTimeSpan, token));
    }
    [Theory]
    [InlineData(999, true, true, RunReason.Cancelled)]
    [InlineData(999, false, true, RunReason.ActionFailed)]
    [InlineData(999, true, false, RunReason.WaitExpired)]
    [InlineData(999, false, false, RunReason.ActionFailed)]
    [InlineData(1000, true, true, RunReason.ActionUnconfirmed)]
    [InlineData(1000, false, true, RunReason.ActionUnconfirmed)]
    [InlineData(1000, true, false, RunReason.ActionUnconfirmed)]
    [InlineData(1000, false, false, RunReason.ActionUnconfirmed)]
    public async Task CorrelatedPollMustReturnBeforeResultDeadline(int receivedAt, bool success, bool cancel, RunReason expected)
    {
        var clock = new CheckpointBoundaryClock();
        var run = new RunSession(Limits(), clock, clock, policy: CompletionPolicy.AfterPlan);
        run.BeginPreparation(); run.BeginRunning();
        var operation = run.ApproveReplay(2, TimeSpan.FromSeconds(2), default)!;
        Assert.Equal(TimeSpan.FromSeconds(1), operation.ResultDeadline);
        var progress = 0;
        using var calls = new ReplayCalls(run, operation, () => ReplayCheck.Approved, () => { }, count => progress = count);
        var send = calls.SendAsync(0, begin => { begin(); return new ReplaySend<bool>(true, true); }, default);
        calls.Pump(default);
        Assert.True(await send);
        var poll = calls.PollAsync(0, () =>
        {
            clock.MoveTo(TimeSpan.FromMilliseconds(receivedAt));
            return (true, 88, success);
        }, default);
        calls.Pump(default);
        var observed = await poll;
        var onTime = receivedAt < 1000;
        Assert.Equal(onTime ? 1 : 0, calls.ConfirmedCount);
        Assert.Equal(calls.ConfirmedCount, progress);
        Assert.Equal(onTime, observed.Found);
        Assert.False(operation.ResultConfirmed);
        if (!cancel) clock.MoveTo(operation.ResultDeadline);
        Assert.Equal(expected, run.Evaluate(cancelled: cancel)!.Cause.Reason);
        Assert.Equal(onTime ? 0 : 1, run.Events.Count(e => e.Reason == RunReason.ActionUnconfirmed));
        Assert.Equal(!cancel || !onTime ? 1 : 0, run.Events.Count(e => e.Reason == RunReason.WaitExpired));
        Assert.Equal(cancel, run.Events.Any(e => e.Reason == RunReason.Cancelled));
        Assert.Equal(onTime && !success, run.Events.Any(e => e.Reason == RunReason.ActionFailed));
        Assert.Equal(1, run.Budget.Snapshot.Actions);
    }
    [Theory]
    [InlineData(999, true)]
    [InlineData(1000, false)]
    public async Task BatchReceiptCannotAddUnconfirmedProgressAtDeadline(int receivedAt, bool onTime)
    {
        using var files = new Fixture(1);
        var clock = new CheckpointBoundaryClock();
        var playback = new Playback { AfterPlayback = () => clock.MoveTo(TimeSpan.FromMilliseconds(receivedAt)) };
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(onTime ? RunReason.GoalSatisfied : RunReason.ActionUnconfirmed, outcome.Run.Primary.Cause.Reason);
        Assert.Equal(onTime ? 0 : 1, outcome.Run.Events.Count(e => e.Reason == RunReason.WaitExpired));
        Assert.Equal(1, outcome.Progress.DispatchedSteps);
        Assert.Equal(onTime ? 1 : 0, outcome.Progress.CompletedSteps);
        Assert.Equal(onTime, outcome.Progress.PlanCompleted);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EarlyUnconfirmedReceiptRecordsOneCauseAndKeepsTimingFailure(bool late)
    {
        using var files = new Fixture(1);
        var clock = new MonotonicClock();
        var playback = new Playback { ReceiptOverride = new(ReplayReceiptStatus.Unconfirmed, 0, true) { TimingViolation = late } };
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(RunReason.ActionUnconfirmed, outcome.Run.Primary.Cause.Reason);
        Assert.Single(outcome.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
        Assert.Equal(late, outcome.Run.Events.Any(e => e.Reason == RunReason.ReplayTimingViolation));
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason == RunReason.WaitExpired);
        Assert.Equal(1, outcome.Progress.DispatchedSteps);
        Assert.Equal(0, outcome.Progress.CompletedSteps);
        Assert.False(outcome.Progress.PlanCompleted);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GoalAtReachedBoundaryCannotSkipFalseCheckpoint(int boundary)
    {
        using var files = new Fixture(1, "onGoal", [boundary]); var clock = new CheckpointBoundaryClock();
        var feed = new Feed(clock) { Goal = boundary == 0, Checkpoint = false };
        feed.OnWait = () => { if (feed.CheckpointCaptures > 0) clock.MoveTo(TimeSpan.FromMilliseconds(1000)); };
        var playback = new Playback { OnSend = () => feed.Goal = true };
        var result = await Run(await files.Load(), feed, playback, clock);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status);
        Assert.Equal(RunReason.WaitExpired, result.Run.Primary.Cause.Reason);
        Assert.Equal(boundary, playback.Sends); Assert.Equal(0, result.Progress.CompletedCheckpoints);
    }
    [Theory]
    [InlineData(false, RunReason.Cancelled)]
    [InlineData(true, RunReason.ActionUnconfirmed)]
    public async Task ConfirmedActionBeforeCancellationLeavesOnlyLaterSendsUnconfirmed(bool sendSecond, RunReason expected)
    {
        var clock = new MonotonicClock();
        var run = new RunSession(Limits(), clock, clock, policy: CompletionPolicy.AfterPlan);
        run.BeginPreparation(); run.BeginRunning();
        var batch = run.ApproveOperation(2, TimeSpan.FromSeconds(2))!;
        using var calls = new ReplayCalls(run, batch, () => ReplayCheck.Approved, () => { });
        async Task Send(int index)
        {
            var sent = calls.SendAsync(index, begin => { begin(); return new ReplaySend<bool>(true, true); }, default);
            calls.Pump(default);
            Assert.True(await sent);
        }
        await Send(0);
        var poll = calls.PollAsync(0, () => (true, 1, true), default);
        calls.Pump(default);
        Assert.True((await poll).Found);
        if (sendSecond) await Send(1);
        Assert.False(batch.ResultConfirmed);
        Assert.Equal(expected, run.Evaluate(cancelled: true)!.Cause.Reason);
        Assert.Equal(sendSecond, run.Events.Any(e => e.Reason == RunReason.ActionUnconfirmed));
        Assert.Equal(sendSecond ? 2 : 1, run.Budget.Snapshot.Actions);
        Assert.Equal(0, run.Budget.Snapshot.ReservedActions);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitTypeMismatchOrPrivateRecheckStopsBeforeDispatchWithContractViolation(bool recheck)
    {
        using var files = new Fixture(1);
        var clock = new MonotonicClock();
        var playback = new Playback { WrongWaitType = !recheck, PrivateRecheck = recheck };
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(ResultStatus.Invalid, outcome.Run.Primary.Status);
        Assert.Equal(new RunEvent(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract),
            outcome.Run.Primary.Cause);
        Assert.Single(outcome.Run.Events, e => e.Reason == RunReason.ObservationContractViolation);
        Assert.Equal(0, playback.Sends);
        Assert.Equal(0, outcome.Progress.DispatchedSteps);
        Assert.False(outcome.Progress.PlanCompleted);
        Assert.DoesNotContain(outcome.Run.Events, e => e.Reason is RunReason.ActionUnconfirmed or RunReason.ExecutionError);
    }
    [Fact]
    public async Task FailedReceiptSurvivesCancellationBeforeBatchConfirmation()
    {
        var clock = new MonotonicClock();
        var run = new RunSession(Limits(), clock, clock, policy: CompletionPolicy.AfterPlan);
        run.BeginPreparation(); run.BeginRunning();
        var batch = run.ApproveOperation(2, TimeSpan.FromSeconds(2))!;
        using var calls = new ReplayCalls(run, batch, () => ReplayCheck.Approved, () => { });
        var sent = calls.SendAsync(0, begin => { begin(); return new ReplaySend<bool>(true, true); }, default);
        calls.Pump(default);
        Assert.True(await sent);
        var poll = calls.PollAsync(0, () => (true, 1, false), default);
        calls.Pump(default);
        Assert.False((await poll).Succeeded);
        Assert.False(batch.ResultConfirmed);
        Assert.Equal(RunReason.ActionFailed, run.Evaluate(cancelled: true)!.Cause.Reason);
        Assert.Contains(run.Events, e => e.Reason == RunReason.Cancelled);
        Assert.DoesNotContain(run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueuedCallRetainsSuppliedCancellationToken(bool send)
    {
        var clock = new MonotonicClock(); var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning(); using var cancellation = new CancellationTokenSource();
        using var calls = new ReplayCalls(run, run.ApproveOperation(1, TimeSpan.FromSeconds(2))!, () => ReplayCheck.Approved, () => { });
        var called = false;
        var waiting = send ? calls.SendAsync(0, _ => { called = true; return new ReplaySend<bool>(true, true); }, cancellation.Token).AsTask()
            : calls.ReadAsync(() => { called = true; return true; }, cancellation.Token).AsTask();
        cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(cancellation.Token, exception.CancellationToken); Assert.False(called);
        Assert.IsType<OperationCanceledException>(FiniteOperation.NormalizeCancellation(exception, cancellation.Token, cancellation.Token));
    }
    [Fact]
    public async Task FullQueuedWriterRetainsSuppliedCancellationToken()
    {
        var clock = new MonotonicClock(); var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning(); using var cancellation = new CancellationTokenSource();
        using var calls = new ReplayCalls(run, run.ApproveOperation(1, TimeSpan.FromSeconds(2))!, () => ReplayCheck.Approved, () => { });
        var first = calls.ReadAsync(() => true, default).AsTask(); var called = false;
        var second = calls.ReadAsync(() => { called = true; return true; }, cancellation.Token).AsTask();
        cancellation.Cancel();
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        Assert.Equal(cancellation.Token, exception.CancellationToken); Assert.False(called);
        calls.Dispose(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
    }
    [Theory]
    [InlineData("recorded", false)]
    [InlineData("recorded", true)]
    [InlineData("conditionSynchronized", true)]
    public async Task RecordedAutomaticChunkCannotRebaseOriginalTiming(string timing, bool gameInput)
    {
        using var files = new Fixture(1001, gameInput: gameInput, maxActions: 2000);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!; plan["timing"] = timing;
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var error = await Assert.ThrowsAsync<ArgumentException>(() => files.Load().AsTask());
        Assert.Equal("ReplayAutomaticTimingUnsupported", error.Message);
    }
    [Theory]
    [InlineData(1000, "recorded", false)]
    [InlineData(1001, "conditionSynchronized", true)]
    public async Task SegmentsWithinSupportedPlanBoundariesRemainSupported(int steps, string timing, bool checkpoint)
    {
        using var files = new Fixture(steps, checkpoints: checkpoint ? [1000] : [], maxActions: 2000);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!; plan["timing"] = timing;
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        Assert.Equal(steps, (await files.Load()).StepCount);
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task GoalCannotSkipSecondCheckpointAtSameBoundary(int boundary)
    {
        using var files = new Fixture(1, "onGoal", [boundary, boundary]); var clock = new CheckpointBoundaryClock();
        var feed = new Feed(clock) { Goal = boundary == 0 };
        var first = default(PreparedCondition);
        feed.BeforeCheckpointCapture = (point, _) => { first ??= point; feed.Checkpoint = ReferenceEquals(first, point); return ValueTask.CompletedTask; };
        feed.OnWait = () => { if (feed.CheckpointCaptures > 0 && !feed.Checkpoint) clock.MoveTo(TimeSpan.FromMilliseconds(1000)); };
        var result = await Run(await files.Load(), feed, new Playback { OnSend = () => feed.Goal = true }, clock);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status); Assert.Equal(RunReason.WaitExpired, result.Run.Primary.Cause.Reason);
        Assert.Equal(1, result.Progress.CompletedCheckpoints);
    }
    [Theory]
    [InlineData("failure", RunReason.FailureCondition)]
    [InlineData("cancel", RunReason.Cancelled)]
    [InlineData("deadline", RunReason.MaxDuration)]
    [InlineData("deadlineError", RunReason.ExecutionError)]
    [InlineData("lifecycle", RunReason.ExecutionError)]
    [InlineData("clock", RunReason.InvalidContract)]
    public async Task InitialRegistrationFaultRetainsCertifiedEvidenceAndPriority(string mode, RunReason expected)
    {
        var clock = new CheckpointBoundaryClock(); using var cancellation = new CancellationTokenSource();
        var condition = PreparedCondition.Create(JsonNode.Parse(Assertion)!.AsObject(), new(10, 1000));
        var run = new RunSession(Limits(), clock, clock, condition, condition); var executes = 0; var hooks = 0; var exited = false;
        var original = new IOException("registration failed");
        var result = await RunExecutor.ExecuteAsync(run, clock, new OwnedCleanup(), (owner, _, _) =>
        {
            var capture = owner.ArmRunningBoundary();
            var boundary = capture.Certify(capture.RequestId, clock.Elapsed, new(clock.Elapsed, Unit(true), Unit(mode is "failure" or "clock")), "synchronized-hook-test", true);
            boundary.InitialLifecycleFailure = () => exited ? new(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host)) : null;
            return ValueTask.FromResult(boundary);
        }, (_, _) => { executes++; return ValueTask.FromResult(true); }, cancellation.Token, confirmPrimary: null, registerInitialObservation: _ =>
        {
            hooks++;
            if (mode == "cancel") { cancellation.Cancel(); throw new OperationCanceledException(cancellation.Token); }
            if (mode is "deadline" or "deadlineError") clock.MoveTo(TimeSpan.FromSeconds(10));
            if (mode == "deadline") throw FiniteOperation.DeadlineReached("hook deadline");
            if (mode == "clock") throw new ClockProviderException(original);
            exited = mode == "lifecycle"; throw original;
        });
        Assert.Equal(expected, result.Primary.Cause.Reason); Assert.Equal(1, hooks); Assert.Equal(0, executes);
        if (mode is "failure" or "clock") Assert.Contains(result.Events, e => e.Reason == RunReason.FailureCondition);
        if (mode is "deadline" or "deadlineError") Assert.Contains(result.Events, e => e.Reason == RunReason.MaxDuration);
        if (mode == "lifecycle") Assert.Equal(RunOrigin.Host, result.Primary.Cause.Origin);
        if (mode is not ("cancel" or "deadline")) Assert.Contains(result.Exceptions, e => e.Type == typeof(IOException).FullName);
    }
    [Fact]
    public async Task OnGoalStopsReservedSuffixWhileFirstReceiptSettles()
    {
        using var files = new Fixture(completion: "onGoal"); var clock = new MonotonicClock(); var feed = new Feed(clock) { Goal = false };
        var captured = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        feed.OnCapture = () => { if (feed.Goal) captured.TrySetResult(true); };
        var playback = new Playback { OnSend = () => feed.Goal = true,
            BetweenSends = async token => { await captured.Task.WaitAsync(token); await Task.Delay(30, token); } };
        RunSession? owner = null;
        var result = await Run(await files.Load(), feed, playback, clock, inspect: run => owner = run);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.Equal(1, playback.Sends);
        Assert.Equal(1, result.Progress.CompletedSteps); Assert.Equal(1, result.Progress.OmittedFromStep);
        Assert.Equal(1, owner!.Budget.Snapshot.Actions); Assert.Equal(0, owner.Budget.Snapshot.ReservedActions);
    }
    [Fact]
    public async Task PrivateTemporalCheckpointRejectsEarlyFrozenClockWake()
    {
        using var files = new Fixture(checkpoints: [0]);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!;
        plan["checkpoints"]![0]!["condition"] = new JsonObject
        { ["kind"] = "time", ["forMilliseconds"] = 20, ["condition"] = JsonNode.Parse(Assertion) };
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var real = new MonotonicClock(); var condition = new EarlyFrozenClock();
        var childUnit = new ConditionObservationUnit([KeyValuePair.Create("$/condition", Unit(true).Leaves["$"])]);
        var feed = new Feed(condition) { PointOverride = childUnit }; var playback = new Playback();
        var result = await Run(await files.Load(), feed, playback, real, conditionClock: condition);
        Assert.Equal(ResultStatus.Invalid, result.Run.Primary.Status);
        Assert.Equal(RunOrigin.Clock, result.Run.Primary.Cause.Origin);
        Assert.Equal(RunReason.InvalidContract, result.Run.Primary.Cause.Reason);
        Assert.InRange(condition.Delays, 1, 2); Assert.InRange(feed.CheckpointCaptures, 1, 3);
        Assert.Equal(0, playback.Sends);
    }
    [Fact]
    public async Task RecordedNativeTrialRequiresReleaseAndBindsTheReviewedRunAfterSourceRemoval()
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 50);
        var manager = Plans(files);
        var source = Path.Combine(files.Root, "recording.json");
        var path = await manager.CreateAsync(Path.Combine(files.Root, "scenario.json"), source, [files.Root], "recorded");
        File.Delete(source);
        var candidate = await manager.ReviewAsync(path);
        Assert.Equal("recorded", candidate.Timing);
        Assert.False(candidate.ReadyForApproval);
        async Task<string> Play(bool failRelease)
        {
            using var runtime = new GuaRuntime();
            runtime.EnableGameInput(GuaGameInputCapabilities.Keyboard, () => { });
            var playback = new GuaTimedReplay(new GuaRuntimeSegmentHost(runtime, adapterAppliesInOrder: true),
                (batch, _) => batch.Timing == "recorded" && batch.Count == 2 ? ReplayCheck.Approved : ReplayCheck.PermissionDenied,
                new(1000, 300, 300, GuaSegmentClock.Realtime, false, false));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var trial = Trial(files, manager, path, playback: playback);
            var requests = await PumpNative(runtime, trial, failRelease, deadline.Token);
            Assert.Equal([GuaGameInputOperation.Down, GuaGameInputOperation.Up, GuaGameInputOperation.ReleaseAll], requests);
            Assert.True(playback.LastResult!.NeutralConfirmed);
            Assert.Equal([0L, 50L], playback.LastResult.Inputs.Select(i => i.ScheduledMilliseconds));
            return await trial;
        }
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => Play(true));
        Assert.Equal("FullReplayRequired", error.Message);
        Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(path)!, "trial-*"));
        var id = await Play(false);
        var reviewed = await manager.ReviewAsync(path, id);
        Assert.True(reviewed.ReadyForApproval);
        Assert.Equal(2, reviewed.Trial!.Progress.CompletedSteps);
        await manager.AcceptAsync(path, id, true, true);
        var next = await Play(false);
        var adopted = await manager.ReviewAsync(path, next);
        Assert.Equal(candidate.RecordingSha256, adopted.RecordingSha256);
        Assert.Equal(id, adopted.AcceptedTrialId);
        Assert.Equal(reviewed.Trial.RunId, adopted.AcceptedRunId);
        Assert.NotEqual(adopted.AcceptedRunId, adopted.Trial!.RunId);
        Assert.False(adopted.ReadyForApproval);
    }

    private static async Task<List<GuaGameInputOperation>> PumpNative(GuaRuntime runtime, Task run, bool failRelease, CancellationToken token)
    {
        var requests = new List<GuaGameInputOperation>();
        while (!run.IsCompleted)
        {
            while (runtime.TryConsumeGameInput(out var request))
            {
                requests.Add(request.Operation);
                var failed = failRelease && request.Operation == GuaGameInputOperation.Up;
                runtime.CompleteGameInput(request, !failed, failed ? 1 : 0);
            }
            await Task.Delay(1, token);
        }
        return requests;
    }

    [Theory]
    [InlineData("recorded", false, 0)]
    [InlineData("recorded", true, 50)]
    [InlineData("conditionSynchronized", false, 50)]
    public async Task NativeTimedRecordingRequiresOrderedNormalReleaseBeforePassing(string timing, bool failRelease, int releaseOffset)
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, releaseOffset);
        var plan = JsonNode.Parse(File.ReadAllText(files.PlanPath))!;
        plan["timing"] = timing;
        File.WriteAllText(files.PlanPath, plan.ToJsonString());
        var replay = await files.Load();
        using var runtime = new GuaRuntime();
        runtime.EnableGameInput(GuaGameInputCapabilities.Keyboard, () => { });
        // This test host consumes and applies requests synchronously in FIFO order.
        // It makes no claim about application times inside a game engine.
        var playback = new GuaTimedReplay(new GuaRuntimeSegmentHost(runtime, adapterAppliesInOrder: true),
            (batch, _) => batch.Timing == timing && batch.Count == 2 && batch.BeforeStep == 0
                ? ReplayCheck.Approved : ReplayCheck.PermissionDenied, new(1000, 300, 300, GuaSegmentClock.Realtime, false, false));
        var clock = new MonotonicClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var run = Run(replay, new(clock), playback, clock, token: deadline.Token);
        var requests = await PumpNative(runtime, run, failRelease, deadline.Token);
        var outcome = await run;
        Assert.Equal([GuaGameInputOperation.Down, GuaGameInputOperation.Up], requests.Where(r => r != GuaGameInputOperation.ReleaseAll));
        Assert.Equal(GuaGameInputOperation.ReleaseAll, requests[^1]);
        var evidence = Assert.IsType<GuaTimedSegmentResult>(playback.LastResult);
        Assert.Equal(GuaSegmentClock.Realtime, evidence.Clock);
        Assert.Equal([0L, releaseOffset], evidence.Inputs.Select(input => input.ScheduledMilliseconds));
        Assert.All(evidence.Inputs, input =>
        {
            Assert.NotNull(input.RequestId);
            Assert.True(input.SentMilliseconds >= input.ScheduledMilliseconds);
            Assert.True(input.ResultReceivedMilliseconds >= input.SentMilliseconds);
            Assert.Null(input.HostAppliedMilliseconds);
        });
        Assert.False(evidence.ApplicationTimingConfirmed);
        Assert.True(evidence.NeutralConfirmed);
        Assert.True(evidence.CleanupSucceeded);
        Assert.True(outcome.Progress.GoalVerified);
        Assert.Equal(2, outcome.Progress.DispatchedSteps);
        Assert.Equal(2, outcome.Progress.CompletedSteps);
        Assert.Equal(!failRelease, outcome.Progress.PlanCompleted);
        Assert.Equal(failRelease ? RunReason.ActionFailed : RunReason.GoalSatisfied, outcome.Run.Primary.Cause.Reason);
    }

    [Fact]
    public async Task OnGoalReleasesHeldPrefixWithoutWaitingForStoppedSimulation()
    {
        using var files = new Fixture(completion: "onGoal", gameInput: true);
        files.SetOffsets(0, 100);
        var clock = new MonotonicClock(); var feed = new Feed(clock) { Goal = false };
        var host = new SimulationHost { OnSend = () => feed.Goal = true };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var result = await Run(await files.Load(), feed, playback, clock);
        Assert.True(result.Progress.GoalVerified);
        Assert.Equal(1, host.Sends);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status);
        Assert.True(host.Releases > 0); Assert.Equal(1, host.Ends);
        Assert.True(playback.LastResult!.NeutralConfirmed);
        Assert.False(result.Progress.PlanCompleted);
        Assert.Equal(1, result.Progress.CompletedSteps);
        Assert.Equal(1, result.Progress.OmittedFromStep);
    }

    private sealed class AdmissionClock : IClock
    {
        private readonly MonotonicClock clock = new();
        public Action? OnSample { get; set; }
        public TimeSpan Elapsed { get { OnSample?.Invoke(); return clock.Elapsed; } }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token) => clock.DelayAsync(duration, token);
    }
    [Fact]
    public void BlockingScheduleGuardCannotExtendRealDispatchDeadline()
    {
        var clock = new CheckpointBoundaryClock();
        var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning();
        var operation = run.ApproveOperation(1, TimeSpan.FromMilliseconds(10))!;
        // The external clock intentionally does not advance during Gua's
        // callback. Only the elapsed lower bound can revoke this reservation.
        var failure = Assert.Throws<RunFailureException>(() => operation.BeginDispatch(0, () => Thread.Sleep(30)));
        Assert.Equal(RunReason.WaitExpired, failure.Cause.Reason);
        Assert.Equal(DeliveryState.Reserved, operation.Actions!.Deliveries[0]);
        operation.Complete();
        Assert.Equal(0, run.Budget.Snapshot.Actions);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimingGuardIncludesFinalAdmissionAndPreservesLateCause(bool lateDuringClockProbe)
    {
        using var files = new Fixture(gameInput: true); var replay = await files.Load();
        var clock = new AdmissionClock(); var host = new SimulationHost();
        var atSend = false;
        var dispatchReads = 0;
        host.BeforeSend = () =>
        {
            atSend = true;
            var ownerThread = Environment.CurrentManagedThreadId;
            // The final real-time sample follows lifecycle probing. If it
            // consumes the allowance, Gua must stop before the first enqueue.
            if (lateDuringClockProbe) clock.OnSample = () =>
            {
                if (Environment.CurrentManagedThreadId == ownerThread && ++dispatchReads == 2)
                    host.SimulationMilliseconds = 101;
            };
        };
        var playback = new GuaTimedReplay(host, (_, _) =>
        {
            if (atSend && !lateDuringClockProbe) host.SimulationMilliseconds = 101;
            return ReplayCheck.Approved;
        }, new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var outcome = await Run(replay, new(clock), playback, clock);
        Assert.Equal(1, host.Begins);
        Assert.True(atSend);
        if (lateDuringClockProbe) Assert.True(dispatchReads >= 2);
        Assert.Equal(0, host.Sends);
        Assert.Equal(0, outcome.Progress.DispatchedSteps);
        Assert.False(outcome.Progress.PlanCompleted);
        Assert.Equal(RunReason.ReplayTimingViolation, outcome.Run.Primary.Cause.Reason);
        Assert.Equal(RunOrigin.Clock, outcome.Run.Primary.Cause.Origin);
        Assert.Equal(GuaSegmentOutcome.Late, playback.LastResult!.Outcome);
        Assert.All(playback.LastResult.Inputs, input => Assert.Null(input.SentMilliseconds));
        Assert.True(host.Releases > 0); Assert.Equal(1, host.Ends);
    }
    [Fact]
    public async Task TimedAcknowledgementWithoutGuardPreservesReplayContractFailure()
    {
        using var files = new Fixture(gameInput: true);
        var clock = new MonotonicClock();
        var host = new SimulationHost { OmitBoundaryAt = 0 };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var result = await Run(await files.Load(), new(clock), playback, clock);
        await host.Ended.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(RunReason.InvalidContract, result.Run.Primary.Cause.Reason);
        Assert.Equal(1, result.Progress.DispatchedSteps);
        Assert.Equal(0, result.Progress.CompletedSteps);
        Assert.False(result.Progress.PlanCompleted);
        Assert.Equal(1, host.Sends);
        Assert.Equal(0, host.OrdinaryReceipts);
        Assert.True(host.Releases > 0);
    }
    [Fact]
    public async Task SimulationGuardUsesSerializedOwnerWithoutNestedQueueDeadlock()
    {
        using var files = new Fixture(gameInput: true); var replay = await files.Load();
        var clock = new MonotonicClock(); var host = new SimulationHost();
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        // The unchanged outer ceiling and Passed assertion detect a nested owner-queue
        // deadlock. An unrelated 500ms caller timer must not cancel cold-start work.
        var result = await Task.Run(async () => await Run(replay, new(clock), playback, clock)).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.DoesNotContain(result.Run.Events, e => e.Reason == RunReason.Cancelled);
        Assert.Equal(2, host.Sends); Assert.Equal(1, host.Ends); Assert.True(host.Releases > 0);
    }
    [Fact]
    public async Task EqualOffsetTimedRepliesCorrelateOutOfOrder()
    {
        using var files = new Fixture(gameInput: true);
        files.SetOffsets(0, 0);
        var clock = new MonotonicClock();
        var replies = new List<ulong>();
        var host = new SimulationHost
        {
            Reply = id =>
            {
                if (id == 1 && replies.Count == 0) return null;
                replies.Add(id);
                return new(true);
            }
        };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var outcome = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(new ulong[] { 2, 1 }, replies);
        Assert.Equal(ResultStatus.Passed, outcome.Run.Primary.Status);
        Assert.Equal(2, outcome.Progress.CompletedSteps);
        Assert.True(outcome.Progress.PlanCompleted);
        Assert.True(playback.LastResult!.NeutralConfirmed);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SimulationUsesRealDeadlineAndFreshCleanupWhenClockIsStopped(bool cancel)
    {
        using var files = new Fixture(gameInput: true); var replay = await files.Load(); var clock = new MonotonicClock();
        using var cancellation = new CancellationTokenSource();
        // Both rows require a missing ordinary receipt. Cancellation must not make
        // the fixture acknowledge that action during Gua's fresh safety cleanup.
        var host = new SimulationHost { MissingReceipts = true, OnSend = cancel ? cancellation.Cancel : null };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var result = await Run(replay, new(clock), playback, clock, token: cancellation.Token).WaitAsync(TimeSpan.FromSeconds(3));
        // Cancellation after dispatch cannot erase an unconfirmed ordinary action, which
        // has the existing higher failure priority. Both causes remain in the event ledger.
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status);
        Assert.True(host.Sends > 0, $"Missing-receipt prerequisite was not reached: sends={host.Sends}, primary={result.Run.Primary}, events={JsonSerializer.Serialize(result.Run.Events)}");
        Assert.Equal(RunReason.ActionUnconfirmed, result.Run.Primary.Cause.Reason);
        if (cancel) Assert.Contains(result.Run.Events, e => e.Reason == RunReason.Cancelled);
        await host.Ended.Task.WaitAsync(TimeSpan.FromSeconds(1)); Assert.True(host.Releases > 0); Assert.Equal(1, host.Ends);
        Assert.Equal(0, host.OrdinaryReceipts); Assert.True(host.CleanupReceipts > 0);
    }
    [Fact]
    public async Task UnsentTimedStartupExpiryDoesNotManufactureActionUnconfirmed()
    {
        using var files = new Fixture(gameInput: true); var clock = new CheckpointBoundaryClock();
        var host = new SimulationHost { OnPlaybackCapability = () => clock.MoveTo(TimeSpan.FromSeconds(1)) };
        var playback = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(RunReason.WaitExpired, result.Run.Primary.Cause.Reason); Assert.Equal(0, host.Sends);
        Assert.Equal(0, result.Progress.DispatchedSteps);
        Assert.DoesNotContain(result.Run.Events, e => e.Reason == RunReason.ActionUnconfirmed);
        Assert.Equal(0, host.Begins); Assert.Equal(0, host.Sends);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrustedTimedCapabilityAndAdmissionFaultRetainOriginalEvidence(bool capability)
    {
        using var files = new Fixture(gameInput: true); var clock = new MonotonicClock();
        var original = new ArgumentException("trusted admission fault");
        var host = new SimulationHost { CapabilityFault = capability ? original : null };
        var playback = new GuaTimedReplay(host, (_, _) => throw original,
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false));
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.Equal(ResultStatus.Failed, result.Run.Primary.Status); Assert.Equal(0, host.Sends);
        Assert.Equal(RunOrigin.Host, result.Run.Primary.Cause.Origin); Assert.Equal(1, result.Run.ExitCode);
        Assert.Contains(result.Run.Exceptions, e => e.Type == typeof(ArgumentException).FullName && e.StackTrace is not null);
    }
    [Theory]
    [InlineData("caller", RunReason.Cancelled, RunOrigin.User, 4, false)]
    [InlineData("alien", RunReason.ExecutionError, RunOrigin.Host, 1, false)]
    [InlineData("typed", RunReason.ActionFailed, RunOrigin.Condition, 1, false)]
    [InlineData("clock", RunReason.InvalidContract, RunOrigin.Clock, 2, false)]
    [InlineData("caller", RunReason.Cancelled, RunOrigin.User, 4, true)]
    [InlineData("alien", RunReason.ExecutionError, RunOrigin.Host, 1, true)]
    [InlineData("typed", RunReason.ActionFailed, RunOrigin.Condition, 1, true)]
    [InlineData("clock", RunReason.InvalidContract, RunOrigin.Clock, 2, true)]
    [InlineData("io", RunReason.ExecutionError, RunOrigin.Host, 1, true)]
    public async Task PreflightRetainsClassifiedCauseAndCallerIdentity(string mode, RunReason reason, RunOrigin origin, int exit, bool clockPolicy)
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); using var cancellation = new CancellationTokenSource();
        var original = new IOException("preflight boundary");
        Exception Fault()
        {
            if (mode == "caller") { cancellation.Cancel(); return new OperationCanceledException(cancellation.Token); }
            if (mode == "alien") return new OperationCanceledException(new CancellationToken(true));
            if (mode == "clock") return new ClockProviderException(original);
            if (mode == "io") return original;
            return new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Condition), original);
        }
        var playback = clockPolicy ? new Playback { ClockPolicy = () => throw Fault() }
            : new Playback { PreflightOverride = () => throw Fault() };
        var result = await Run(await files.Load(), new(clock), playback, clock, token: cancellation.Token);
        Assert.Equal(reason, result.Run.Primary.Cause.Reason); Assert.Equal(origin, result.Run.Primary.Cause.Origin);
        Assert.Equal(exit, result.Run.ExitCode); Assert.Equal(0, playback.Plays); Assert.Equal(0, playback.Sends);
        if (mode is "typed" or "clock" or "io") Assert.Contains(result.Run.Exceptions, e => e.Type == typeof(IOException).FullName);
    }
    [Fact]
    public async Task ApprovedTimedSecretFaultRetainsHostOriginAndOriginalEvidence()
    {
        using var files = new Fixture(steps: 1, gameInput: true, secretInput: true); var clock = new MonotonicClock();
        var original = new IOException("approved secret provider fault"); var host = new SimulationHost(); var approvals = 0;
        var playback = new GuaTimedReplay(host, (_, _) => { approvals++; return ReplayCheck.Approved; },
            new(1000, 100, 100, GuaSegmentClock.Simulation, false, false), secretResolver: _ => throw original);
        var result = await Run(await files.Load(), new(clock), playback, clock);
        Assert.True(approvals > 0); Assert.Equal(0, host.Begins); Assert.Equal(0, host.Sends);
        Assert.Equal(RunReason.ExecutionError, result.Run.Primary.Cause.Reason);
        Assert.Equal(RunOrigin.Host, result.Run.Primary.Cause.Origin); Assert.Equal(1, result.Run.ExitCode);
        Assert.Contains(result.Run.Exceptions, e => e.Type == typeof(IOException).FullName && e.StackTrace!.Contains(nameof(ApprovedTimedSecretFaultRetainsHostOriginAndOriginalEvidence)));
    }
    private sealed class FaultPlayback(Func<CancellationToken, ValueTask<ReplayReceipt>> play) : IReplayPlayback
    {
        public ReplayCheck Check(ReplayBatch batch, bool starting = true) => ReplayCheck.Approved;
        public ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token) => play(token);
    }
    [Theory]
    [InlineData("sync", RunReason.ExecutionError, RunOrigin.Host, 1)]
    [InlineData("async", RunReason.ExecutionError, RunOrigin.Host, 1)]
    [InlineData("caller", RunReason.Cancelled, RunOrigin.User, 4)]
    [InlineData("work", RunReason.Cancelled, RunOrigin.User, 4)]
    [InlineData("alien", RunReason.ExecutionError, RunOrigin.Host, 1)]
    [InlineData("typed", RunReason.ActionFailed, RunOrigin.Condition, 1)]
    [InlineData("clock", RunReason.InvalidContract, RunOrigin.Clock, 2)]
    public async Task ApprovedPlaybackRetainsFaultCauseAndRequestedCancellation(string mode, RunReason reason, RunOrigin origin, int exit)
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); using var cancellation = new CancellationTokenSource();
        var original = new IOException("approved playback boundary");
        var playback = new FaultPlayback(token =>
        {
            if (mode == "async") return ValueTask.FromException<ReplayReceipt>(original);
            if (mode is "caller" or "work") { cancellation.Cancel(); throw new OperationCanceledException(mode == "caller" ? cancellation.Token : token); }
            if (mode == "alien") throw new OperationCanceledException(new CancellationToken(true));
            if (mode == "typed") throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Condition), original);
            if (mode == "clock") throw new ClockProviderException(original);
            throw original;
        });
        var result = await Run(await files.Load(), new(clock), playback, clock, token: cancellation.Token);
        Assert.Equal(reason, result.Run.Primary.Cause.Reason); Assert.Equal(origin, result.Run.Primary.Cause.Origin);
        Assert.Equal(exit, result.Run.ExitCode); Assert.Equal(0, result.Progress.DispatchedSteps);
        if (mode is "sync" or "async" or "typed" or "clock") Assert.Contains(result.Run.Exceptions, e => e.Type == typeof(IOException).FullName);
    }
    internal sealed class SimulationHost : IGuaTimedSegmentHost
    {
        public Exception? CapabilityFault { get; set; }
        public Action? OnPlaybackCapability { get; set; }
        private int capabilityReads;
        public Action? OnSend { get; set; }
        public bool MissingReceipts { get; set; }
        public Func<ulong, GuaTimedCompletion?>? Reply { get; init; }
        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool OrderedApplication
        {
            get
            {
                if (CapabilityFault is { } failure) throw failure;
                if (++capabilityReads == 2) OnPlaybackCapability?.Invoke();
                return true;
            }
        }
        public bool ApplicationTimes => false;
        public bool SameTickApplication => false;
        public string? SimulationScope => "controlled-fixture";
        public double SimulationMilliseconds { get; set; }
        public Action? BeforeSend { get; set; }
        public int? OmitBoundaryAt { get; init; }
        public string? ExecutionFailureCode => null;
        public bool IsNeutral => true;
        public int Begins, Sends, Ends, Releases, OrdinaryReceipts, CleanupReceipts;
        public void Begin(GuaTimedSegment segment) { Begins++; }
        public ulong Send(GuaTimedInput input, JsonElement? value, Action boundary)
        {
            BeforeSend?.Invoke();
            if (Sends != OmitBoundaryAt) boundary();
            Sends++; OnSend?.Invoke(); return (ulong)Sends;
        }
        public GuaTimedCompletion? Poll(ulong id)
        {
            if (id == 100) { CleanupReceipts++; return new(true); }
            if (MissingReceipts) return null;
            if (Reply is not null) return Reply(id);
            OrdinaryReceipts++; return new(true);
        }
        public ulong ReleaseAll() { Releases++; return 100; }
        public void End() { Ends++; Ended.TrySetResult(); }
    }
    [Fact]
    public async Task SynchronousWaitStartupFailureCancelsStartedWaitAndRetainsLosingFault()
    {
        var clock = new MonotonicClock(); var run = new RunSession(Limits(), clock, clock);
        run.BeginPreparation(); run.BeginRunning();
        var cancelled = false; var started = new TaskCompletionSource();
        var losing = new IOException("notification fault while shutting down");
        var startup = new InvalidOperationException("timer startup fault");
        Func<CancellationToken, ValueTask>[] waits =
        [
            token => { token.Register(() => { cancelled = true; started.TrySetException(losing); }); return new(started.Task); },
            _ => throw startup
        ];
        var method = typeof(ReplayDriver).GetMethod("WaitAnyAsync", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var waiting = (ValueTask)method.Invoke(null, [run, CancellationToken.None, waits])!;
        Assert.Same(startup, await Assert.ThrowsAsync<InvalidOperationException>(() => waiting.AsTask()));
        Assert.True(cancelled); run.Evaluate();
        Assert.Contains(run.Exceptions, e => e.Type == typeof(IOException).FullName);
    }
    [Fact]
    public async Task PrimarySuccessAndUnconfirmedCleanupRemainSeparate()
    {
        using var files = new Fixture(); var clock = new MonotonicClock(); var cleanup = new OwnedCleanup();
        cleanup.Register(CleanupStage.InputRelease, _ => ValueTask.FromResult(false));
        var result = await Run(await files.Load(), new(clock), new Playback(), clock, cleanup);
        Assert.Equal(ResultStatus.Passed, result.Run.Primary.Status); Assert.Equal(11, result.Run.ExitCode);
        Assert.Contains(result.Run.PostProcessing, p => p.Reason == PostProcessingReason.InputReleaseUnconfirmed);
    }
}
