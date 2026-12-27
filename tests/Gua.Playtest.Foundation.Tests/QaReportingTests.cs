using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Reporting.Cloud;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class CheckpointReportTests
{
    private async Task<JsonElement> SavedDetails(RunArtifactStore store)
    {
        var response = await Report(true, "--allow-root", root, "--run", store.DirectoryPath);
        Assert.Equal(0, response.Exit);
        using var json = JsonDocument.Parse(response.Text);
        return json.RootElement.GetProperty("details").Clone();
    }

    [Fact]
    public async Task ThePublicReportBindsOnlyFourSettledDocumentsAndPreservesLegacyViewing()
    {
        var store = Save(recording: Example);
        var directory = store.DirectoryPath;
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(directory, name));
        var original = Directory.GetFiles(directory, "*", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetRelativePath(directory, file), file => Hash(File.ReadAllBytes(file)));
        var legacy = await SavedDetails(store);
        Assert.Equal("NotRecorded", legacy.GetProperty("qaReport").GetProperty("state").GetString());
        Assert.False(File.Exists(Path.Combine(directory, "envelope.json")));
        var receipt = await QaRunReport.PublishAsync(store, 0);
        Assert.Equal("Saved", receipt.State);
        Assert.Equal(Hash(Read("artifacts.json")), receipt.ManifestSha256);
        var qa = new Gua.Reporting.LocalReport(Runs, store.RunId);
        var references = await qa.ReadAdapterArtifactsAsync();
        Assert.Equal(["playtest-run", "playtest-primary", "playtest-completion", "playtest-result"], references.Select(a => a.Kind));
        foreach (var reference in references)
        {
            Assert.Equal(store.RunId, reference.RunId);
            Assert.Equal(reference.Kind[9..] + ".json", reference.Path);
            Assert.Equal(Read(reference.Path).Length, reference.Bytes);
            Assert.Equal(Hash(Read(reference.Path)), reference.Sha256);
        }
        using var envelope = JsonDocument.Parse(Read("envelope.json"));
        var saved = envelope.RootElement;
        Assert.Equal("playtest", saved.GetProperty("testType").GetString());
        Assert.Equal(Build[7..], saved.GetProperty("environment").GetProperty("buildSha256").GetString());
        Assert.Equal(store.RunId, saved.GetProperty("runId").GetString());
        Assert.Equal("Passed", saved.GetProperty("status").GetString());
        Assert.Equal(0, saved.GetProperty("exitCode").GetInt32());
        Assert.Equal("SaveFailed", (await QaRunReport.PublishAsync(store, 0)).State);
        var current = await SavedDetails(store);
        foreach (var field in new[] { "run", "goalVerified", "checkpoints", "video" })
            Assert.True(JsonElement.DeepEquals(legacy.GetProperty(field), current.GetProperty(field)));
        Assert.Equal("LocalOnly", current.GetProperty("qaReport").GetProperty("transfer").GetString());
        Assert.Equal("NotApproved", current.GetProperty("video").GetProperty("sharing").GetString());
        Assert.Equal("video/movie.mp4", current.GetProperty("storage").GetProperty("movie").GetString());
        var local = await Report(false, "--allow-root", root, "--run", directory);
        Assert.Equal(0, local.Exit);
        Assert.Contains("Playtest からの録画転送  NotSent", local.Text);
        Assert.DoesNotContain("後から録画を追加できません", local.Text);
        foreach (var (path, hash) in original) Assert.Equal(hash, Hash(Read(path)));
    }

    [Theory]
    [InlineData("run.json")]
    [InlineData("primary.json")]
    [InlineData("completion.json")]
    [InlineData("result.json")]
    public async Task CommonReportingRejectsReplacedWriterBytesWithoutOverwritingTheVerdict(string name)
    {
        var store = Save();
        var file = Path.Combine(store.DirectoryPath, name);
        var bytes = File.ReadAllBytes(file);
        // Keep valid JSON and the original length so only the writer's digest detects the replacement.
        var replacement = System.Text.Encoding.UTF8.GetString(bytes).Replace(store.RunId, Guid.NewGuid().ToString("N"));
        File.WriteAllText(file, replacement);
        Assert.Equal("SaveFailed", (await QaRunReport.PublishAsync(store, 0)).State);
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "envelope.json")));
        Assert.Equal(replacement, File.ReadAllText(file));
        Assert.Equal(bytes.Length, new FileInfo(file).Length);
    }

    [Fact]
    public async Task CommonMetadataCannotConsumeTheVerdictOrExceedTheRunBudget()
    {
        var first = Save();
        var bytes = Directory.EnumerateFiles(first.DirectoryPath, "*", SearchOption.AllDirectories)
            .Sum(path => new FileInfo(path).Length);
        var max = checked((int)bytes + 400);
        var store = Save(limits: new(max, max, 10000, max));
        var result = File.ReadAllBytes(Path.Combine(store.DirectoryPath, "result.json"));
        Assert.Equal("SaveFailed", (await QaRunReport.PublishAsync(store, 0)).State);
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "artifacts.json")));
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "envelope.json")));
        Assert.Equal(result, File.ReadAllBytes(Path.Combine(store.DirectoryPath, "result.json")));
        Assert.Equal("Passed", (await Review(store)).Run.State);
    }

    [Fact]
    public async Task LegacyManifestIsReadOnlyAndNeverAuthorizesSubmission()
    {
        var store = Save(recording: Example);
        var receipt = await QaRunReport.PublishAsync(store, 0);
        var directory = store.DirectoryPath;
        File.Delete(Path.Combine(directory, "transfer.json"));
        File.Delete(Path.Combine(directory, "envelope.json"));
        var report = (await SavedDetails(store)).GetProperty("qaReport");
        Assert.Equal("ManifestOnly", report.GetProperty("state").GetString());
        Assert.Equal("Unknown", report.GetProperty("transfer").GetString());
        Assert.Equal(0, (await Report(true, "--allow-root", root, "--run", directory, "--qa-video", "preview")).Exit);
        Assert.Throws<FileNotFoundException>(() => new QaRunSource(directory, receipt.ManifestSha256!).Verify(store.RunId, default));
        Assert.False(File.Exists(Path.Combine(directory, "envelope.json")));
    }

    [Theory]
    [InlineData("body")]
    [InlineData("status")]
    [InlineData("schemaVersion")]
    [InlineData("exitCode")]
    [InlineData("finishedAt")]
    [InlineData("outside")]
    [InlineData("other")]
    [InlineData("role")]
    [InlineData("envelope")]
    [InlineData("transfer")]
    [InlineData("deleted")]
    public async Task CorruptQaDataCannotHideLocalEvidenceOrOpenACloudLink(string problem)
    {
        var store = Save(recording: Example);
        Assert.Equal("Saved", (await QaRunReport.PublishAsync(store, 0)).State);
        var directory = store.DirectoryPath;
        var path = Path.Combine(directory, "artifacts.json");
        var manifest = JsonNode.Parse(File.ReadAllBytes(path))!;
        var envelope = Path.Combine(directory, "envelope.json");
        if (problem == "deleted") File.Delete(path);
        else if (problem == "body") File.AppendAllText(Path.Combine(directory, "primary.json"), " ");
        else if (problem == "transfer") File.Copy(Path.Combine(directory, "result.json"), Path.Combine(directory, "transfer.json"), true);
        else if (problem == "envelope") File.WriteAllText(envelope, "{}");
        else if (problem is "status" or "schemaVersion" or "exitCode" or "finishedAt")
        {
            var value = JsonNode.Parse(File.ReadAllBytes(envelope))!;
            value[problem] = problem switch { "status" => "Failed", "finishedAt" => DateTimeOffset.MinValue, _ => 2 };
            File.WriteAllText(envelope, value.ToJsonString());
        }
        else
        {
            if (problem == "outside") manifest[1]!["path"] = "../primary.json";
            if (problem == "other") manifest[1]!["runId"] = Guid.NewGuid().ToString("N");
            if (problem == "role") manifest[1]!["kind"] = "playtest-result";
            var current = JsonNode.Parse(File.ReadAllBytes(envelope))!;
            current["artifacts"] = manifest.DeepClone();
            File.WriteAllText(path, manifest.ToJsonString());
            File.WriteAllText(envelope, current.ToJsonString());
        }
        var details = await SavedDetails(store);
        Assert.Equal("Passed", details.GetProperty("run").GetProperty("state").GetString());
        Assert.Equal("Partial", details.GetProperty("video").GetProperty("state").GetString());
        Assert.Equal("Saved", details.GetProperty("checkpointState").GetString());
        var qa = details.GetProperty("qaReport");
        Assert.Equal("Unreadable", qa.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, qa.GetProperty("runUrl").ValueKind);
        Assert.Equal(problem == "transfer" ? 0 : 2,
            (await Report(true, "--allow-root", root, "--run", directory, "--qa-video", "preview")).Exit);
        Assert.Equal(problem == "transfer" ? "NotApproved" : "Unavailable",
            details.GetProperty("video").GetProperty("sharing").GetString());
        var text = await Report(false, "--allow-root", root, "--run", directory);
        Assert.Equal(0, text.Exit);
        Assert.Contains(problem == "transfer" ? "共有は別途承認が必要です。" : "QA 共有対象外です。", text.Text);
    }

    [Fact]
    public async Task LegacyVideoRemainsViewableButNeedsAllFourDocumentsForSharing()
    {
        var store = Save(recording: Example);
        var directory = store.DirectoryPath;
        var legacy = await SavedDetails(store);
        Assert.Equal("NotApproved", legacy.GetProperty("video").GetProperty("sharing").GetString());
        Assert.Equal(0, (await Report(true, "--allow-root", root, "--run", directory, "--qa-video", "preview")).Exit);
        File.Delete(Path.Combine(directory, "primary.json"));
        var incomplete = await SavedDetails(store);
        Assert.Equal("NotRecorded", incomplete.GetProperty("qaReport").GetProperty("state").GetString());
        Assert.Equal("Partial", incomplete.GetProperty("video").GetProperty("state").GetString());
        Assert.Equal(2, (await Report(true, "--allow-root", root, "--run", directory, "--qa-video", "preview")).Exit);
        Assert.Equal("Unavailable", incomplete.GetProperty("video").GetProperty("sharing").GetString());
    }

    // The attempt lock is shared by origin and project, even across separate state directories.
    private CloudDeliveryPolicy ReportPolicy(string runId, string? organizationId = null) =>
        new(true, "https://cloud.example", $"report-{runId}", "runner", root, "lab", "Windows",
            "manual", Build, "chests", "v1", organizationId);

    [Theory]
    [InlineData(0, 4)]
    [InlineData(11, 11)]
    public async Task CancellationAfterSettlementKeepsTheApprovedSummaryForRestart(int exit, int expectedExit)
    {
        var store = Save(collision: exit == 11, fail: exit == 11);
        var receipt = await QaRunReport.PublishAsync(store, exit);
        var policy = ReportPolicy(store.RunId);
        var file = Path.Combine(root, "policy.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        var run = JsonSerializer.SerializeToElement(new { status = "Passed", code = "GoalSatisfied",
            details = new { runId = store.RunId, connection = "ready", artifactDirectory = store.DirectoryPath,
                effectiveEnvironmentSha256 = EnvironmentHash, postProcessingComplete = exit == 0, qaReport = receipt } },
            CloudDeliveryPolicy.Json);
        var start = new RunStartIdentity(store.RunId,
            new("chests", "v1", Hash(Scenario("宝箱回収")), Build, EnvironmentHash), new string('f', 64));
        var expected = await CloudDelivery.ProjectAsync(policy, start, run, exit);
        using var output = new StringWriter();
        var observed = await PipelineUpload.CloudAsync(policy, file, start, run.GetRawText(), exit, output,
            TextWriter.Null, true, new CancellationToken(canceled: true));
        Assert.Equal(expectedExit, observed);
        Assert.Contains("Interrupted", output.ToString());
        using var service = new CloudOutboxTests.Service(store.RunId, policy.Project) { Offline = false, LoseReply = false };
        using var client = CloudClientFixture.Open(service, root, project: policy.Project);
        var queue = new RunOutbox(policy.DirectoryPath);
        Assert.Equal(store.RunId, Assert.Single(queue.PendingSummaryIds(client.RegistrationKey)));
        Assert.Equal("Pending", (await SavedDetails(store)).GetProperty("qaReport").GetProperty("transfer").GetString());
        var sender = new CloudOutbox(policy, file, client, new CloudOutboxTests.Clock());
        Assert.True(await sender.FlushAsync(default));
        Assert.True(await sender.FlushAsync(default));
        Assert.Equal(expected, Assert.Single(service.Requests));
        Assert.Equal("Submitted", (await SavedDetails(store)).GetProperty("qaReport").GetProperty("transfer").GetString());
    }

    [Fact]
    public async Task SummaryReceiptSurvivesRestartAndOnlyLinksTheApprovedRunAfterAcknowledgement()
    {
        var store = Save(recording: Example);
        var receipt = await QaRunReport.PublishAsync(store, 0);
        var policy = ReportPolicy(store.RunId, "sample-org");
        var file = Path.Combine(root, "policy.json");
        void Configure(CloudDeliveryPolicy value) => File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(value, CloudDeliveryPolicy.Json));
        Configure(policy);
        var run = JsonSerializer.SerializeToElement(new { status = "Passed", code = "GoalSatisfied",
            details = new { runId = store.RunId, connection = "ready", artifactDirectory = store.DirectoryPath,
                effectiveEnvironmentSha256 = EnvironmentHash, postProcessingComplete = true, qaReport = receipt } }, CloudDeliveryPolicy.Json);
        var body = await CloudDelivery.ProjectAsync(policy, new(store.RunId,
            new("chests", "v1", Hash(Scenario("宝箱回収")), Build, EnvironmentHash), new string('f',64)), run, 0);
        using var service = new CloudOutboxTests.Service(store.RunId, policy.Project) { Offline = false };
        using var client = CloudClientFixture.Open(service, root, project: policy.Project);
        var clock = new CloudOutboxTests.Clock();
        var queue = new RunOutbox(policy.DirectoryPath);
        CloudOutbox Open() => new(policy, file, client, clock);
        await Open().EnqueueAsync(store.RunId, body, QaRunSource.From(run), default);
        Assert.Equal(store.RunId, Assert.Single(queue.PendingSummaryIds(client.RegistrationKey)));
        Assert.Equal("Pending", (await SavedDetails(store)).GetProperty("qaReport").GetProperty("transfer").GetString());
        Assert.False(await Open().FlushAsync(default));
        var failed = (await SavedDetails(store)).GetProperty("qaReport");
        Assert.Equal("Failed", failed.GetProperty("transfer").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("runUrl").ValueKind);
        foreach (var other in new[] { policy with { Enabled = false }, policy with { Project = "other" },
            policy with { RunnerId = "other" }, policy with { DeviceOs = "Linux" }, policy with { OrganizationId = "other" } })
        {
            clock.Now += TimeSpan.FromMinutes(10);
            Configure(other);
            Assert.False(await Open().FlushAsync(default));
            Assert.Single(service.Requests);
            Assert.Equal(2, service.Calls);
        }
        Configure(policy);
        var primary = Path.Combine(store.DirectoryPath, "primary.json");
        byte[] frozen = File.ReadAllBytes(primary);
        File.AppendAllText(primary, " ");
        clock.Now += TimeSpan.FromMinutes(10);
        Assert.False(await Open().FlushAsync(default));
        Assert.Equal(2, service.Calls);
        File.WriteAllBytes(primary, frozen);
        clock.Now += TimeSpan.FromMinutes(10);
        Assert.True(await Open().FlushAsync(default));
        Assert.True(await Open().FlushAsync(default));
        Assert.Empty(queue.PendingSummaryIds(client.RegistrationKey));
        Assert.Equal(2, service.Requests.Count);
        Assert.All(service.Requests, post => Assert.Equal(body, post));
        var status = (await SavedDetails(store)).GetProperty("qaReport");
        Assert.Equal("SummaryOnly", status.GetProperty("sharing").GetString());
        Assert.Equal("Submitted", status.GetProperty("transfer").GetString());
        Assert.Equal($"https://cloud.example/logs/sample-org/report-{store.RunId}/Playtest/{store.RunId}/", status.GetProperty("runUrl").GetString());
        var text = await Report(false, "--allow-root", root, "--run", store.DirectoryPath);
        Assert.Equal(0, text.Exit);
        Assert.Contains("サマリー転送  Submitted", text.Text);
        Assert.Contains("Playtest からの録画転送  NotSent", text.Text);
        Assert.Contains("後から録画を追加できません", text.Text);
        var index = new DashboardIndex(Registry, [Runs], [root]);
        var key = Assert.Single((await index.ReadAsync()).Runs).Key;
        var review = index.ReadReview(key, false, default);
        Assert.Equal(1, review.RootNumber);
        Assert.Equal(status.GetProperty("runUrl").GetString(), QaReportStatus.Read(review, default).RunUrl);
        var sharing = Path.Combine(store.DirectoryPath, "sharing.json");
        File.WriteAllText(sharing, File.ReadAllText(sharing).Replace("https://cloud.example", "javascript:alert(1)"));
        Assert.Null(QaReportStatus.Read(review, default).RunUrl);
    }
}
