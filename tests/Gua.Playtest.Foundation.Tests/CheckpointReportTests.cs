using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class CheckpointReportTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "reviews-" + Guid.NewGuid().ToString("N"));
    private string Runs => Path.Combine(root, "runs");
    private string Registry => Path.Combine(root, "registry.json");
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static readonly string Build = "sha256-" + new string('a', 64);
    private static readonly string EnvironmentHash = new('b', 64);
    private static readonly ArtifactLimits Limits = new(1_048_576, 8_388_608, 10000, 65536);
    private const string Injection = "</script><img src=x onerror=alert(1)>";
    private static readonly PrimaryResult Passed = new(ResultStatus.Passed, new(RunReason.GoalSatisfied, RunPhase.Execution, RunOrigin.Condition));
    private static TimeSpan Ms(int n) => TimeSpan.FromMilliseconds(n);

    [Fact]
    public async Task TimeControlSummarySharesOnlyVerifiedCountersAndLeavesLegacyRunsReadable()
    {
        var record = new GameTimeReport("step-based", "step-based", 10, null, ["gameLogic"], ["gameLogic"],
            20000, 1830400, 200000, 10, null, "confirmed", "confirmed", null);
        var store = Save(timing: record);
        var (exit, text) = await Report(true, "--allow-root", Runs, "--run", store.DirectoryPath, "--time-summary");
        Assert.Equal(0, exit);
        var details = JsonNode.Parse(text)!["details"]!.AsObject();
        Assert.Single(details);
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(record, JsonSerializerOptions.Web), details["timeControl"]));
        Assert.DoesNotContain("PRIVATE", text);
        Assert.DoesNotContain(store.RunId, text);
        Assert.DoesNotContain("checkpoint", text, StringComparison.OrdinalIgnoreCase);
        var completion = Path.Combine(store.DirectoryPath, "completion.json");
        var changed = JsonNode.Parse(File.ReadAllText(completion))!;
        foreach (var invalid in new[]
        {
            record with { GameElapsedUs = 1 },
            record with { RequestedMode = GameTimeSettings.Real, AppliedMode = GameTimeSettings.Real,
                StepTicks = null, AppliedScope = [], RequiredScope = [], InputRelease = "not-required", Restoration = "not-required" },
            record with { AppliedMode = null, AppliedScope = [], TickUs = null, AdvancedTicks = null, GameElapsedUs = null,
                MissingReason = "not-started", InputRelease = "not-required", Restoration = "not-required" },
            record with { AppliedMode = null, AppliedScope = [] },
            record with { AdvancedTicks = 9, GameElapsedUs = 180000 },
            record with { InputRelease = "not-required" },
            record with { Restoration = "not-required" },
            record with { AdvancedTicks = null, GameElapsedUs = null, MissingReason = "not-started" }
        })
        {
            changed["timeControl"] = JsonSerializer.SerializeToNode(invalid, JsonSerializerOptions.Web);
            File.WriteAllText(completion, changed.ToJsonString());
            Assert.Equal(2, (await Report(true, "--allow-root", Runs, "--run", store.DirectoryPath, "--time-summary")).Exit);
        }
        changed["timeControl"] = JsonSerializer.SerializeToNode(record, JsonSerializerOptions.Web);
        changed["timeControl"]!.AsObject().Remove("realElapsedUs");
        File.WriteAllText(completion, changed.ToJsonString());
        Assert.Equal(2, (await Report(true, "--allow-root", Runs, "--run", store.DirectoryPath, "--time-summary")).Exit);
        foreach (var valid in new[] {
            record with { RealElapsedUs = null, RealMissingReason = "clock-unavailable" },
            record with { AppliedMode = null, AppliedScope = [], TickUs = null, AdvancedTicks = null, GameElapsedUs = null,
                RealElapsedUs = null, RealMissingReason = "no-running-interval", MissingReason = "not-started", InputRelease = "not-required", Restoration = "not-required" }
        })
        {
            changed["timeControl"] = JsonSerializer.SerializeToNode(valid, JsonSerializerOptions.Web);
            File.WriteAllText(completion, changed.ToJsonString());
            var read = await Report(true, "--allow-root", Runs, "--run", store.DirectoryPath, "--time-summary");
            Assert.Equal(0, read.Exit);
            Assert.Contains(valid.RealMissingReason!, read.Item2);
        }
        var forged = JsonSerializer.SerializeToNode(record, JsonSerializerOptions.Web)!;
        forged["diagnostic"] = Injection;
        Assert.Null(GameTimeReport.Read(JsonSerializer.SerializeToElement(forged)));
        var old = Save(legacy: true);
        Assert.Equal(0, (await Report(true, "--allow-root", Runs, "--run", old.DirectoryPath)).Exit);
        Assert.Equal(2, (await Report(true, "--allow-root", Runs, "--run", old.DirectoryPath, "--time-summary")).Exit);
    }

    private static CheckpointResult[] Evidence()
    {
        static CheckpointReach Reach(int time, int number, int? action = null) =>
            new(Ms(time), Ms(time), false, number, action, ["state-" + number, "private-echo"], false);
        return [
            // #4 is unknown. #5 can establish False before the next reach.
            new("A", CheckpointStatus.Reached, null, Ms(75), Ms(135), 2, [Reach(75, 3, 1), Reach(135, 6, 2)],
                0, 1, EvaluationCode.Gap, true, [new(Ms(100), Ms(100), false, 4, false, true, EvaluationCode.Gap)], 0),
            new("B", CheckpointStatus.InitiallyReached, Reach(0, 1), Ms(0), Ms(0), 0, [], 0, 0, null, false, [], 0),
            new("C", CheckpointStatus.Reached, null, Ms(40), Ms(40), 1, [Reach(40, 2)], 0, 0, null, false, [], 0),
            new("D", CheckpointStatus.Indeterminate, null, null, null, 0, [], 1, 0, null, false,
                [new(Ms(0), Ms(0), false, 1, true, false, null)], 0),
            new("E", CheckpointStatus.Indeterminate, null, null, null, 0, [], 0, 1, EvaluationCode.Stale, false,
                [new(Ms(40), Ms(40), false, 2, false, false, EvaluationCode.Stale)], 0),
            new("F", CheckpointStatus.NotReached, null, null, null, 0, [], 0, 0, null, false, [], 0)
        ];
    }

    private static byte[] Scenario(string name) => Encoding.UTF8.GetBytes(ContractJson.Serialize(Definition(name)));

    private static ScenarioDocument Definition(string name)
    {
        var condition = JsonNode.Parse("""{"kind":"targets","operator":"exists","target":{"source":"world"}}""")!.AsObject();
        return new ScenarioDocument("chests", "v1", name,
            new("PRIVATE_OBJECTIVE", condition, null) { Name = "村に帰還", Description = "最終地点" }, new(5000, 10, null), null)
        {
            Checkpoints = Evidence().Select((item, i) => new ScenarioCheckpointDefinition(item.Id,
                "宝箱" + item.Id + "取得", condition, i == 0 ? Injection : "private-echo", ExposeToPlanner: true)).ToArray()
        };
    }

    private void Register(string name = "宝箱回収")
    {
        Directory.CreateDirectory(Runs);
        var bytes = Scenario(name);
        File.WriteAllBytes(Path.Combine(root, "scenario.json"), bytes);
        File.WriteAllText(Registry, ContractJson.Serialize(new ScenarioRegistryDocument("registry",
            [new("chests", "v1", new("scenario.json", Hash(bytes)))], ["runs"])));
    }

    private RunArtifactStore Save(CheckpointResult[]? evidence = null, bool collision = false, bool legacy = false,
        bool fail = false, ArtifactLimits? limits = null, string[]? sensitive = null, bool replace = false,
        RunSnapshot? captured = null, Func<RunArtifactStore, RunIdentity, VideoBundle>? recording = null,
        string? existingSummary = null, GameTimeReport? timing = null, bool verifiedBuild = false)
    {
        Register();
        var bytes = Scenario("宝箱回収");
        var store = RunArtifactStore.Create(Runs, limits ?? Limits, new(["private-echo"], sensitive ?? []));
        using var scenario = JsonDocument.Parse(bytes);
        var identity = new RunIdentity("chests", "v1", Hash(bytes), Build, EnvironmentHash);
        EffectiveSetting[] settings = recording is null && !verifiedBuild ? [] : [new("gameExecutableSha256", Build[7..], "verified")];
        Assert.True(store.BeginPreparation(new("player", settings, new Dictionary<string, string>(),
            [new("scenario",scenario.RootElement)], identity, DateTimeOffset.UtcNow)).Saved);
        var snapshot = captured ?? new RunSnapshot(Passed, [], []) { Checkpoints = evidence ?? Evidence(), GoalVerified = true };
        Assert.True((legacy ? store.ConfirmPrimary(Passed, [], [], []) : store.ConfirmPrimary(snapshot, [], [])).Saved);
        if (collision) File.WriteAllText(Path.Combine(store.DirectoryPath, "checkpoints.json"), "other");
        if (recording is not null) store.OfferVideo(recording(store, identity));
        if (timing is not null) store.OfferTimeControl(timing);
        if (existingSummary is not null) File.WriteAllText(Path.Combine(store.DirectoryPath, existingSummary), "prior");
        var outcome = new RunOutcome(snapshot.Primary, snapshot.Events, [], snapshot.Exceptions)
            { Checkpoints = legacy ? [] : replace ? Evidence() : snapshot.Checkpoints };
        var result = store.Complete(outcome, [new(ArtifactKind.Trace, ArtifactState.OmittedOnSuccess),
            new(ArtifactKind.Recording, ArtifactState.NotExecuted)], [], DateTimeOffset.UtcNow);
        if (existingSummary is not null)
        {
            Assert.False(result.Saved);
            Assert.Equal(Passed, outcome.Primary);
            Assert.Equal(11, result.ExitCode(outcome));
            return store;
        }
        Assert.True(result.Saved);
        Assert.Equal(fail, result.PostProcessingIncomplete);
        Assert.Equal(fail ? 11 : 0, result.ExitCode(outcome));
        return store;
    }

    private ValueTask<RunReview> Review(RunArtifactStore store) =>
        DashboardIndex.ReadStoredReviewAsync(store.DirectoryPath, [root], true, default);

    private static async Task<(int Exit, string Text)> Report(bool json, params string[] args)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(json ? ["report", "--json", ..args] : ["report", ..args],
            output, diagnostics, CancellationToken.None);
        return (exit, output.ToString());
    }

    [Fact]
    public async Task SimpleAdapterFirstSampleIsANormalReachWithObservationOne()
    {
        var definition = Definition("宝箱回収");
        var options = new AssertionOptions(100, 1024);
        var definitions = ProgressDefinitions.FromScenarioCheckpoints(definition, options);
        var clock = new FakeClock();
        var session = new RunSession(new(Ms(5000), Ms(2000), Ms(1000), Ms(1000), Ms(1000), Ms(1000), 10, 10, 2, 32),
            clock, clock, PreparedCondition.Create(definition.Goal.Success!, options), scenarioProgress: definitions);
        session.BeginPreparation();
        session.BeginRunning();
        await clock.DelayAsync(Ms(5), default);
        var unit = new ConditionObservationUnit([KeyValuePair.Create("$",
            new ConditionLeafObservation("scope", true, [new("chest", """{"type":"bool","value":true}""")], true))]);
        var observed = new CheckpointObservation(definition.Checkpoints!.Select(p => new CheckpointUnit(p.Id, unit, ["state-1"])));
        Assert.Equal(ResultStatus.Passed, session.Evaluate(unit, clock.Elapsed, checkpoints: observed)!.Status);
        var captured = session.CapturePrimary();
        Assert.All(captured.Checkpoints, p =>
        {
            Assert.Null(p.Initial);
            Assert.Equal(CheckpointStatus.Reached, p.Status);
            Assert.Equal(1, Assert.Single(p.Reaches).ObservationNumber);
        });
        var detail = await Review(Save(captured: captured));
        Assert.Equal("Saved", detail.CheckpointState);
        Assert.Equal("Passed", detail.Run.State);
        Assert.All(detail.Checkpoints, p => Assert.Equal(Ms(5), p.Evidence.FirstConfirmedAt));
    }

    [Fact]
    public async Task BoundSnapshotKeepsOrderLossesReachesAndGoalWithNoTraceOrVideo()
    {
        var store = Save();
        Register("別の定義");
        var index = new DashboardIndex(Registry, [Runs], [root]);
        var snapshot = await index.ReadAsync();
        Assert.Equal("Ready", snapshot.RegistryState);
        Assert.Equal("Unrun", Assert.Single(DashboardIndex.Select(snapshot, Build, EnvironmentHash)).State);
        var row = Assert.Single(snapshot.Runs);
        Assert.DoesNotContain("宝箱A取得", JsonSerializer.Serialize(row,
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        var detail = index.ReadReview(row.Key, false, default);
        Assert.Equal("宝箱回収", row.Review!.ScenarioName);
        Assert.Equal("村に帰還", row.Review.GoalName);
        Assert.True(detail.GoalVerified);
        Assert.Equal(ResultStatus.Passed, row.Result!.Status);
        Assert.Equal("NotRecorded", detail.Video.State);
        Assert.Equal("Saved", detail.CheckpointState);
        Assert.Equal(["A","B","C","D","E","F"], detail.Checkpoints.Select(c => c.Label.Id));
        Assert.Equal([CheckpointStatus.Reached, CheckpointStatus.InitiallyReached, CheckpointStatus.Reached,
            CheckpointStatus.Indeterminate, CheckpointStatus.Indeterminate, CheckpointStatus.NotReached],
            detail.Checkpoints.Select(c => c.Evidence.Status));
        var a = detail.Checkpoints[0];
        Assert.Equal(Injection, a.Label.Description);
        Assert.Equal("宝箱A取得", a.Label.Name);
        Assert.Null(detail.Checkpoints[1].Label.Description);
        Assert.Equal(0, detail.Checkpoints[1].Evidence.ReachCount);
        Assert.Equal(TimeSpan.Zero, detail.Checkpoints[1].Evidence.Initial!.RunElapsed);
        Assert.Equal(Ms(40), detail.Checkpoints[2].Evidence.FirstConfirmedAt);
        Assert.Equal(Ms(75), a.Evidence.FirstConfirmedAt);
        Assert.Equal(Ms(135), a.Evidence.LastConfirmedAt);
        Assert.Equal(2, a.Evidence.ReachCount);
        Assert.Equal(2, a.Evidence.Reaches[1].PreviousActionNumber);
        Assert.Equal("state-6", Assert.Single(a.Evidence.Reaches[1].TraceObservationIds));
        Assert.True(a.Evidence.Reaches[1].TraceReferencesIncomplete);
        Assert.Equal(EvaluationCode.Gap, Assert.Single(a.Evidence.Losses).UnknownCode);
        var bytes = await File.ReadAllBytesAsync(Path.Combine(store.DirectoryPath, "checkpoints.json"));
        Assert.DoesNotContain("private-echo", Encoding.UTF8.GetString(bytes));
        var completion = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(store.DirectoryPath, "completion.json")))!;
        Assert.Equal(Hash(bytes), completion["checkpoints"]!["sha256"]!.GetValue<string>());
        Assert.Equal(bytes.Length, completion["checkpoints"]!["bytes"]!.GetValue<int>());
        Assert.Equal(2, completion["artifacts"]!.AsArray().Count);
        var summary = await DashboardIndex.ReadStoredSummaryAsync(store.DirectoryPath);
        Assert.Null(summary.Review);
        Assert.Empty(summary.Details);
        var projected = await CloudDelivery.ProjectAsync(new(true, "https://cloud.example", "project", "runner",
            root, "lab", "Windows", "manual", Build, "chests", "v1"), new(store.RunId,
            new("chests", "v1", row.ScenarioSha256!, Build, EnvironmentHash), new string('f',64)),
            JsonSerializer.SerializeToElement(new { status = "Passed", code = "GoalSatisfied",
                details = new { runId = store.RunId, connection = "ready", artifactDirectory = store.DirectoryPath,
                    effectiveEnvironmentSha256 = EnvironmentHash, postProcessingComplete = true,
                    checkpoints = detail.Checkpoints, video = detail.Video } }), 0);
        var body = Encoding.UTF8.GetString(projected);
        foreach (var marker in new[] { "checkpoints", "Checkpoint", "playtestProgress", "video", "state-6", "onerror", "PRIVATE" })
            Assert.DoesNotContain(marker, body);
    }

    [Fact]
    public async Task CliExportsOnlyLocalTextToANewFileOutsideTheRun()
    {
        var store = Save();
        var html = Path.Combine(root, "review.html");
        string[] args = ["--allow-root", root, "--run", store.DirectoryPath];
        var text = await Report(false, args);
        Assert.Equal(0, text.Exit);
        Assert.Contains("1. 宝箱A取得［達成済み］", text.Text);
        Assert.Contains("村に帰還", text.Text);
        Assert.Contains("成立を確認", text.Text);
        Assert.Contains("初回 75 ms  最終 135 ms", text.Text);
        Assert.Contains("2 回目  観測 #6  135 ms  Action #2  Game State state-6", text.Text);
        var result = await Report(true, [..args, "--output", html]);
        Assert.Equal(0, result.Exit);
        using var parsed = JsonDocument.Parse(result.Text);
        var detail = parsed.RootElement.GetProperty("details");
        Assert.Equal("Saved", detail.GetProperty("checkpointState").GetString());
        Assert.Equal(6, detail.GetProperty("checkpoints").GetArrayLength());
        Assert.Equal("宝箱A取得", detail.GetProperty("checkpoints")[0].GetProperty("name").GetString());
        var content = await File.ReadAllTextAsync(html);
        Assert.Contains("script-src 'sha256-", content);
        Assert.Contains("textContent", content);
        Assert.DoesNotContain("innerHTML", content);
        Assert.Contains(@"\u003C/script\u003E", content);
        foreach (var marker in new[] { Injection, "PRIVATE_OBJECTIVE", "private-echo", "exposeToPlanner", "condition\":", store.DirectoryPath })
            Assert.DoesNotContain(marker, content);
        Assert.Equal(2, (await Report(true, [..args, "--output", html])).Exit);
        Assert.Equal(content, await File.ReadAllTextAsync(html));
        Assert.Equal(2, (await Report(true, [..args, "--trace", store.DirectoryPath])).Exit);
        Assert.Equal(2, (await Report(true, [..args, "--output", Path.Combine(store.DirectoryPath, "x.html")])).Exit);
        var outside = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        Assert.Equal(2, (await Report(true, "--allow-root", outside, "--run", store.DirectoryPath)).Exit);
        Assert.Equal(2, (await Report(true, "--allow-root", Runs, "--run", store.DirectoryPath, "--output",
            Path.Combine(outside, "report.html"))).Exit);
        Assert.Empty(Directory.GetFiles(outside));
    }

    [Theory]
    [InlineData("other-run")]
    [InlineData("other-version")]
    [InlineData("other-hash")]
    [InlineData("other-copy")]
    [InlineData("other-build")]
    [InlineData("order")]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("unknown-field")]
    [InlineData("invalid-status")]
    [InlineData("composed-status")]
    [InlineData("unknown-reach")]
    [InlineData("missing-reach")]
    [InlineData("different-action")]
    [InlineData("different-action-incomplete")]
    [InlineData("missing-action-flag")]
    [InlineData("missing-initial-action-flag")]
    [InlineData("truncated-single-reach")]
    [InlineData("adjacent-reach")]
    [InlineData("unknown-between")]
    [InlineData("missing-between")]
    [InlineData("adjacent-initial")]
    [InlineData("initial-collision")]
    [InlineData("initial-action-missing")]
    [InlineData("initial-confirmation")]
    [InlineData("action-reversed")]
    [InlineData("action-disappeared")]
    [InlineData("premature-truncation")]
    [InlineData("premature-loss-truncation")]
    [InlineData("short-missing-history")]
    [InlineData("nonconsecutive-missing")]
    [InlineData("negative-count")]
    [InlineData("invalid-time")]
    [InlineData("null-item")]
    [InlineData("duplicate-field")]
    public async Task InvalidOrMissingSidecarCannotSupplyEvidenceOrAlterPrimary(string problem)
    {
        var store = Save();
        var path = Path.Combine(store.DirectoryPath, "checkpoints.json");
        var pointFile = JsonNode.Parse(await File.ReadAllBytesAsync(path))!;
        var a = pointFile["checkpoints"]![0]!;
        var b = pointFile["checkpoints"]![1]!;
        var c = pointFile["checkpoints"]![2]!;
        switch (problem)
        {
            case "missing": File.Delete(path); break;
            case "changed": File.AppendAllText(path, " "); break;
            case "other-run": pointFile["runId"] = Save().RunId; break;
            case "other-version": pointFile["identity"]!["definitionVersion"] = "v2"; break;
            case "other-hash": pointFile["identity"]!["scenarioSha256"] = new string('e', 64); break;
            case "other-copy": pointFile["scenarioCopySha256"] = new string('d', 64); break;
            case "other-build": pointFile["identity"]!["buildId"] = "unrelated"; break;
            case "order": pointFile["checkpoints"]![0]!["id"] = "F"; break;
            case "unknown-field": pointFile["anything"] = "excluded"; break;
            case "invalid-status": pointFile["checkpoints"]![0]!["status"] = "NotReached"; break;
            case "composed-status": a["status"] = "Reached, Reached"; break;
            case "unknown-reach":
            case "missing-reach":
                var loss = a["losses"]![0]!;
                loss["observationNumber"] = 3;
                loss["runElapsed"] = JsonValue.Create(Ms(75));
                loss["conditionElapsed"] = JsonValue.Create(Ms(75));
                if (problem == "missing-reach")
                {
                    loss["missing"] = true;
                    loss["gap"] = false;
                    loss["unknownCode"] = null;
                    a["unknownSamples"] = 0;
                    a["lastUnknownCode"] = null;
                    a["hadGap"] = false;
                    a["missingSamples"] = 1;
                }
                break;
            case "different-action":
            case "different-action-incomplete":
                var reach = c["reaches"]![0]!;
                reach["observationNumber"] = 3;
                reach["runElapsed"] = JsonValue.Create(Ms(75));
                reach["conditionElapsed"] = JsonValue.Create(Ms(75));
                c["firstConfirmedAt"] = JsonValue.Create(Ms(75));
                c["lastConfirmedAt"] = JsonValue.Create(Ms(75));
                if (problem == "different-action-incomplete")
                {
                    a["reaches"]![0]!["previousActionNumber"] = null;
                    reach["actionReferenceIncomplete"] = true;
                }
                break;
            case "truncated-single-reach":
                c["reaches"] = new JsonArray();
                c["lastConfirmedAt"] = JsonValue.Create(Ms(41));
                break;
            case "adjacent-reach":
                a["reaches"]![1]!["observationNumber"] = 4;
                a["losses"]![0]!["observationNumber"] = 2;
                a["losses"]![0]!["runElapsed"] = JsonValue.Create(Ms(40));
                a["losses"]![0]!["conditionElapsed"] = JsonValue.Create(Ms(40));
                break;
            case "unknown-between":
            case "missing-between":
                a["reaches"]![1]!["observationNumber"] = 5;
                if (problem == "missing-between")
                {
                    a["losses"]![0]!["missing"] = true;
                    a["losses"]![0]!["gap"] = false;
                    a["losses"]![0]!["unknownCode"] = null;
                    a["unknownSamples"] = 0;
                    a["lastUnknownCode"] = null;
                    a["hadGap"] = false;
                    a["missingSamples"] = 1;
                }
                break;
            case "adjacent-initial":
                b["reachCount"] = 1;
                b["reaches"] = c["reaches"]!.DeepClone();
                b["lastConfirmedAt"] = c["lastConfirmedAt"]!.DeepClone();
                break;
            case "initial-collision":
                c["reaches"] = new JsonArray(b["initial"]!.DeepClone());
                c["firstConfirmedAt"] = JsonValue.Create(Ms(0));
                c["lastConfirmedAt"] = JsonValue.Create(Ms(0));
                break;
            case "initial-action-missing": b["initial"]!["actionReferenceIncomplete"] = true; break;
            case "missing-action-flag": Assert.True(c["reaches"]![0]!.AsObject().Remove("actionReferenceIncomplete")); break;
            case "missing-initial-action-flag": Assert.True(b["initial"]!.AsObject().Remove("actionReferenceIncomplete")); break;
            case "initial-confirmation":
                b["initial"]!["usesConfirmationTime"] = true;
                pointFile["checkpoints"]![3]!["losses"]![0]!["usesConfirmationTime"] = true;
                break;
            case "action-reversed": c["reaches"]![0]!["previousActionNumber"] = 2; break;
            case "action-disappeared": a["reaches"]![1]!["previousActionNumber"] = null; break;
            case "premature-truncation": c["reaches"] = new JsonArray(); break;
            case "premature-loss-truncation":
                a["losses"] = new JsonArray();
                a["omittedLosses"] = 1;
                break;
            case "short-missing-history":
            case "nonconsecutive-missing":
                var d = pointFile["checkpoints"]![3]!;
                d["status"] = "NotEvaluated";
                if (problem == "nonconsecutive-missing")
                {
                    d["losses"]![0]!["observationNumber"] = 2;
                    d["losses"]![0]!["runElapsed"] = JsonValue.Create(Ms(40));
                    d["losses"]![0]!["conditionElapsed"] = JsonValue.Create(Ms(40));
                }
                break;
            case "negative-count": pointFile["checkpoints"]![0]!["reachCount"] = -1; break;
            case "invalid-time": pointFile["checkpoints"]![0]!["lastConfirmedAt"] = "00:00:00"; break;
            case "null-item": pointFile["checkpoints"]![2] = null; break;
        }
        if (problem is not ("missing" or "changed"))
        {
            var text = pointFile.ToJsonString();
            if (problem == "duplicate-field") text = text.Insert(1, "\"schemaVersion\":1,");
            ReplaceArchive(store, text);
        }
        var review = await Review(store);
        Assert.Equal(problem == "missing" ? "Missing" : "Unreadable", review.CheckpointState);
        Assert.Empty(review.Checkpoints);
        Assert.Equal("Passed", review.Run.State);
        Assert.Equal("OmittedOnSuccess", review.Run.Details[0].State);
        var qa = await Report(true, "--allow-root", root, "--run", store.DirectoryPath,
            "--approve-sharing", store.RunId, "--reviewed-for-secrets", "--qa-checkpoint", "A");
        Assert.Equal(2, qa.Exit);
        Assert.DoesNotContain("playtestProgress", qa.Text);
    }

    // Recompute the receipt to isolate structural and cross-Run validation from hashing.
    private static void ReplaceArchive(RunArtifactStore store, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        File.WriteAllBytes(Path.Combine(store.DirectoryPath, "checkpoints.json"), bytes);
        var completion = Path.Combine(store.DirectoryPath, "completion.json");
        var json = JsonNode.Parse(File.ReadAllBytes(completion))!;
        json["checkpoints"]!["bytes"] = bytes.Length;
        json["checkpoints"]!["sha256"] = Hash(bytes);
        File.WriteAllText(completion, json.ToJsonString());
    }

    [Theory]
    [InlineData(false, 40, 290, false)]
    [InlineData(false, 40, 40, false)]
    [InlineData(true, 40, 120, false)]
    [InlineData(false, 213, 290, true)]
    [InlineData(true, 40, 211, true)]
    [InlineData(false, 260, 290, true)]
    public async Task TruncationOnlyOmitsReachesAtOrAfterTheLastRetainedReach(bool keepFirst, int first, int last, bool valid)
    {
        var evidence = Evidence();
        var retained = keepFirst ? 31 : 32;
        evidence[0] = evidence[0] with
        {
            Reaches = Enumerable.Range(0, retained).Select(i => new CheckpointReach(Ms(151 + 2*i), Ms(151 + 2*i),
                false, 6 + 2*i, 1, ["a"], false)).ToArray(),
            FirstConfirmedAt = Ms(151), LastConfirmedAt = Ms(149 + 2*retained), ReachCount = retained
        };
        var store = Save(evidence);
        var archive = JsonNode.Parse(File.ReadAllBytes(Path.Combine(store.DirectoryPath, "checkpoints.json")))!;
        var c = archive["checkpoints"]![2]!;
        if (!keepFirst) c["reaches"] = new JsonArray();
        c["firstConfirmedAt"] = JsonValue.Create(Ms(first));
        c["lastConfirmedAt"] = JsonValue.Create(Ms(last));
        c["reachCount"] = first == last ? 1 : 2;
        ReplaceArchive(store, archive.ToJsonString());
        var detail = await Review(store);
        Assert.Equal("Passed", detail.Run.State);
        Assert.Equal(valid ? "Saved" : "Unreadable", detail.CheckpointState);
        var qa = await Report(true, "--allow-root", root, "--run", store.DirectoryPath,
            "--approve-sharing", store.RunId, "--reviewed-for-secrets", "--qa-checkpoint", "C");
        Assert.Equal(valid ? 0 : 2, qa.Exit);
        if (valid) Assert.Contains("\"historyOmitted\":true", qa.Text);
        else Assert.DoesNotContain("playtestProgress", qa.Text);
    }

    [Fact]
    public async Task InterruptedCaptureCanLeaveLaterDefinitionsUnevaluated()
    {
        var original = Evidence();
        var evidence = original.Select(p => new CheckpointResult(p.Id, CheckpointStatus.NotEvaluated,
            null, null, null, 0, [], 0, 0, null, false, [], 0)).ToArray();
        evidence[0] = original[3] with { Id = "A", Status = CheckpointStatus.NotEvaluated };
        evidence[1] = original[1];
        var detail = await Review(Save(evidence));
        Assert.Equal("Saved", detail.CheckpointState);
        Assert.Equal(1, detail.Checkpoints[0].Evidence.MissingSamples);
        Assert.Equal(CheckpointStatus.InitiallyReached, detail.Checkpoints[1].Evidence.Status);
        Assert.All(detail.Checkpoints.Skip(2), p => Assert.Equal(CheckpointStatus.NotEvaluated, p.Evidence.Status));
    }

    [Theory]
    [InlineData(31, 30, true)]
    [InlineData(30, 30, false)]
    [InlineData(32, 30, false)]
    [InlineData(31, 31, false)]
    public async Task BothTruncatedHistoriesUseTheSameRunLimit(int reaches, int losses, bool valid)
    {
        var evidence = Evidence();
        // C contributes one retained reach. A and D each contribute one loss.
        evidence[0] = evidence[0] with
        {
            Reaches = Enumerable.Range(0, reaches).Select(i => new CheckpointReach(Ms(151 + 2*i), Ms(151 + 2*i),
                false, 6 + 2*i, 1, ["a"], false)).ToArray(),
            FirstConfirmedAt = Ms(151), LastConfirmedAt = Ms(151 + 2*reaches), ReachCount = reaches + 1
        };
        var e = evidence[4];
        evidence[4] = e with
        {
            Losses = [e.Losses[0], ..Enumerable.Range(0, losses - 1).Select(i => new CheckpointLoss(
                Ms(152 + 2*i), Ms(152 + 2*i), false, 7 + 2*i, false, false, EvaluationCode.Stale))],
            UnknownSamples = losses + 1, OmittedLosses = 1
        };
        var detail = await Review(Save(evidence, fail: !valid));
        Assert.Equal(valid ? "Saved" : "SaveFailed", detail.CheckpointState);
        if (valid)
        {
            Assert.Equal(1, detail.Checkpoints[0].Evidence.OmittedReaches);
            Assert.Equal(1, detail.Checkpoints[4].Evidence.OmittedLosses);
        }
    }

    [Fact]
    public async Task AGapCanIncludeFalseAndAnUncertainActionDoesNotResetConfirmedHistory()
    {
        var evidence = Evidence();
        var a = evidence[0];
        var second = a.Reaches[1] with { ObservationNumber = 5, PreviousActionNumber = null, ActionReferenceIncomplete = true };
        evidence[0] = a with { UnknownSamples = 0, LastUnknownCode = null,
            Losses = [a.Losses[0] with { UnknownCode = null }], Reaches = [a.Reaches[0], second] };
        var review = await Review(Save(evidence));
        Assert.Equal("Saved", review.CheckpointState);
        Assert.True(review.Checkpoints[0].Evidence.Reaches[1].ActionReferenceIncomplete);
    }

    [Fact]
    public async Task PlainReportRetainsTheIndependentResultAndPostProcessingWhenRunMetadataIsUnreadable()
    {
        var store = Save(collision: true, fail: true);
        File.WriteAllText(Path.Combine(store.DirectoryPath, "run.json"), "{}");
        var (exit, text) = await Report(false, "--allow-root", root, "--run", store.DirectoryPath);
        Assert.Equal(0, exit);
        Assert.Contains("RunUnreadable", text);
        Assert.Contains("Passed  GoalSatisfied", text);
        Assert.Contains("必須後処理が未完了", text);
        Assert.Contains("ArtifactFailed", text);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("goal")]
    public async Task ARedactedSuccessConditionDoesNotContradictTheRecordedConfirmation(string field)
    {
        var review = await Review(Save(sensitive: [field]));
        Assert.True(review.GoalVerified);
        Assert.False(review.GoalUnreadable);
        Assert.Equal("Saved", review.CheckpointState);
    }

    [Fact]
    public async Task InconsistentGoalEvidenceDoesNotHideTheResultOrOtherDetails()
    {
        var store = Save();
        var completionPath = Path.Combine(store.DirectoryPath, "completion.json");
        var resultPath = Path.Combine(store.DirectoryPath, "result.json");
        var completion = JsonNode.Parse(File.ReadAllBytes(completionPath))!;
        var result = JsonNode.Parse(File.ReadAllBytes(resultPath))!;
        string[] args = ["--allow-root", root, "--run", store.DirectoryPath];
        async Task Check(string status, string reason, JsonNode? verified, string expected, bool invalid = false)
        {
            completion["goalVerified"] = verified;
            result["status"] = status;
            result["reason"] = reason;
            if (status != "Passed") completion["artifacts"]![0]!["state"] = "NotExecuted";
            File.WriteAllText(completionPath, completion.ToJsonString());
            File.WriteAllText(resultPath, result.ToJsonString());
            var text = await Report(false, args);
            Assert.Equal(0, text.Exit);
            Assert.Contains($"村に帰還［{expected}］", text.Text);
            Assert.Contains($"Run  {status}  {reason}", text.Text);
            var json = JsonNode.Parse((await Report(true, args)).Text)!["details"]!;
            Assert.Equal("Saved", json["checkpointState"]!.GetValue<string>());
            Assert.Equal(invalid, json["goalUnreadable"]!.GetValue<bool>());
            if (invalid || verified is null) Assert.Null(json["goalVerified"]);
            else Assert.Equal(verified.GetValue<bool>(), json["goalVerified"]!.GetValue<bool>());
        }
        await Check("Passed", "GoalSatisfied", false, "確認記録の照合失敗", true);
        await Check("Passed", "GoalSatisfied", "True", "確認記録の照合失敗", true);
        await Check("Passed", "GoalSatisfied", null, "確認記録なし");
        await Check("Unverified", "ExplorationFinished", true, "確認記録の照合失敗", true);
        await Check("Failed", "SuccessUnconfirmed", true, "確認記録の照合失敗", true);
        await Check("Failed", "ActionFailed", true, "成立を確認");
        await Check("Failed", "ActionFailed", false, "成立未確認");
    }

    [Fact]
    public async Task OpaqueTraceReferencesRetainSafeTextAndMarkOmittedValues()
    {
        var evidence = Evidence();
        var initial = evidence[1].Initial! with { TraceObservationIds = ["状態:1", "private-echo", "a\nb"] };
        evidence[1] = evidence[1] with { Initial = initial };
        var detail = await Review(Save(evidence));
        var reach = detail.Checkpoints[1].Evidence.Initial!;
        Assert.Equal("状態:1", Assert.Single(reach.TraceObservationIds));
        Assert.True(reach.TraceReferencesIncomplete);
    }

    [Fact]
    public async Task TrueDuringACursorGapAndConsistentSharedActionAreValid()
    {
        var evidence = Evidence();
        var a = evidence[0];
        evidence[0] = a with { UnknownSamples = 0, LastUnknownCode = null,
            Losses = [new(Ms(75), Ms(75), false, 3, false, true, null)] };
        evidence[2] = evidence[2] with { Reaches = [a.Reaches[0]], FirstConfirmedAt = Ms(75), LastConfirmedAt = Ms(75) };
        var detail = await Review(Save(evidence));
        Assert.Equal("Saved", detail.CheckpointState);
        Assert.True(Assert.Single(detail.Checkpoints[0].Evidence.Losses).Gap);
        Assert.Equal(1, Assert.Single(detail.Checkpoints[2].Evidence.Reaches).PreviousActionNumber);
    }

    [Fact]
    public async Task AlternatePathCaseRequiresTheSameDirectoryAndPreservesExactDocumentAndApprovalIds()
    {
        var store = Enumerable.Range(0, 16).Select(_ => Save()).First(s => s.RunId != s.RunId.ToUpperInvariant());
        var upper = store.RunId.ToUpperInvariant();
        var alternate = Path.Combine(Runs, upper);
        string[] args = ["--allow-root", root, "--run", alternate];
        if (!Directory.Exists(alternate))
        {
            Directory.CreateDirectory(alternate);
            foreach (var file in Directory.GetFiles(store.DirectoryPath))
                File.Copy(file, Path.Combine(alternate, Path.GetFileName(file)));
            Assert.NotEqual(FileIdentity.ReadDirectory(store.DirectoryPath), FileIdentity.ReadDirectory(alternate));
            Assert.Equal(2, (await Report(true, args)).Exit);
        }
        else
        {
            var displayed = await Report(true, args);
            Assert.Equal(0, displayed.Exit);
            using var output = JsonDocument.Parse(displayed.Text);
            var detail = output.RootElement.GetProperty("details");
            Assert.Equal("Passed", detail.GetProperty("run").GetProperty("state").GetString());
            Assert.Equal(store.RunId, detail.GetProperty("run").GetProperty("runId").GetString());
            Assert.Equal("Saved", detail.GetProperty("checkpointState").GetString());
            string[] share = [..args, "--qa-checkpoint", "A", "--reviewed-for-secrets", "--approve-sharing"];
            Assert.Equal(0, (await Report(true, [..share, store.RunId])).Exit);
            Assert.Equal(2, (await Report(true, [..share, upper])).Exit);
        }

        void ChangeId(string name)
        {
            var file = Path.Combine(store.DirectoryPath, name + ".json");
            var value = JsonNode.Parse(File.ReadAllBytes(file))!;
            value["runId"] = upper;
            File.WriteAllText(file, value.ToJsonString());
        }
        ChangeId("result");
        var mismatch = await Review(store);
        Assert.Equal("ResultUnreadable", mismatch.Run.State);
        Assert.Null(mismatch.Run.Result);
        ChangeId("completion");
        Assert.Equal("CompletionUnreadable", (await Review(store)).CheckpointState);
    }

    [Fact]
    public async Task LegacyCollisionBudgetAndUnsettledResultsStayDistinct()
    {
        var legacy = await Review(Save(legacy:true));
        Assert.Equal("Legacy", legacy.CheckpointState);
        Assert.Null(legacy.GoalVerified);
        var collision = Save(collision:true, fail:true);
        Assert.Equal("other", File.ReadAllText(Path.Combine(collision.DirectoryPath,"checkpoints.json")));
        var crowded = Evidence();
        crowded[0] = crowded[0] with
        {
            Reaches = Enumerable.Range(1, 80).Select(i => new CheckpointReach(Ms(i + 150), Ms(i + 150),
                false, i * 2 + 4, 1, ["a"], false)).ToArray(),
            FirstConfirmedAt = Ms(151), LastConfirmedAt = Ms(230), ReachCount = 80
        };
        var small = Save(crowded, limits:new(12000, 20000, 10000, 1000), fail:true);
        Assert.False(File.Exists(Path.Combine(small.DirectoryPath,"checkpoints.json")));
        foreach (var run in new[] { collision, small, Save(replace:true, fail:true) })
        {
            var failed = await Review(run);
            Assert.Equal("SaveFailed", failed.CheckpointState);
            Assert.Equal("PassedPostProcessingIncomplete", failed.Run.State);
            Assert.Equal(ResultStatus.Passed, failed.Run.Result!.Status);
            Assert.Contains("ArtifactFailed", failed.Run.Result.PostProcessing.Reasons);
        }
        var unsettled = Save();
        File.Delete(Path.Combine(unsettled.DirectoryPath,"result.json"));
        var pending = await Review(unsettled);
        Assert.Equal("Unsettled", pending.Run.State);
        Assert.Null(pending.Run.Result);
        Assert.Equal("Saved", pending.CheckpointState);
        var hidden = await Review(Save(sensitive:["id","name","description","traceObservationIds"]));
        Assert.Equal("Saved", hidden.CheckpointState);
        Assert.All(hidden.Checkpoints, point =>
        {
            Assert.Equal("", point.Label.Id);
            Assert.Equal("チェックポイント", point.Label.Name);
            Assert.Null(point.Label.Description);
            Assert.All(point.Evidence.Reaches, reach => Assert.Empty(reach.TraceObservationIds));
        });
    }

    [Fact]
    public async Task OversizedRecordingCannotHideReadableProgressOrThePrimaryResult()
    {
        var store = Save();
        var recording = new byte[1024 * 1024 + 1];
        File.WriteAllBytes(Path.Combine(store.DirectoryPath,"recording.gua"), recording);
        var path = Path.Combine(store.DirectoryPath,"completion.json");
        var completion = JsonNode.Parse(File.ReadAllBytes(path))!;
        completion["artifacts"]![1] = JsonSerializer.SerializeToNode(new
        {
            kind = "Recording", state = "Saved", fileName = "recording.gua", bytes = recording.Length, sha256 = Hash(recording)
        });
        File.WriteAllText(path, completion.ToJsonString());
        var index = new DashboardIndex(Registry, [Runs], [root]);
        var row = Assert.Single((await index.ReadAsync()).Runs);
        Assert.Equal("Passed", row.State);
        Assert.Equal("OmittedOnSuccess", row.Details[0].State);
        Assert.Equal("Unreadable", row.Details[1].State);
        Assert.Equal("Saved", index.ReadReview(row.Key, false, default).CheckpointState);
        Assert.Equal("Saved", (await Review(store)).Run.Details[1].State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishedQaValidatesSelectedProgressAgainstTheSettledRun(bool verifiedBuild)
    {
        var store = Save(verifiedBuild: verifiedBuild);
        Assert.Equal("Saved", (await QaRunReport.PublishAsync(store, 0)).State);
        var (exit, text) = await Report(true, "--allow-root", root, "--run", store.DirectoryPath,
            "--approve-sharing", store.RunId, "--reviewed-for-secrets", "--qa-checkpoint", "A");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(text);
        var progress = doc.RootElement.GetProperty("details").GetProperty("playtestProgress");
        var qa = new Gua.Reporting.LocalReport(Runs, store.RunId);
        if (!verifiedBuild)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => qa.ValidatePlaytestProgressAsync(progress));
            return;
        }
        await qa.ValidatePlaytestProgressAsync(progress);

        foreach (var field in new[] { "approvedForSharing", "scenarioSha256", "status" })
        {
            var copy = JsonNode.Parse(progress.GetRawText())!;
            if (field == "status") copy["checkpoints"]![0]!["status"] = "initial";
            else if (field == "scenarioSha256") copy[field] = new string('0', 64);
            else copy[field] = false;
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                qa.ValidatePlaytestProgressAsync(JsonSerializer.SerializeToElement(copy)));
        }
    }

    [Fact]
    public async Task QaSharingIsExplicitRunBoundAndContainsOnlySelectedProgress()
    {
        var store = Save();
        string[] input = ["--allow-root", root, "--run", store.DirectoryPath];
        string[] approved = [..input, "--approve-sharing", store.RunId, "--reviewed-for-secrets"];
        string[] ids = ["--qa-checkpoint","B","--qa-checkpoint","A","--qa-checkpoint","E"];
        string[] args = [..approved, ..ids];
        var (exit, text) = await Report(true, args);
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(text);
        var progress = Assert.Single(doc.RootElement.GetProperty("details").EnumerateObject());
        Assert.Equal("playtestProgress", progress.Name);
        Assert.Equal(store.RunId, progress.Value.GetProperty("runId").GetString());
        Assert.Equal(Hash(Scenario("宝箱回収")), progress.Value.GetProperty("scenarioSha256").GetString());
        Assert.True(progress.Value.GetProperty("approvedForSharing").GetBoolean());
        Assert.True(progress.Value.GetProperty("reviewedForSecrets").GetBoolean());
        var points = progress.Value.GetProperty("checkpoints");
        Assert.Equal(["A","B","E"], points.EnumerateArray().Select(p => p.GetProperty("id").GetString()));
        Assert.Equal(5, points[2].GetProperty("order").GetInt32());
        Assert.Equal("indeterminate", points[2].GetProperty("status").GetString());
        Assert.Equal(75000, points[0].GetProperty("firstRunUs").GetInt64());
        Assert.Equal(135000, points[0].GetProperty("reaches")[1].GetProperty("runUs").GetInt64());
        Assert.Equal("initial", points[1].GetProperty("status").GetString());
        Assert.Equal(1, points[1].GetProperty("reachCount").GetInt32());
        Assert.Equal(0, points[1].GetProperty("firstRunUs").GetInt64());
        foreach (var marker in new[] { "name", "description", "video", "state-", "action", "unknownCode", "private", "historyOmitted", "condition", "onerror" })
            Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, (await Report(false, args)).Exit);
        Assert.Equal(2, (await Report(true, approved)).Exit);
        Assert.Equal(2, (await Report(true, [..input,..ids])).Exit);
        Assert.Equal(2, (await Report(true, [..input,..ids,"--approve-sharing",store.RunId])).Exit);
        Assert.Equal(2, (await Report(true, [..input,..ids,"--approve-sharing",Save().RunId,"--reviewed-for-secrets"])).Exit);
        Assert.Equal(2, (await Report(true, [..args,"--qa-checkpoint","A"])).Exit);
        Assert.Equal(2, (await Report(true, [..args,"--qa-checkpoint","unknown"])).Exit);
        Assert.Equal(2, (await Report(true, [..args,"--output",Path.Combine(root,"no.html")])).Exit);
        File.Delete(Path.Combine(store.DirectoryPath, "checkpoints.json"));
        var refused = await Report(true, args);
        Assert.Equal(2, refused.Exit);
        Assert.DoesNotContain("playtestProgress", refused.Text);
    }

    [Fact]
    public async Task QaDoesNotInventATimestampForConfirmationOnlyEvidence()
    {
        var evidence = Evidence();
        var reaches = evidence[0].Reaches.ToArray();
        reaches[1] = reaches[1] with { UsesConfirmationTime = true };
        evidence[0] = evidence[0] with { Reaches = reaches };
        var store = Save(evidence);
        var (exit, text) = await Report(true, "--allow-root", root, "--run", store.DirectoryPath,
            "--approve-sharing", store.RunId, "--reviewed-for-secrets", "--qa-checkpoint", "A");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(text);
        var point = doc.RootElement.GetProperty("details").GetProperty("playtestProgress").GetProperty("checkpoints")[0];
        Assert.Equal(2, point.GetProperty("reachCount").GetInt32());
        Assert.True(point.GetProperty("historyOmitted").GetBoolean());
        Assert.Empty(point.GetProperty("reaches").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, point.GetProperty("lastRunUs").ValueKind);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task QaTimeLimitAppliesBeforeConvertingToMicroseconds(int extraTicks, bool omit)
    {
        var evidence = Evidence();
        var reaches = evidence[0].Reaches.ToArray();
        var time = TimeSpan.FromDays(1) + TimeSpan.FromTicks(extraTicks);
        reaches[1] = reaches[1] with { RunElapsed = time };
        evidence[0] = evidence[0] with { Reaches = reaches, LastConfirmedAt = time };
        var store = Save(evidence);
        var (exit, text) = await Report(true, "--allow-root", root, "--run", store.DirectoryPath,
            "--approve-sharing", store.RunId, "--reviewed-for-secrets", "--qa-checkpoint", "A");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(text);
        var point = doc.RootElement.GetProperty("details").GetProperty("playtestProgress").GetProperty("checkpoints")[0];
        Assert.Equal(2, point.GetProperty("reachCount").GetInt32());
        Assert.Equal(omit ? 0 : 2, point.GetProperty("reaches").GetArrayLength());
        if (omit) Assert.Equal(JsonValueKind.Null, point.GetProperty("lastRunUs").ValueKind);
        else Assert.Equal(86_400_000_000L, point.GetProperty("lastRunUs").GetInt64());
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
