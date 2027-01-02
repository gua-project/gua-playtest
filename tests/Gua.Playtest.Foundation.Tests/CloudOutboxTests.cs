using Gua.Cloud.Client;
using Gua.Reporting.Cloud;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CloudOutboxTests : IDisposable
{
    private readonly string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))).FullName;
    private readonly string id = Guid.NewGuid().ToString("N");
    private CloudDeliveryPolicy Policy => new(true, "https://cloud.example", "outbox", "runner", root,
        "lab", "Windows", "manual", "build", "shop", "v1");
    private string PolicyPath => Path.Combine(root, "policy.json");
    private void Configure(CloudDeliveryPolicy policy) =>
        File.WriteAllBytes(PolicyPath, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
    private string SeedLegacy(byte[] payload, DateTimeOffset nextAttempt, int attempts = 0)
    {
        Directory.CreateDirectory(Policy.DirectoryPath);
        var path = Path.Combine(Policy.DirectoryPath, id + ".pending");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new
        {
            payload, sha256 = Convert.ToHexStringLower(SHA256.HashData(payload)), attempts, nextAttempt
        }, CloudDeliveryPolicy.Json));
        return path;
    }

    [Fact]
    public async Task PoliciesAndHeadlessReceiptsWithoutNewFieldsKeepTheirOriginalBytes()
    {
        var old = new
        {
            Policy.Enabled, Policy.Origin, Policy.Project, Policy.RunnerId, Policy.StateDirectory, Policy.DeviceId,
            Policy.DeviceOs, Policy.Trigger, Policy.BuildId, Policy.ScenarioId, Policy.DefinitionVersion
        };
        var serialized = JsonSerializer.SerializeToUtf8Bytes(old, CloudDeliveryPolicy.Json);
        File.WriteAllBytes(PolicyPath, serialized);
        var restored = await CloudDeliveryPolicy.LoadAsync(PolicyPath, default);
        Assert.Equal(Path.Combine(root, Convert.ToHexStringLower(SHA256.HashData(serialized))), restored.DirectoryPath);
        var payload = CloudClientFixture.Summary(id, Policy, new string('a', 40));
        var before = JsonSerializer.SerializeToUtf8Bytes(new { policy = old, policyPath = PolicyPath, payload }, CloudDeliveryPolicy.Json);
        var upload = JsonSerializer.Deserialize<HeadlessRunner.AttemptUpload>(before, CloudDeliveryPolicy.Json)!;
        Assert.Null(upload.Source);
        Assert.Equal(before, JsonSerializer.SerializeToUtf8Bytes(upload, CloudDeliveryPolicy.Json));
    }

    [Fact]
    public async Task LegacyQueueMigratesBeforeItsDueTimeAndReplaysTheFrozenBodyOnlyOnce()
    {
        Configure(Policy);
        var clock = new Clock();
        using var service = new Service(id) { Offline = false, LoseReply = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var bytes = CloudClientFixture.Summary(id, Policy);
        var old = SeedLegacy(bytes, clock.Now.AddSeconds(8), 3);
        var backup = File.ReadAllBytes(old);
        CloudOutbox Reopen() => new(Policy, PolicyPath, client, clock);
        var qa = new RunOutbox(Policy.DirectoryPath);
        Assert.False(await Reopen().FlushAsync(default));
        Assert.Equal(0, service.Calls);
        Assert.Equal(id, Assert.Single(qa.PendingSummaryIds(client.RegistrationKey)));
        Assert.False(File.Exists(old));
        // Simulate termination between QA's create-only publication and retiring the old entry.
        File.WriteAllBytes(old, backup);
        clock.Now += TimeSpan.FromSeconds(8);
        Assert.True(await Reopen().FlushAsync(default));
        Assert.Empty(qa.PendingSummaryIds(client.RegistrationKey));
        Assert.False(File.Exists(old));
        File.WriteAllBytes(old, backup);
        Assert.True(await Reopen().FlushAsync(default));
        Assert.Equal(bytes, Assert.Single(service.Requests));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public async Task DuplicateImportDoesNotDiscardLegacyBytesIfQaCannotConfirmTheFrozenBody()
    {
        Configure(Policy);
        var clock = new Clock();
        using var service = new Service(id) { Offline = false, LoseReply = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var bytes = CloudClientFixture.Summary(id, Policy);
        var legacy = SeedLegacy(bytes, clock.Now.AddSeconds(2), 1);
        var saved = File.ReadAllBytes(legacy);
        var outbox = new CloudOutbox(Policy, PolicyPath, client, clock);
        Assert.False(await outbox.FlushAsync(default));
        var entry = Path.Combine(Policy.DirectoryPath, "summary-outbox", id + ".json");
        var durable = File.ReadAllBytes(entry);
        File.WriteAllBytes(legacy, saved);
        File.WriteAllText(entry, "{}");
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.False(await outbox.FlushAsync(default));
        Assert.Equal(saved, File.ReadAllBytes(legacy));
        Assert.Equal(0, service.Calls);

        File.WriteAllBytes(entry, durable);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(await outbox.FlushAsync(default));
        Assert.False(File.Exists(legacy));
        var other = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
        other["scenarioSha256"] = new string('c', 64);
        SeedLegacy(JsonSerializer.SerializeToUtf8Bytes(other), DateTimeOffset.MinValue);
        Assert.False(await outbox.FlushAsync(default));
        Assert.True(File.Exists(legacy));
        Assert.Equal(bytes, Assert.Single(service.Requests));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AcknowledgementForAnotherProjectionOrPolicyCannotRetireTheOriginal(bool differentPolicy)
    {
        Configure(Policy);
        var clock = new Clock();
        using var service = new Service(id) { Offline = false, LoseReply = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var bytes = CloudClientFixture.Summary(id, Policy);
        var legacy = SeedLegacy(bytes, clock.Now.AddSeconds(2), 1);
        var saved = File.ReadAllBytes(legacy);
        var outbox = new CloudOutbox(Policy, PolicyPath, client, clock);
        Assert.False(await outbox.FlushAsync(default));
        var target = Path.Combine(Policy.DirectoryPath, "summary-outbox", id + ".json");
        var original = File.ReadAllBytes(target);

        // Restore only QA's genuine acknowledged file from a different backup.
        // It has the same registration and Run ID, and a valid QA summary hash.
        var other = differentPolicy ? Policy with { OrganizationId = "other" } : Policy;
        var body = System.Text.Json.Nodes.JsonNode.Parse(bytes)!;
        if (!differentPolicy) body["scenarioSha256"] = new string('c', 64);
        var foreignBytes = JsonSerializer.SerializeToUtf8Bytes(body);
        var foreignState = Path.Combine(root, "other");
        Configure(other);
        var submission = new QaSubmission(other, PolicyPath, client, foreignState, id, null, QaRunReport.Hash(foreignBytes));
        await submission.PrepareAsync(QaSubmission.Parse(foreignBytes), false, default);
        await submission.SendAsync(default);
        Assert.Equal(foreignBytes, Assert.Single(service.Requests));
        Configure(Policy);
        File.Copy(Path.Combine(foreignState, "summary-outbox", id + ".json"), target, true);
        File.WriteAllBytes(legacy, saved);
        clock.Now += TimeSpan.FromSeconds(2);

        Assert.False(await outbox.FlushAsync(default));
        Assert.Equal(saved, File.ReadAllBytes(legacy));
        Assert.True(File.Exists(Path.Combine(Policy.DirectoryPath, id + ".retry")));
        Assert.DoesNotContain("Submitted", File.ReadAllText(Path.Combine(Policy.DirectoryPath, "runs", id, "transfer.json")));
        Assert.Single(service.Requests);
        File.WriteAllBytes(target, original);
        clock.Now += TimeSpan.FromMinutes(1);
        Assert.True(await outbox.FlushAsync(default));
        Assert.False(File.Exists(legacy));
        Assert.Equal(2, service.Requests.Count);
        Assert.Equal(bytes, service.Requests[1]);
    }

    [Fact]
    public async Task OversizeQaStorageIsRejectedEvenWhenTheJsonAndDigestAreStillValid()
    {
        Configure(Policy);
        using var service = new Service(id) { Offline = false, LoseReply = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var outbox = new CloudOutbox(Policy, PolicyPath, client, new Clock());
        var bytes = CloudClientFixture.Summary(id, Policy);
        await outbox.EnqueueAsync(id, bytes, null, default);
        var entry = Path.Combine(Policy.DirectoryPath, "summary-outbox", id + ".json");
        File.AppendAllText(entry, new string(' ', 65536));
        Assert.False(await outbox.FlushAsync(default));
        Assert.Equal(0, service.Calls);
        Assert.True(File.Exists(Path.Combine(Policy.DirectoryPath, id + ".retry")));
    }

    [Fact]
    public async Task RestartsCannotRebindARetryOrLoseTheAcknowledgement()
    {
        Configure(Policy);
        var clock = new Clock();
        using var service = new Service(id) { Offline = false, LoseReply = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var bytes = CloudClientFixture.Summary(id, Policy);
        var outbox = new CloudOutbox(Policy, PolicyPath, client, clock);
        await outbox.EnqueueAsync(id, bytes, null, default);
        var retry = Path.Combine(Policy.DirectoryPath, id + ".retry");
        var metadata = File.ReadAllBytes(retry);
        Assert.DoesNotContain(Convert.ToBase64String(bytes), Encoding.UTF8.GetString(metadata));
        var corrupt = System.Text.Json.Nodes.JsonNode.Parse(metadata)!;
        corrupt["entry"]!["sha256"] = new string('9', 64);
        File.WriteAllText(retry, corrupt.ToJsonString());
        Assert.False(await outbox.FlushAsync(default));
        Assert.Equal(0, service.Calls);
        File.Delete(retry);
        Assert.False(await outbox.FlushAsync(default));
        Assert.Equal(0, service.Calls);
        File.WriteAllBytes(retry, metadata);
        Assert.True(await outbox.FlushAsync(default));

        // Process loss between QA's durable acknowledgement and the local receipt.
        var transfer = Path.Combine(Policy.DirectoryPath, "runs", id, "transfer.json");
        File.Delete(transfer);
        File.WriteAllBytes(retry, metadata);
        Assert.True(await new CloudOutbox(Policy, PolicyPath, client, clock).FlushAsync(default));
        Assert.Contains("Submitted", File.ReadAllText(transfer));
        Assert.Equal(bytes, Assert.Single(service.Requests));
        Assert.False(File.Exists(retry));
    }

    [Theory]
    [InlineData("../outside", "ProfileOrganizationInvalid")]
    [InlineData("org?project=p", "ProfileOrganizationInvalid")]
    [InlineData("team-1_2", "ProfileOriginOrProjectInvalid")]
    public async Task ProfileOrganizationIsAnIdentifierAndNeverAnArbitraryLink(string organization, string code)
    {
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["profile", "add", "runner", "--pipeline", "unused",
            "--origin", "invalid", "--project", Policy.Project, "--device", "lab", "--organization-id", organization,
            "--github-source", "--json"], output));
        Assert.Contains(code, output.ToString());
    }

    public void Dispose() => Directory.Delete(root, true);
    internal sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    internal sealed class Service(string id, string project = "outbox") : HttpMessageHandler
    {
        internal readonly List<byte[]> Requests = [];
        internal int Calls;
        internal bool Offline = true;
        internal bool LoseReply = true;
        internal bool ExpiredGrant;
        internal Action? OnExchange;
        internal TimeSpan Latency;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            Assert.Equal("https", request.RequestUri!.Scheme);
            if (Offline) throw new HttpRequestException();
            await Task.Delay(Latency, token);
            if (request.RequestUri.PathAndQuery == $"/api/v1/projects/{project}/runner/token?scope=runs:write")
            {
                Assert.Equal("credential", request.Headers.Authorization?.Parameter);
                OnExchange?.Invoke();
                return CloudClientFixture.Grant("runs:write", expired: ExpiredGrant);
            }
            Assert.Equal($"/api/v1/projects/{project}/runner/runs", request.RequestUri.AbsolutePath);
            Assert.Equal("short-lived", request.Headers.Authorization?.Parameter);
            Requests.Add(await request.Content!.ReadAsByteArrayAsync(token));
            if (LoseReply) { LoseReply = false; throw new HttpRequestException(); }
            return Reply(HttpStatusCode.OK, new { runId = id });
        }
        private static HttpResponseMessage Reply(HttpStatusCode status, object body) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body)) };
    }

    [Fact]
    public async Task StandaloneDeliveryWaitsForActiveAttemptAndRetainsPerRequestTimeouts()
    {
        Configure(Policy);
        var target = new RunnerEndpoint(Policy.Origin, Policy.Project).CredentialTarget;
        using var service = new Service(id) { Offline = false, LoseReply = false, Latency = TimeSpan.FromSeconds(4.2) };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var box = new CloudOutbox(Policy, PolicyPath, client, TimeProvider.System);
        await box.EnqueueAsync(id, CloudClientFixture.Summary(id, Policy), null, default);
        using (await CloudRegistration.LockAsync(target, default, ".attempt"))
        {
            Assert.False(await box.FlushAsync(default));
            Assert.Equal(0, service.Calls);
        }
        Assert.True(await box.FlushAsync(default));
        Assert.Equal(2, service.Calls);
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(10, 10)]
    [InlineData(11, 11)]
    public async Task AttemptProjectionFailurePreservesGameExit(int runExit, int expectedExit)
    {
        var attempt = new HeadlessRunner.Attempt("registration", Policy.RunnerId, new(new("job", "attempt", "profile"), id));
        var start = new RunStartIdentity(id, new("different-scenario", "v1", new string('a', 64), Policy.BuildId,
            new string('b', 64)), new string('c', 64));
        var run = JsonSerializer.Serialize(new { details = new { runId = id, connection = "ready" } });
        Assert.Equal(expectedExit, await PipelineUpload.PrepareAttemptAsync(attempt, Policy, PolicyPath, new string('f', 40), start, run, runExit));
        Assert.Null(attempt.Pending);
    }

    [Fact]
    public async Task DisabledJobPolicyUsesTheLocalRunEntryPoint()
    {
        Configure(Policy with { Enabled = false });
        var pipeline = Path.Combine(root, "pipeline.json");
        File.WriteAllText(pipeline, JsonSerializer.Serialize(new { mode = "test-only", cloudPolicy = PolicyPath, run = new[] { "observe-run" } }));
        using var expected = new StringWriter();
        var expectedExit = await CliApplication.ExecuteAsync(["run", "--mode", "observe", "--json"], expected, TextWriter.Null, default);
        using var output = new StringWriter();
        var attempt = new HeadlessRunner.Attempt("unused", Policy.RunnerId, new(new("job", "attempt", "profile"), id));
        Assert.Equal(expectedExit, await PipelineCommand.ExecuteAsync(["pipeline", "--config", pipeline, "--upload"], output,
            TextWriter.Null, true, default, attempt));
        Assert.Equal(expected.ToString(), output.ToString());
        Assert.Null(attempt.Pending);
    }

    [Fact]
    public async Task ExpiredGrantKeepsStandaloneRunQueuedUntilTheNextExchange()
    {
        Configure(Policy);
        var clock = new Clock();
        using var service = new Service(id) { Offline = false, LoseReply = false, ExpiredGrant = true };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var box = new CloudOutbox(Policy, PolicyPath, client, clock);
        var bytes = CloudClientFixture.Summary(id, Policy);
        await box.EnqueueAsync(id, bytes, null, default);
        Assert.False(await box.FlushAsync(default));
        Assert.Equal(1, service.Calls);
        Assert.Empty(service.Requests);
        Assert.Equal(id, Assert.Single(new RunOutbox(Policy.DirectoryPath).PendingSummaryIds(client.RegistrationKey)));

        service.ExpiredGrant = false;
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.True(await box.FlushAsync(default));
        Assert.Equal(3, service.Calls);
        Assert.Equal(bytes, Assert.Single(service.Requests));
        Assert.Empty(new RunOutbox(Policy.DirectoryPath).PendingSummaryIds(client.RegistrationKey));
    }

    [Fact]
    public async Task Restart_backoff_and_lost_ack_replay_the_same_payload()
    {
        var clock = new Clock();
        using var service = new Service(id);
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        Configure(Policy);
        CloudOutbox Open() => new(Policy, PolicyPath, client, clock);
        var bytes = CloudClientFixture.Summary(id, Policy);
        await Open().EnqueueAsync(id, bytes, null, default);
        Assert.False(await Open().FlushAsync(default));
        service.Offline = false;
        Assert.False(await Open().FlushAsync(default));
        Assert.Equal(1, service.Calls);
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.False(await Open().FlushAsync(default));
        Assert.Single(service.Requests);
        clock.Now += TimeSpan.FromSeconds(4);
        Assert.True(await Open().FlushAsync(default));
        Assert.True(await Open().FlushAsync(default));
        Assert.Equal(2, service.Requests.Count);
        Assert.All(service.Requests, request => Assert.Equal(bytes, request));
        Assert.Empty(new RunOutbox(Policy.DirectoryPath).PendingSummaryIds(client.RegistrationKey));
    }

    [Theory]
    [InlineData("game")]
    [InlineData("connection")]
    [InlineData("device")]
    [InlineData("result")]
    [InlineData("report")]
    [InlineData("exit")]
    [InlineData("version")]
    public async Task EvenChecksumValidOutboxDataCannotUploadLocalFilesOrDifferentIdentities(string field)
    {
        Configure(Policy);
        using var service = new Service(id) { Offline = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var box = new CloudOutbox(Policy, PolicyPath, client, TimeProvider.System);
        var body = System.Text.Json.Nodes.JsonNode.Parse(CloudClientFixture.Summary(id, Policy))!;
        if (field == "device") body[field]!["os"] = "iOS";
        else if (field == "result") body[field]!["runId"] = Guid.NewGuid().ToString("N");
        else if (field == "exit") body["cli"]!["exitCode"] = 10;
        else if (field == "version") body["schemaVersion"] = "1";
        else body[field] = "C:/Private/game.exe";
        var malformed = JsonSerializer.SerializeToUtf8Bytes(body);
        var error = await Record.ExceptionAsync(() => box.EnqueueAsync(id, malformed, null, default));
        Assert.True(error is InvalidDataException or JsonException);
        var original = SeedLegacy(malformed, DateTimeOffset.MinValue);
        Assert.False(await box.FlushAsync(default));
        Assert.True(File.Exists(original));
        Assert.Equal(0, service.Calls);
        Assert.Empty(service.Requests);
    }

    [Fact]
    public async Task Disabled_and_corrupt_receipts_issue_no_requests()
    {
        using var service = new Service(id);
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        Configure(Policy);
        var box = new CloudOutbox(Policy, PolicyPath, client, TimeProvider.System);
        var file = SeedLegacy(CloudClientFixture.Summary(id, Policy), DateTimeOffset.MinValue);
        var disabled = Policy with { Enabled = false };
        var config = Path.Combine(root, "disabled.json");
        File.WriteAllBytes(config, JsonSerializer.SerializeToUtf8Bytes(disabled, CloudDeliveryPolicy.Json));
        using var output = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["cloud-flush", "--config", config, "--watch", "--json"], output));
        Assert.Contains("CloudDisabled", output.ToString());
        Assert.True(File.Exists(file));
        var entry = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(file))!;
        entry["sha256"] = new string('0', 64);
        File.WriteAllText(file, entry.ToJsonString());
        Assert.False(await box.FlushAsync(default));
        Assert.True(File.Exists(file));
        Assert.Equal(0, service.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Permission_is_rechecked_before_each_request(bool duringExchange)
    {
        // Windows is the only platform on which the product enables Cloud delivery.
        if (duringExchange && !OperatingSystem.IsWindows()) return;
        Configure(Policy);
        using var service = new Service(id) { Offline = false };
        using var client = CloudClientFixture.Open(service, root, project: Policy.Project);
        var box = new CloudOutbox(Policy, PolicyPath, client, TimeProvider.System);
        foreach (var runId in new[] { id, Guid.NewGuid().ToString("N") })
            await box.EnqueueAsync(runId, CloudClientFixture.Summary(runId, Policy), null, default);
        void Disable() => Configure(Policy with { Enabled = false });
        if (duringExchange) service.OnExchange = () =>
        {
            Assert.Throws<IOException>(Disable);
            throw new HttpRequestException();
        };
        else Disable();
        Assert.False(await box.FlushAsync(default));
        Assert.Empty(service.Requests);
        Assert.Equal(duringExchange ? 2 : 0, service.Calls);
        Assert.Equal(2, new RunOutbox(Policy.DirectoryPath).PendingSummaryIds(client.RegistrationKey).Count());
    }

    [Fact]
    public async Task Inaccessible_state_never_reports_a_successful_flush()
    {
        var file = Path.Combine(root, "state");
        File.WriteAllText(file, "occupied");
        Configure(Policy with { StateDirectory = file });
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["cloud-flush", "--config", PolicyPath, "--json"], output));
        Assert.Contains(OperatingSystem.IsWindows() ? "CloudOutboxUnavailable" : "CloudCredentialStoreUnavailable", output.ToString());
    }

    [Fact]
    public async Task Saved_identity_and_exit_are_correlated_without_exporting_private_evidence()
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, id)).FullName;
        var scenario = new { kind = "scenario", scenarioId = "shop", definitionVersion = "v1" };
        var hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(scenario)));
        var env = new string('b', 64);
        var identity = new RunIdentity("shop", "v1", hash, "build", env);
        var start = new RunStartIdentity(id, identity, new string('f', 64));
        var json = CloudDeliveryPolicy.Json;
        File.WriteAllBytes(Path.Combine(dir, "run.json"), JsonSerializer.SerializeToUtf8Bytes(new { kind = "playtestRunStorage",
            storageVersion = 1, runId = id, executionState = "Preparing", profile = "Debug", settings = Array.Empty<string>(),
            versions = new { }, identity, inputs = new[] { new { name = "scenario", sha256 = hash, sourceSha256 = hash, document = scenario } } }, json));
        File.AppendAllText(Path.Combine(dir, "run.json"), new string(' ', 1024 * 1024));
        File.WriteAllBytes(Path.Combine(dir, "result.json"), JsonSerializer.SerializeToUtf8Bytes(new { kind = "result", schemaVersion = 1,
            runId = id, status = "Passed", reason = "GoalSatisfied", origin = "Condition", phase = "Execution",
            postProcessing = new { complete = false, reasons = new[] { "ArtifactFailed" } }, finishedAt = DateTimeOffset.UtcNow }));
        var run = JsonSerializer.SerializeToElement(new { status = "Passed", code = "GoalSatisfied", details = new {
            runId = id, artifactDirectory = dir, effectiveEnvironmentSha256 = env, postProcessingComplete = false,
            connection = "ready", secret = "wss://test/?key=PRIVATE" } });
        var payload = await CloudDelivery.ProjectAsync(Policy, start, run, 11);
        Assert.DoesNotContain("PRIVATE", Encoding.UTF8.GetString(payload));
        Assert.DoesNotContain("artifactDirectory", Encoding.UTF8.GetString(payload));
        using var doc = JsonDocument.Parse(payload);
        Assert.Equal(11, doc.RootElement.GetProperty("cli").GetProperty("exitCode").GetInt32());
        Assert.False(doc.RootElement.GetProperty("result").GetProperty("postProcessingComplete").GetBoolean());
        await Assert.ThrowsAsync<InvalidDataException>(() => CloudDelivery.ProjectAsync(Policy, start, run, 0));
        var resultFile = Path.Combine(dir, "result.json");
        var original = File.ReadAllText(resultFile);
        File.WriteAllText(resultFile, original.Replace("Execution", "UnknownStage"));
        await Assert.ThrowsAsync<InvalidDataException>(() => CloudDelivery.ProjectAsync(Policy, start, run, 11));
        File.WriteAllText(resultFile, original);
        // Replay publishes the result before attempting to store the separate Plan trial.
        File.WriteAllText(resultFile, original.Replace("\"complete\":false", "\"complete\":true")
            .Replace("[\"ArtifactFailed\"]", "[]"));
        var replay = System.Text.Json.Nodes.JsonNode.Parse(run.GetRawText())!;
        var details = replay["details"]!;
        details["driver"] = "guarded-ui-replay";
        details["trialId"] = null;
        details["trialState"] = "SaveFailed";
        details["progress"] = JsonSerializer.SerializeToNode(new { planCompleted = true });
        using var trialFailure = JsonDocument.Parse(await CloudDelivery.ProjectAsync(Policy, start, JsonSerializer.SerializeToElement(replay), 11));
        Assert.False(trialFailure.RootElement.GetProperty("result").GetProperty("postProcessingComplete").GetBoolean());
        Assert.Equal(11, trialFailure.RootElement.GetProperty("cli").GetProperty("exitCode").GetInt32());
        await Assert.ThrowsAsync<InvalidDataException>(() => CloudDelivery.ProjectAsync(Policy, start, run, 11));
        details["trialState"] = "Saved";
        await Assert.ThrowsAsync<InvalidDataException>(() => CloudDelivery.ProjectAsync(Policy, start, JsonSerializer.SerializeToElement(replay), 11));
        File.WriteAllText(resultFile, original);
        File.Delete(Path.Combine(dir, "run.json"));
        await Assert.ThrowsAsync<InvalidDataException>(() => CloudDelivery.ProjectAsync(Policy, start, run, 11));
    }
}
