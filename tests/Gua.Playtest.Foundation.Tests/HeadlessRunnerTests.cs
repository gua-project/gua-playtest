using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution.Cloud;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class HeadlessRunnerTests : IDisposable
{
    // The macOS temporary directory can have a symlinked ancestor. Use the same
    // private, link-free fixture root as CloudOutboxTests for normal submissions.
    private readonly string state = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, "headless-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(state, true);

    private static readonly RunnerEndpoint Endpoint = new("https://cloud.example", "project");
    private static readonly JobAssignment Assignment = new("J", "A", "local");
    private static HttpResponseMessage Claim(string extra = "", string profile = "local") => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"jobId\":\"J\",\"attemptId\":\"A\",\"profileId\":\"" + profile + "\"" + extra + "}", Encoding.UTF8, "application/json")
    };
    private sealed class Service(Func<string, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal bool ExpiredGrant;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.PathAndQuery;
            const string root = "/api/v1/projects/project/runner/";
            Assert.StartsWith(root, path);
            path = path[root.Length..];
            if (path.StartsWith("token?scope="))
            {
                Assert.Equal("credential", request.Headers.Authorization!.Parameter);
                var scope = path.Split('=')[1];
                Assert.True(scope is "jobs:work" or "runs:write" or "runner:self");
                return Task.FromResult(CloudClientFixture.Grant(scope, scope switch
                { "jobs:work" => "job-token", "runner:self" => "self-token", _ => "run-token" }, expired: ExpiredGrant));
            }
            Assert.Equal(path switch { "runs" => "run-token", "self" => "self-token", _ => "job-token" },
                request.Headers.Authorization!.Parameter);
            return respond(path, request, token);
        }
    }
    private RunnerCloudClient Jobs(Func<string, HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        => CloudClientFixture.Open(new Service(send), state, RunnerPermissions.WorkJobs);
    private HeadlessRunner Runner(RunnerCloudClient jobs, Func<string[], CancellationToken, Task<int>> execute,
        Dictionary<string, string[]>? profiles = null, RunnerCloudClient? submissions = null)
        => new(jobs, submissions ?? jobs, Endpoint, "runner", state, profiles ?? new() { ["local"] = ["observe-run"] }, (argv, _, ct) => execute(argv, ct));

    [Theory]
    [InlineData("OWNER/game", "refs/heads/qa", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true)]
    [InlineData("owner/other", "refs/heads/qa", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    [InlineData("owner/game", "refs/heads/QA", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false)]
    [InlineData("owner/game", "refs/heads/qa", "HEAD", false)]
    public void AssignedSourceMustBeAnApprovedRepositoryAndExactRef(string repository, string reference, string sha, bool allowed)
    {
        var local = new PipelineCommand.Source("https://github.com/owner/game.git", "refs/heads/qa", new string('b', 40), state);
        Assert.Equal(allowed, PipelineCommand.Matches(local, new(repository, reference, sha)));
    }

    [Fact]
    public async Task BuildIdentityComesFromEachProductAndPreservesTheRegisteredInputs()
    {
        var fixture = Path.Combine(AppContext.BaseDirectory, "../../../../../fixtures/contracts/environment.json");
        var originalHash = new string('a', 64);
        var original = File.ReadAllText(fixture).Replace("fixture-build-A", "sha256-" + originalHash);
        var template = Path.Combine(state, "environment.json");
        File.WriteAllText(template, original);
        string[] registered = ["observe-run", "--allow-root", state, "--environment", template,
            "--argument", "--environment", "--executable-sha256", originalHash];
        foreach (var bytes in new byte[][] { [1], [2] })
        {
            var product = Path.Combine(state, "game.exe");
            File.WriteAllBytes(product, bytes);
            var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            var run = registered.ToList();
            // A different EXE after the build receipt must not acquire a new valid identity.
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                PipelineCommand.BindProductAsync(run, product, state, default, originalHash));
            Assert.Equal(registered, run);
            Assert.Equal("sha256-" + expected, await PipelineCommand.BindProductAsync(run, product, state, default, expected.ToUpperInvariant()));
            Assert.Equal(expected, run[^1]);
            Assert.Equal("--environment", run[6]);
            Assert.NotEqual(template, run[4]);
            using var environment = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(run[4]));
            Assert.Equal("sha256-" + expected, environment.RootElement.GetProperty("buildId").GetString());
            Assert.Equal(original, File.ReadAllText(template));
        }
    }

    [Fact]
    public void AutomaticSummaryMustKeepTheAssignedCommitAndTrigger()
    {
        var policy = new CloudDeliveryPolicy(true, "https://cloud.example", "project", "runner", state, "device", "Windows",
            "manual", "sha256-" + new string('a', 64), "scenario", "v1");
        var sha = new string('b', 40);
        var job = new JobAttempt(Assignment with { Trigger = "automatic", Source = new("owner/game", "refs/heads/qa", sha) },
            Guid.NewGuid().ToString("N"));
        var build = policy with { Trigger = "automatic", BuildId = "sha256-" + new string('c', 64) };
        void Check(CloudDeliveryPolicy projection, string commit) =>
            CloudDelivery.CheckSummary(QaSubmission.Parse(CloudClientFixture.Summary(job.RunId, projection, commit)),
                policy, job.RunId, job, 0);

        Check(build, sha);
        Assert.Throws<InvalidDataException>(() => Check(build, new string('d', 40)));
        Assert.Throws<InvalidDataException>(() => Check(build with { Trigger = "manual" }, sha));
        Assert.Throws<InvalidDataException>(() => Check(build with { BuildId = "unverified" }, sha));
    }

    [Fact]
    public async Task NeitherStandaloneNorAttemptQueuesWriteThroughALinkedStateDirectory()
    {
        var target = Directory.CreateDirectory(Path.Combine(state, "target"));
        var link = Path.Combine(state, "alias");
        await CliEntryTests.CreateDirectoryLink(link, target.FullName);
        try
        {
            var policy = new CloudDeliveryPolicy(true, "https://cloud.example", "project", "runner", link,
                "device", "Windows", "manual", "build", "scenario", "v1");
            var file = Path.Combine(state, "policy.json");
            File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
            using var client = CloudClientFixture.Open(new Service((_, _, _) =>
                throw new InvalidOperationException("Unexpected request")), state);
            var id = Guid.NewGuid().ToString("N");
            var standalone = new CloudOutbox(policy, file, client, TimeProvider.System);
            var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                standalone.EnqueueAsync(id, CloudClientFixture.Summary(id, policy), null, default));
            Assert.Equal("LinkedArtifactPath", error.Message);

            var payload = CloudClientFixture.Summary(id, policy, new string('a', 40));
            var attempt = new QaSubmission(policy, file, client, Path.Combine(link, "attempt-runs"), id, null,
                QaRunReport.Hash(payload), new(Assignment, id), 0);
            error = await Assert.ThrowsAsync<InvalidDataException>(() =>
                attempt.PrepareAsync(QaSubmission.Parse(payload), false, default));
            Assert.Equal("LinkedArtifactPath", error.Message);
            Assert.Empty(target.EnumerateFileSystemInfos());
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("automatic")]
    [InlineData("mismatch")]
    [InlineData("lost")]
    [InlineData("corrupt")]
    [InlineData("rebind")]
    [InlineData("foreign-ack")]
    [InlineData("exit")]
    [InlineData("disabled")]
    public async Task RegisteredRunnerRecoversOnlyOriginalAttempt(string disposition)
    {
        var policy = new CloudDeliveryPolicy(true, "https://cloud.example", "project", "runner", state, "device", "Windows",
            "manual", "build", "scenario", "v1");
        string file = Path.Combine(state, "policy.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        var runId = Guid.NewGuid().ToString("N");
        var sha = new string('a', 40);
        var assignment = Assignment;
        var projection = policy;
        if (disposition == "automatic")
        {
            assignment = Assignment with { Trigger = "automatic", Source = new("owner/game", "refs/heads/qa", sha),
                BaselineBranch = "main", Baselines = [] };
            projection = policy with { Trigger = "automatic", BuildId = "sha256-" + new string('b', 64) };
        }
        var payload = CloudClientFixture.Summary(runId, projection, sha);
        var sent = new List<byte[]>();
        var completions = new List<string>();
        bool expired = false;
        using var jobs = Jobs(async (path, req, ct) =>
        {
            if (path == "jobs/J/attempts/A/heartbeat") return new(expired ? HttpStatusCode.Conflict : HttpStatusCode.NoContent);
            Assert.Equal("jobs/J/attempts/A/complete", path);
            var body = await req.Content!.ReadAsStringAsync(ct);
            completions.Add(body);
            return new(disposition == "mismatch" && body.Contains(runId) ? HttpStatusCode.Conflict : HttpStatusCode.NoContent);
        });
        using var submit = CloudClientFixture.Open(new Service(async (path, req, ct) =>
        {
            Assert.Equal("runs", path);
            sent.Add(await req.Content!.ReadAsByteArrayAsync(ct));
            if (sent.Count == 1) throw new HttpRequestException();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { runId }) };
        }), state);
        var dir = Directory.CreateDirectory(Path.Combine(state, jobs.RegistrationKey));
        var delivery = new AttemptDelivery(jobs, submit, Endpoint, "runner", state);
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            delivery.SubmitAsync(new(assignment, runId), new(policy, file, payload), 0, default));
        Assert.Empty(completions);
        var restarted = Runner(jobs, (_, _) => throw new InvalidOperationException("game ran twice"), submissions: submit);
        expired = disposition == "lost";
        if (disposition is "disabled" or "corrupt" or "rebind" or "exit" or "foreign-ack")
        {
            var pending = Path.Combine(dir.FullName, "playtest-upload.json");
            if (disposition == "foreign-ack")
            {
                // A genuine QA acknowledgement for identical bytes in a different lease.
                var foreign = Path.Combine(state, "other");
                var submission = new QaSubmission(policy, file, submit, foreign, runId, null, QaRunReport.Hash(payload),
                    new(assignment with { AttemptId = "B" }, runId), 0);
                await submission.PrepareAsync(QaSubmission.Parse(payload), false, default);
                await submission.SendAsync(default);
                File.Copy(Path.Combine(foreign, "summary-outbox", runId + ".json"),
                    Path.Combine(dir.FullName, "attempt-runs", "summary-outbox", runId + ".json"), true);
            }
            else if (disposition != "disabled")
            {
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(pending))!;
                if (disposition == "rebind") json["job"]!["assignment"]!["attemptId"] = "different";
                else if (disposition == "exit") json["exit"] = 1;
                else json["digest"] = new string('0', 64);
                File.WriteAllText(pending, json.ToJsonString());
            }
            else File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy with { Enabled = false }, CloudDeliveryPolicy.Json));
            await Assert.ThrowsAsync<InvalidDataException>(() => restarted.PollAsync(default));
            Assert.True(File.Exists(pending));
            Assert.Equal(disposition == "foreign-ack" ? 2 : 1, sent.Count);
            Assert.Empty(completions);
            return;
        }
        await restarted.PollAsync(default);
        Assert.All(sent, bytes => Assert.Equal(payload, bytes));
        if (expired)
        {
            Assert.Single(sent);
            Assert.Empty(completions);
        }
        else
        {
            Assert.Equal(2, sent.Count);
            Assert.Contains(runId, completions[0]);
            Assert.Contains("CliExit0", completions[0]);
            if (disposition == "mismatch") Assert.Contains("CliExit12", completions[1]);
            else Assert.Single(completions);
        }
    }

    [Theory]
    [InlineData("jobs:work")]
    [InlineData("runs:write")]
    public async Task ExpiredGrantKeepsRunForTheOriginalAttemptWithoutSending(string scope)
    {
        var policy = new CloudDeliveryPolicy(true, "https://cloud.example", "project", "runner", state,
            "device", "Windows", "manual", "build", "scenario", "v1");
        var file = Path.Combine(state, "policy.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        var id = Guid.NewGuid().ToString("N");
        var payload = CloudClientFixture.Summary(id, policy, new string('a', 40));
        int heartbeats = 0;
        var completed = new List<JsonElement>();
        var sent = new List<byte[]>();
        var work = new Service(async (path, request, ct) =>
        {
            if (path == "jobs/J/attempts/A/heartbeat") heartbeats++;
            else
            {
                Assert.Equal("jobs/J/attempts/A/complete", path);
                completed.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
            }
            return new(HttpStatusCode.NoContent);
        }) { ExpiredGrant = scope == "jobs:work" };
        var submit = new Service(async (path, request, ct) =>
        {
            Assert.Equal("runs", path);
            sent.Add(await request.Content!.ReadAsByteArrayAsync(ct));
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId = id }) };
        }) { ExpiredGrant = scope == "runs:write" };
        using var jobs = CloudClientFixture.Open(work, state, RunnerPermissions.WorkJobs);
        using var submissions = CloudClientFixture.Open(submit, state);
        var pending = Path.Combine(Directory.CreateDirectory(Path.Combine(state, jobs.RegistrationKey)).FullName, "playtest-upload.json");
        var delivery = new AttemptDelivery(jobs, submissions, Endpoint, "runner", state);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            delivery.SubmitAsync(new(Assignment, id), new(policy, file, payload), 0, default));
        Assert.Equal(scope == "jobs:work" ? 0 : 1, heartbeats);
        Assert.Empty(sent);
        Assert.Empty(completed);
        Assert.True(File.Exists(pending));

        work.ExpiredGrant = submit.ExpiredGrant = false;
        await Runner(jobs, (_, _) => throw new InvalidOperationException("game ran twice"), submissions: submissions)
            .PollAsync(default);
        Assert.Equal(payload, Assert.Single(sent));
        var completion = Assert.Single(completed);
        Assert.Equal(id, completion.GetProperty("runId").GetString());
        Assert.Equal("CliExit0", completion.GetProperty("outcome").GetString());
        Assert.False(File.Exists(pending));
    }

    [Fact]
    public async Task CompletionTimeoutAfterAcceptedRunDoesNotLoseTheOriginalAttemptOrResubmit()
    {
        var policy = new CloudDeliveryPolicy(true, "https://cloud.example", "project", "runner", state,
            "device", "Windows", "manual", "build", "scenario", "v1");
        string file = Path.Combine(state, "policy.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        int claims = 0, submissions = 0;
        var completions = new List<string>();
        using var jobs = Jobs(async (path, request, ct) =>
        {
            if (path == "claim") { claims++; return claims == 1 ? Claim() : new(HttpStatusCode.NoContent); }
            if (path.EndsWith("/complete"))
            {
                completions.Add(await request.Content!.ReadAsStringAsync(ct));
                if (completions.Count == 1) throw new TaskCanceledException("response timeout");
            }
            return new(HttpStatusCode.NoContent);
        });
        using var submit = CloudClientFixture.Open(new Service(async (path, request, ct) =>
        {
            Assert.Equal("runs", path);
            submissions++;
            var runId = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("runId").GetString();
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId }) };
        }), state);
        // Inject a settled game result during a real worker poll. Only the adapter is substituted.
        var original = new HeadlessRunner(jobs, submit, Endpoint, "runner", state, new Dictionary<string, string[]>
            { ["local"] = ["observe-run"] }, async (_, id, token) =>
        {
            var payload = CloudClientFixture.Summary(id, policy, new string('a', 40));
            var delivery = new AttemptDelivery(jobs, submit, Endpoint, "runner", state);
            return (await delivery.SubmitAsync(new(Assignment, id), new(policy, file, payload), 0, token)).ExitCode;
        });
        await original.PollAsync(default);
        await Runner(jobs, (_, _) => throw new InvalidOperationException(), submissions: submit).PollAsync(default);
        Assert.Equal(1, claims);
        Assert.Equal(1, submissions);
        Assert.Equal(2, completions.Count);
        Assert.Contains("runId", completions[^1]);
        Assert.Contains("CliExit0", completions[^1]);
        Assert.False(File.Exists(Path.Combine(state, jobs.RegistrationKey, "playtest-upload.json")));
    }

    [Fact]
    public async Task StandaloneFlushStaysQueuedFromFirstHeartbeatThroughCompletion()
    {
        var policy = new CloudDeliveryPolicy(true, "https://cloud.example", "project", "runner", state,
            "device", "Windows", "manual", "build", "scenario", "v1");
        var file = Path.Combine(state, "policy.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        string runId = Guid.NewGuid().ToString("N");
        int sent = 0;
        // Keep the mock exchange locks separate. Waiting for a token lock inside
        // a heartbeat would obscure the registration-wide outbox exclusion.
        using var submit = CloudClientFixture.Open(new Service((path, _, _) =>
        {
            Assert.Equal("runs", path);
            sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { runId }) });
        }), Path.Combine(state, "standalone"));
        var outbox = new CloudOutbox(policy, file, submit, TimeProvider.System);
        await outbox.EnqueueAsync(runId, CloudClientFixture.Summary(runId, policy), null, default);
        var phases = new List<string>();
        var overlaps = new List<string>();
        using var jobs = Jobs(async (path, _, ct) =>
        {
            if (path == "claim") return Claim();
            var phase = path.Split('/')[^1];
            phases.Add(phase);
            using (var window = CloudRegistration.TryLock(Endpoint.CredentialTarget, ".attempt"))
                if (window != null) overlaps.Add(phase);
            var previous = sent;
            await outbox.FlushAsync(ct);
            if (sent != previous) overlaps.Add("sent during " + phase);
            return new(HttpStatusCode.NoContent);
        });
        await Runner(jobs, (_, _) => Task.FromResult(0)).PollAsync(default);
        Assert.Equal("heartbeat", phases.First());
        Assert.Equal("complete", phases.Last());
        Assert.Empty(overlaps);
        Assert.Equal(0, sent);
        var queue = new Gua.Reporting.Cloud.RunOutbox(policy.DirectoryPath);
        Assert.Equal(runId, Assert.Single(queue.PendingSummaryIds(submit.RegistrationKey)));
        Assert.True(await outbox.FlushAsync(default));
        Assert.Equal(1, sent);
        Assert.Empty(queue.PendingSummaryIds(submit.RegistrationKey));
    }

    [Fact]
    public async Task ClaimedPipelineReportsTheExitOfItsLocalProfile()
    {
        var file = Path.Combine(state, "pipeline.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { mode = "build-test",
            source = new { repository = "invalid", trustedRef = "refs/heads/main", sha = new string('a', 40), root = state },
            buildConfig = Path.Combine(state, "never-started"), product = "game.exe", run = new[] { "observe-run" } }));
        string? completion = null;
        using var client = Jobs(async (path, request, ct) =>
        {
            if (path == "claim") return Claim();
            if (path.EndsWith("/complete")) completion = await request.Content!.ReadAsStringAsync(ct);
            return new(HttpStatusCode.NoContent);
        });
        await Runner(client, (_, _) => throw new InvalidOperationException(), new() {
            ["local"] = ["pipeline", "--config", file, "--json"] }).PollAsync(default);
        Assert.Contains("CliExit2", completion);
        Assert.Empty(Directory.EnumerateDirectories(state, "checkout-*"));
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    [InlineData(HttpStatusCode.Unauthorized, 1)]
    public async Task StartupRetriesTransientFailureButStopsOnRevocation(HttpStatusCode first, int requests)
    {
        int calls = 0;
        using var client = CloudClientFixture.Open(new Service((path, _, _) =>
        {
            Assert.Equal("self", path);
            return Task.FromResult(++calls == 1 ? new HttpResponseMessage(first) :
                new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { id = "runner", project = "project", name = "test" }) });
        }), state, RunnerPermissions.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var result = HeadlessRunner.IdentifyAsync(client, timeout.Token, TimeSpan.Zero);
        if (first == HttpStatusCode.Unauthorized) await Assert.ThrowsAsync<HttpRequestException>(() => result);
        else Assert.Equal("runner", (await result).Id);
        Assert.Equal(requests, calls);
    }

    [Fact]
    public async Task AutomaticLabelMetadataDoesNotGrantVisualAccessOrRejectLocalPipeline()
    {
        var assignment = Assignment with { Trigger = "automatic", BaselineBranch = "main", Baselines = [],
            Source = new("owner/game", "refs/heads/main", new string('a', 40)) };
        var outcomes = new List<string>();
        using var client = Jobs(async (path, request, ct) =>
        {
            if (path == "claim") return new(HttpStatusCode.OK) { Content = JsonContent.Create(assignment) };
            if (path.EndsWith("/complete")) outcomes.Add((await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("outcome").GetString()!);
            else Assert.EndsWith("/heartbeat", path);
            return new(HttpStatusCode.NoContent);
        });
        HeadlessRunner Open() => Runner(client, (_, _) => throw new InvalidOperationException(), new()
        {
            ["local"] = ["pipeline", "--config", Path.Combine(state, "missing.json"), "--profile-policy", "policy",
                "--pipeline-sha256", "digest", "--upload", "--github-source"]
        });
        // Replay the original receipt, but never treat a QA visual retry as a second Playtest Run.
        await Open().PollAsync(default);
        await Open().PollAsync(default);
        assignment = assignment with { AttemptId = "B" };
        await Open().PollAsync(default);
        Assert.Equal(["CliExit2", "CliExit2", "ProfileRejected"], outcomes);
    }

    [Fact]
    public async Task OversizedReplyStopsListener()
    {
        using var client = Jobs((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(new byte[128 * 1024 + 1]) }));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Runner(client, (_, _) =>
            throw new InvalidOperationException()).ListenAsync(stop.Token, TimeSpan.FromMilliseconds(1)));
        Assert.Equal(HttpRequestError.ConfigurationLimitExceeded, error.HttpRequestError);
    }

    [Fact]
    public async Task OfflineAndInsecureOrigin()
    {
        using var output = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["headless", "--json"], output));
        Assert.Contains("CloudDisabled", output.ToString());
        Assert.Equal(2, await CliApplication.ExecuteAsync(["headless", "--connect", "--origin", "http://localhost",
            "--project", "p", "--profiles", "unused", "--state", "unused"], output));
    }

    [Fact]
    public async Task ReconnectResendsReceiptAfterLostCompletionWithoutRerun()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int claims = 0, runs = 0, completions = 0;
        using var client = Jobs((path, _, _) =>
        {
            if (path == "claim")
            {
                if (++claims == 1) throw new HttpRequestException();
                return Task.FromResult(Claim());
            }
            if (path.EndsWith("/complete"))
            {
                if (++completions == 1) throw new HttpRequestException();
                stop.Cancel();
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        });
        var runner = Runner(client, (args, ct) =>
        {
            Assert.Equal(new[] { "observe-run" }, args);
            runs++;
            return Task.FromResult(0);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ListenAsync(stop.Token, TimeSpan.FromMilliseconds(1)));
        Assert.Equal((3, 2, 1), (claims, completions, runs));
    }

    [Fact]
    public async Task RevocationCancelsAndJoinsExecution()
    {
        int beats = 0;
        bool cleaned = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var client = Jobs(async (path, request, ct) =>
        {
            if (path == "claim") return Claim();
            Assert.EndsWith("/heartbeat", path);
            if (++beats <= 2) return new(HttpStatusCode.NoContent);
            await started.Task.WaitAsync(ct);
            return new(HttpStatusCode.Conflict);
        });
        var runner = Runner(client, async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { cleaned = true; }
            return 0;
        });
        await runner.PollAsync(timeout.Token).WaitAsync(timeout.Token);
        Assert.True(cleaned);
        Assert.Equal(3, beats);
    }

    [Fact]
    public async Task RevokedAfterDiskReservationNeverStarts()
    {
        int beats = 0;
        using var client = Jobs((path, _, _) => Task.FromResult(path == "claim" ? Claim() :
            new HttpResponseMessage(++beats == 1 ? HttpStatusCode.NoContent : HttpStatusCode.Conflict)));
        var runs = 0;
        await Runner(client, (_, _) => Task.FromResult(++runs)).PollAsync(default);
        Assert.Equal(0, runs);
        Assert.Equal(2, beats);
    }

    [Fact]
    public async Task ReceiptSurvivesProfileRemovalAndRefusesChangedIdentity()
    {
        var claim = Claim();
        var outcomes = new List<string>();
        using var client = Jobs(async (path, request, ct) =>
        {
            if (path == "claim") return claim;
            if (path.EndsWith("/complete"))
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
                outcomes.Add(body.RootElement.GetProperty("outcome").GetString()!);
            }
            return new(HttpStatusCode.NoContent);
        });
        await Runner(client, (_, _) => Task.FromResult(0)).PollAsync(default);
        var restarted = Runner(client, (_, _) => throw new InvalidOperationException(), new() { ["other"] = ["click-run"] });
        claim = Claim();
        await restarted.PollAsync(default);
        claim = Claim(profile: "other");
        await restarted.PollAsync(default);
        claim = new(HttpStatusCode.OK) { Content = JsonContent.Create(Assignment with { AttemptId = "B" }) };
        await restarted.PollAsync(default);
        Assert.Equal(new[] { "CliExit0", "CliExit0", "ProfileRejected", "AlreadyClaimed" }, outcomes);
    }

    [Theory]
    [InlineData(",\"tls\":false")]
    [InlineData(",\"command\":[\"build\",\"--config\",\"remote.json\"]")]
    [InlineData(",\"baselineBranch\":\"main\"")]
    [InlineData(",\"trigger\":\"automatic\",\"source\":{\"repository\":\"owner/game\",\"ref\":\"refs/heads/main\",\"commitSha\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    [InlineData("", "unknown")]
    [InlineData("", "local", true)]
    public async Task OverridesUnknownOrLegacyJobsNeverDispatch(string extra, string profile = "local", bool legacy = false)
    {
        var claims = new List<JsonElement>();
        var completions = new List<string>();
        using var client = Jobs(async (path, request, ct) =>
        {
            if (path == "claim")
            {
                claims.Add(await request.Content!.ReadFromJsonAsync<JsonElement>(ct));
                return Claim(extra, profile);
            }
            if (path.EndsWith("/complete")) completions.Add(await request.Content!.ReadAsStringAsync(ct));
            return new(HttpStatusCode.NoContent);
        });
        if (legacy) File.WriteAllText(Path.Combine(state, Convert.ToHexString(SHA256.HashData("J"u8))), "");
        int dispatches = 0;
        await Runner(client, (_, _) => Task.FromResult(++dispatches), new()
        {
            ["local"] = ["observe-run"],
            ["dynamic"] = ["pipeline", "--config", "local", "--profile-policy", "policy", "--pipeline-sha256", "digest", "--upload", "--github-source"]
        }).PollAsync(default);
        var advertisement = Assert.Single(claims);
        Assert.True(advertisement.GetProperty("supportsGitHubSource").GetBoolean());
        Assert.Equal(["dynamic", "local"], advertisement.GetProperty("profileIds").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(0, dispatches);
        Assert.Contains("ProfileRejected", Assert.Single(completions));
    }
}
