using System.Net;
using System.Text;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class HeadlessRunnerTests : IDisposable
{
    readonly string state = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(state, true);

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> send)
            : this((request, _) => Task.FromResult(send(request))) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => send(request, ct);
    }
    static HttpClient Client(Func<string, HttpResponseMessage> handle) => new(new Handler(r =>
    {
        Assert.Equal("Bearer marker", r.Headers.Authorization?.ToString());
        return handle(r.RequestUri!.AbsolutePath);
    })) { BaseAddress = new Uri("https://cloud.test/") };

    static HttpResponseMessage Claim(string extra = "", string profile = "local") => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"jobId\":\"J\",\"attemptId\":\"A\",\"profileId\":\"" + profile + "\"" + extra + "}", Encoding.UTF8, "application/json")
    };

    HeadlessRunner Runner(HttpClient client, Func<string[], CancellationToken, Task<int>> run) =>
        new(client, () => "marker", state, new Dictionary<string, string[]> { ["local"] = ["observe-run"] }, run);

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
    public async Task MixedRegistryKeepsManualProfilesPublishedAndRejectsAutomaticWorkForThem()
    {
        var claims = new List<System.Text.Json.JsonElement>();
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/token"))
                return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(
                    new { id = "runner", scope = "jobs:work", accessToken = "access" }) };
            if (request.RequestUri.AbsolutePath.EndsWith("/heartbeat")) return new(HttpStatusCode.NoContent);
            if (request.RequestUri.AbsolutePath.EndsWith("/complete"))
            {
                Assert.Contains("ProfileRejected", await request.Content!.ReadAsStringAsync(ct));
                return new(HttpStatusCode.NoContent);
            }
            Assert.EndsWith("/claim", request.RequestUri.AbsolutePath);
            using var doc = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsByteArrayAsync(ct));
            claims.Add(doc.RootElement.Clone());
            return Claim(",\"trigger\":\"automatic\",\"source\":{\"repository\":\"owner/game\",\"ref\":\"refs/heads/main\",\"commitSha\":\"" + new string('a', 40) + "\"}", "fixed");
        })) { BaseAddress = new Uri("https://cloud.test/api/v1/projects/p/runner/") };
        CloudCredentialCommand.TryTarget("https://cloud.test", "p", out var registration);
        var profiles = new Dictionary<string, string[]> {
            ["fixed"] = ["observe-run"],
            ["dynamic"] = ["pipeline", "--config", "local", "--profile-policy", "policy", "--pipeline-sha256", "digest", "--upload", "--github-source"]
        };
        await new HeadlessRunner(client, () => "registration", state, profiles,
            (_, _) => throw new InvalidOperationException(), registration).PollAsync(default);
        var claim = Assert.Single(claims);
        Assert.True(claim.GetProperty("supportsGitHubSource").GetBoolean());
        Assert.Equal(new[] { "fixed", "dynamic" }, claim.GetProperty("profileIds").EnumerateArray().Select(id => id.GetString()));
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
            Assert.Equal("sha256-" + expected, await PipelineCommand.BindProductAsync(run, product, state, default));
            Assert.Equal(expected, run[^1]);
            Assert.Equal("--environment", run[6]);
            Assert.NotEqual(template, run[4]);
            using var environment = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(run[4]));
            Assert.Equal("sha256-" + expected, environment.RootElement.GetProperty("buildId").GetString());
            Assert.Equal(original, File.ReadAllText(template));
        }
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("mismatch")]
    [InlineData("lost")]
    public async Task RegisteredRunnerRecoversOnlyOriginalAttempt(string disposition)
    {
        const string origin = "https://cloud.test";
        var root = new Uri(origin + "/api/v1/projects/p/runner/");
        CloudCredentialCommand.TryTarget(origin, "p", out var target);
        var policy = new CloudDeliveryPolicy(true, origin, "p", "runner", state, "device", "Windows",
            "manual", "build", "scenario", "v1");
        string file = Path.Combine(state, "policy.json");
        File.WriteAllBytes(file, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json));
        var runId = Guid.NewGuid().ToString("N");
        var payload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { runId, commitSha = new string('a', 40) });
        static string Key(string value) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(value)));
        var marker = Path.Combine(state, Key("J"));
        File.WriteAllText(marker, "");
        var lease = new HeadlessRunner.Lease("J", "A", "local");
        var upload = HeadlessRunner.Upload.Create(policy, file, runId, payload);
        File.WriteAllBytes(marker + "." + Key("A") + ".done", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { profileId = "local", outcome = "CliExit0", upload, assignment = lease }, CloudDeliveryPolicy.Json));

        var sent = new List<byte[]>();
        var completions = new List<string>();
        string? active = null;
        int exchanges = 0, expired = 0;
        bool loseReply = true;
        string attemptId = "A";
        using var client = new HttpClient(new Handler(async (req, ct) =>
        {
            var path = root.MakeRelativeUri(req.RequestUri!).ToString();
            if (path.StartsWith("token?scope="))
            {
                Assert.Equal("registration", req.Headers.Authorization!.Parameter);
                var scope = path.Split('=')[1];
                active = scope + ++exchanges;
                return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { id = "runner", scope, accessToken = active }) };
            }
            if (req.Headers.Authorization?.Parameter != active) return new(HttpStatusCode.Unauthorized);
            if (path == "claim") return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(lease with { AttemptId = attemptId }) };
            if (path.EndsWith("/heartbeat"))
            {
                Assert.StartsWith("jobs:work", active);
                if (expired++ == 0) { active = null; return new(HttpStatusCode.Unauthorized); }
                return new(HttpStatusCode.NoContent);
            }
            if (path == "runs")
            {
                Assert.StartsWith("runs:write", active);
                sent.Add(await req.Content!.ReadAsByteArrayAsync(ct));
                if (loseReply) { loseReply = false; throw new HttpRequestException(); }
                return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(new { runId }) };
            }
            Assert.Equal("jobs/J/attempts/" + attemptId + "/complete", path);
            Assert.StartsWith("jobs:work", active);
            var body = await req.Content!.ReadAsStringAsync(ct);
            completions.Add(body);
            return new(disposition == "mismatch" && body.Contains(runId) ? HttpStatusCode.Conflict : HttpStatusCode.NoContent);
        })) { BaseAddress = root };
        HeadlessRunner Restart() => new(client, () => "registration", state, new Dictionary<string, string[]> { ["local"] = ["observe-run"] },
            (_, _) => throw new InvalidOperationException("game ran twice"), target);
        await Assert.ThrowsAsync<HttpRequestException>(() => Restart().PollAsync(default));
        Assert.Empty(completions);
        if (disposition == "lost") attemptId = "B";
        await Restart().PollAsync(default);
        Assert.All(sent, bytes => Assert.Equal(payload, bytes));
        if (disposition == "lost")
        {
            Assert.Single(sent);
            Assert.Contains("AlreadyClaimed", Assert.Single(completions));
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

    [Fact]
    public async Task ClaimedPipelineReportsTheExitOfItsLocalProfile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Path.Combine(state, "pipeline.json");
        File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { mode = "build-test",
            source = new { repository = "invalid", trustedRef = "refs/heads/main", sha = new string('a', 40), root = state },
            buildConfig = Path.Combine(state, "never-started"), product = "game.exe", run = new[] { "observe-run" } }));
        string? completion = null;
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/claim") return Claim();
            if (request.RequestUri.AbsolutePath.EndsWith("/complete")) completion = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return new(HttpStatusCode.NoContent);
        })) { BaseAddress = new Uri("https://cloud.test/") };
        using var output = new StringWriter();
        var runner = new HeadlessRunner(client, () => "marker", state, new Dictionary<string, string[]> {
            ["local"] = ["pipeline", "--config", file, "--json"] },
            (argv, ct) => CliApplication.ExecuteAsync(argv, output, ct));
        await runner.PollAsync(default);
        Assert.Contains("PipelineSourceFailed", output.ToString());
        Assert.Contains("CliExit2", completion);
    }
    [Fact]
    public async Task OversizedReplyStopsListener()
    {
        using var client = Client(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[8193]) });
        client.MaxResponseContentBufferSize = 8192;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));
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
        using var client = Client(path =>
        {
            if (path == "/claim")
            {
                if (++claims == 1) throw new HttpRequestException();
                return Claim();
            }
            if (path.EndsWith("/complete"))
            {
                if (++completions == 1) throw new HttpRequestException();
                stop.Cancel();
            }
            return new(HttpStatusCode.NoContent);
        });
        var runner = Runner(client, (args, ct) =>
        {
            Assert.Equal(new[] { "observe-run" }, args);
            runs++;
            return Task.FromResult(0);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ListenAsync(stop.Token, TimeSpan.FromMilliseconds(1)));
        Assert.Equal(3, claims);
        Assert.Equal(2, completions);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task RevocationCancelsAndJoinsExecution()
    {
        int beats = 0;
        bool cleaned = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new HttpClient(new Handler(async (request, ct) =>
        {
            Assert.Equal("Bearer marker", request.Headers.Authorization?.ToString());
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/claim") return Claim();
            Assert.EndsWith("/heartbeat", path);
            if (++beats <= 2) return new(HttpStatusCode.NoContent);
            // This case exercises revocation of an active job, even if its worker was slow to start.
            await started.Task.WaitAsync(ct);
            return new(HttpStatusCode.Conflict);
        })) { BaseAddress = new Uri("https://cloud.test/") };
        var runner = Runner(client, async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { cleaned = true; }
            return 0;
        });
        await runner.PollAsync(timeout.Token, TimeSpan.Zero).WaitAsync(timeout.Token);
        Assert.True(cleaned);
        Assert.Equal(3, beats);
    }

    [Fact]
    public async Task RevokedAfterDiskReservationNeverStarts()
    {
        int beats = 0;
        using var client = Client(path =>
        {
            if (path == "/claim") return Claim();
            return new(++beats == 1 ? HttpStatusCode.NoContent : HttpStatusCode.Conflict);
        });
        var runs = 0;
        await Runner(client, (_, _) => Task.FromResult(++runs)).PollAsync(default);
        Assert.Equal(0, runs);
    }

    [Fact]
    public async Task ReceiptSurvivesProfileRemovalAndRefusesChangedIdentity()
    {
        var profile = "local";
        var outcomes = new List<string>();
        using var client = new HttpClient(new Handler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/claim") return Claim(profile: profile);
            if (request.RequestUri.AbsolutePath.EndsWith("/complete"))
            {
                var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                outcomes.Add(System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("outcome").GetString()!);
            }
            return new(HttpStatusCode.NoContent);
        })) { BaseAddress = new Uri("https://cloud.test/") };
        await Runner(client, (_, _) => Task.FromResult(0)).PollAsync(default);
        var restarted = new HeadlessRunner(client, () => "marker", state,
            new Dictionary<string, string[]> { ["other"] = ["click-run"] }, (_, _) => throw new InvalidOperationException());
        await restarted.PollAsync(default);
        profile = "other";
        await restarted.PollAsync(default);
        Assert.Equal(new[] { "CliExit0", "CliExit0", "ProfileRejected" }, outcomes);
    }

    [Theory]
    [InlineData(",\"tls\":false")]
    [InlineData(",\"command\":[\"build\",\"--config\",\"remote.json\"]")]
    public async Task OverridesAndUnknownProfilesNeverDispatch(string extra)
    {
        using var malformed = Client(_ => Claim(extra));
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
            Runner(malformed, (_, _) => throw new InvalidOperationException()).PollAsync(default));
        int completions = 0;
        using var unknown = Client(path =>
        {
            if (path == "/claim") return Claim(profile: "other");
            if (path.EndsWith("/complete")) completions++;
            return new(HttpStatusCode.NoContent);
        });
        await Runner(unknown, (_, _) => throw new InvalidOperationException()).PollAsync(default);
        Assert.Equal(1, completions);
    }
}
