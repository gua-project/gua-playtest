using Gua.Cloud.Client;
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
    public void Dispose() => Directory.Delete(root, true);
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Service(string id) : HttpMessageHandler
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
            if (request.RequestUri.PathAndQuery == "/api/v1/projects/outbox/runner/token?scope=runs:write")
            {
                Assert.Equal("credential", request.Headers.Authorization?.Parameter);
                OnExchange?.Invoke();
                return CloudClientFixture.Grant("runs:write", expired: ExpiredGrant);
            }
            Assert.Equal("/api/v1/projects/outbox/runner/runs", request.RequestUri.AbsolutePath);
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
        box.Enqueue(id, CloudClientFixture.Summary(id, Policy));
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
        var expectedExit = await CliApplication.ExecuteAsync(["observe-run", "--json"], expected, TextWriter.Null, default);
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
        box.Enqueue(id, bytes);
        Assert.False(await box.FlushAsync(default));
        Assert.Equal(1, service.Calls);
        Assert.Empty(service.Requests);
        Assert.Single(Directory.GetFiles(Policy.DirectoryPath, "*.pending"));

        service.ExpiredGrant = false;
        clock.Now += TimeSpan.FromSeconds(2);
        Assert.True(await box.FlushAsync(default));
        Assert.Equal(3, service.Calls);
        Assert.Equal(bytes, Assert.Single(service.Requests));
        Assert.Empty(Directory.GetFiles(Policy.DirectoryPath, "*.pending"));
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
        Open().Enqueue(id, bytes);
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
        Assert.Empty(Directory.GetFiles(Policy.DirectoryPath, "*.pending"));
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
        box.Enqueue(id, JsonSerializer.SerializeToUtf8Bytes(body));
        Assert.False(await box.FlushAsync(default));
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
        box.Enqueue(id, CloudClientFixture.Summary(id, Policy));
        var file = Assert.Single(Directory.GetFiles(Policy.DirectoryPath, "*.pending"));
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
            box.Enqueue(runId, CloudClientFixture.Summary(runId, Policy));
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
        Assert.Equal(2, Directory.GetFiles(Policy.DirectoryPath, "*.pending").Length);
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
