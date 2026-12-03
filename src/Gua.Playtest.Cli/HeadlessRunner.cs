using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Gua.Playtest.Cli;

internal sealed class HeadlessRunner(HttpClient client, Func<string> credential, string state,
    IReadOnlyDictionary<string, string[]> profiles, Func<string[], CancellationToken, Task<int>> execute,
    string? registration = null)
{
    internal sealed record GitHubSource(string Repository, string Ref, string CommitSha);
    internal sealed record Lease(string JobId, string AttemptId, string ProfileId, string? Trigger = null, GitHubSource? Source = null);
    static bool SupportsGitHub(string[] argv) => argv is
        ["pipeline", "--config", _, "--profile-policy", _, "--pipeline-sha256", _, "--upload", "--github-source"];
    internal sealed record Upload(CloudDeliveryPolicy Policy, string PolicyPath, string RunId, byte[] Payload, string Sha256)
    {
        internal static Upload Create(CloudDeliveryPolicy policy, string file, string id, byte[] payload) =>
            new(policy, file, id, payload, Convert.ToHexString(SHA256.HashData(payload)));
    }
    sealed record Receipt(string ProfileId, string Outcome, Upload? Upload = null, Lease? Assignment = null, string? AcceptedRunId = null);
    internal sealed class Attempt(string target, string runner, GitHubSource? source = null)
    {
        internal GitHubSource? Source { get; } = source;
        internal Upload? Pending { get; set; }
        internal bool Matches(CloudDeliveryPolicy policy) => policy.Enabled && runner == policy.RunnerId
            && CloudCredentialCommand.TryTarget(policy.Origin, policy.Project, out var candidate) && target == candidate;
    }
    string? jobToken;
    string? runnerId;
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    internal const int MaxAdvertisedProfiles = 32;
    internal static bool Id(string? id) => id is { Length: > 0 and <= 128 }
        && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\z");

    internal static async Task<Dictionary<string, string[]>> ReadProfilesAsync(string file, CancellationToken ct)
    {
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length > CliApplication.MaxDocumentBytes) throw new InvalidDataException();
        var profiles = await JsonSerializer.DeserializeAsync<Dictionary<string, string[]>>(input, Json, ct);
        if (profiles is null || profiles.Count is 0 or > MaxAdvertisedProfiles || profiles.Any(p => !Id(p.Key)
            || p.Value is not [("pipeline" or "build" or "source-prepare" or "observe-run" or "click-run" or "fixed-click-run" or "scripted-explore-run" or "replay-run"), ..]
            || p.Value.Any(a => a is null))) throw new InvalidDataException();
        return profiles;
    }

    internal static async Task<int> CommandAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken ct)
    {
        Task<int> Result(int exit, string code) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);
        if (args is ["headless"]) return await Result(0, "CloudDisabled");
        if (args is not ["headless", "--connect", "--origin", var origin, "--project", var project,
                "--profiles", var file, "--state", var directory]
            || !CloudCredentialCommand.TryTarget(origin, project, out var target))
            return await Result(2, "HeadlessArgumentsInvalid");
        if (!OperatingSystem.IsWindows()) return await Result(2, "CloudCredentialStoreUnavailable");

        try
        {
            Dictionary<string, string[]> profiles;
            try { profiles = await ReadProfilesAsync(file, ct); }
            catch (InvalidDataException) { return await Result(2, "InvalidProfiles"); }

            var scoped = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(directory), target.Split('/')[^1])).FullName;
            using var owner = new FileStream(Path.Combine(scoped, "owner.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri(origin.TrimEnd('/') + "/api/v1/projects/" + project + "/runner/"),
                Timeout = TimeSpan.FromSeconds(5),
                MaxResponseContentBufferSize = 8192
            };
            var runner = new HeadlessRunner(client, () => CloudCredentialCommand.ReadToken(target), scoped, profiles,
                (argv, token) => CliApplication.ExecuteAsync(argv, TextWriter.Null, TextWriter.Null, token), target);
            await runner.ListenAsync(ct);
            return await Result(0, "HeadlessStopped");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return await Result(4, "HeadlessInterrupted"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or HttpRequestException or ArgumentException or NotSupportedException or KeyNotFoundException or InvalidOperationException)
        { return await Result(2, "HeadlessUnavailable"); }
    }

    internal async Task ListenAsync(CancellationToken ct, TimeSpan? pause = null)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { await PollAsync(ct); }
            catch (HttpRequestException e) when ((e.StatusCode is null && e.HttpRequestError != HttpRequestError.ConfigurationLimitExceeded) || e.StatusCode == HttpStatusCode.TooManyRequests
                || (int?)e.StatusCode >= 500) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(pause ?? TimeSpan.FromSeconds(2), ct);
        }
    }

    async Task<HttpResponseMessage> PostAsync(string path, object body, CancellationToken ct)
    {
        async Task<HttpResponseMessage> Send(string access)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            return await client.SendAsync(request, ct);
        }
        if (registration is null) return await Send(credential());
        using var owner = await CloudRegistration.LockAsync(registration, ct);
        if (jobToken is not null)
        {
            var response = await Send(jobToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized) return response;
            response.Dispose();
            jobToken = null;
        }
        var grant = await CloudRegistration.ExchangeAsync(client, client.BaseAddress!, "jobs:work", credential, ct);
        if (runnerId is not null && runnerId != grant.Runner) throw new InvalidDataException();
        runnerId = grant.Runner;
        jobToken = grant.Access;
        return await Send(jobToken);
    }

    internal async Task PollAsync(CancellationToken ct, TimeSpan? interval = null)
    {
        // Cloud persists each claim as the runner's complete profile advertisement.
        object capabilities = registration is not null && profiles.Values.Any(SupportsGitHub)
            ? new { profileIds = profiles.Keys, supportsGitHubSource = true } : new { profileIds = profiles.Keys };
        using var claim = await PostAsync("claim", capabilities, ct);
        if (claim.StatusCode == HttpStatusCode.NoContent) return;
        claim.EnsureSuccessStatusCode();
        if (claim.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
        var lease = JsonSerializer.Deserialize<Lease>(await claim.Content.ReadAsByteArrayAsync(ct), Json);
        if (lease is null || !Id(lease.JobId) || !Id(lease.AttemptId) || !Id(lease.ProfileId)) throw new InvalidDataException();
        var path = "jobs/" + lease.JobId + "/attempts/" + lease.AttemptId + "/";
        using var attemptWindow = registration is null ? null : await CloudRegistration.LockAsync(registration, ct, ".attempt");
        if (!await ActiveAsync(path, ct)) return;
        // Hash case-sensitive Cloud IDs for Windows filenames.
        static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(id)));
        var marker = Path.Combine(state, Key(lease.JobId));
        var receipt = marker + "." + Key(lease.AttemptId) + ".done";
        string outcome;
        Upload? upload = null;
        string? accepted = null;
        if (File.Exists(receipt))
        {
            using var input = File.OpenRead(receipt);
            if (input.Length > 65536) throw new InvalidDataException();
            var saved = JsonSerializer.Deserialize<Receipt>(input, Json) ?? throw new InvalidDataException();
            if (saved.Assignment is null && (lease.Source is not null || lease.Trigger is not null)
                || saved.ProfileId != lease.ProfileId || saved.Assignment is not null && saved.Assignment != lease)
                outcome = "ProfileRejected";
            else
            {
                outcome = saved.Outcome;
                upload = saved.Upload;
                accepted = saved.AcceptedRunId;
            }
        }
        else
        {
            if (!profiles.TryGetValue(lease.ProfileId, out var argv)
                || (lease.Trigger, lease.Source) switch
                {
                    (null, null) => false,
                    ("automatic", not null) => registration is null || !SupportsGitHub(argv),
                    _ => true
                }) outcome = "ProfileRejected";
            else if (File.Exists(marker)) outcome = "AlreadyClaimed";
            else
            {
                using (var reserved = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    reserved.Flush(true);
                var attempt = registration is null ? null : new Attempt(registration, runnerId!, lease.Source);
                var result = await RunAsync(path, SupportsGitHub(argv) ? argv[..^1] : argv, attempt, interval ?? TimeSpan.FromSeconds(5), ct);
                if (result is null) return;
                outcome = result;
                upload = attempt?.Pending;
            }
            SaveReceipt(receipt, new(lease.ProfileId, outcome, upload, lease), false);
        }
        if (upload is not null)
        {
            if (registration is null || !new Attempt(registration, runnerId!).Matches(upload.Policy)
                || upload.Payload is not { Length: > 0 and <= 16384 } || !Guid.TryParseExact(upload.RunId, "N", out _)
                || Convert.ToHexString(SHA256.HashData(upload.Payload)) != upload.Sha256)
                throw new InvalidDataException();
            if (!await ActiveAsync(path, ct)) return;
            // Claim returns the live attempt after restart. Resending identical bytes is idempotent.
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(18));
                await CloudDelivery.SendAsync(upload.Policy, upload.PolicyPath, client, credential, upload.RunId, upload.Payload, deadline.Token);
                accepted = upload.RunId;
            }
            catch (HttpRequestException error) when (error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
            {
                if (outcome == "CliExit0") outcome = "CliExit12";
            }
            SaveReceipt(receipt, new(lease.ProfileId, outcome, null, lease, accepted), true);
        }
        object completion = accepted is null ? new { outcome } : new { outcome, runId = accepted };
        using var completed = await PostAsync(path + "complete", completion, ct);
        if (completed.StatusCode == HttpStatusCode.Conflict)
        {
            // A live lease with rejected Run correlation must never fall back to an unlinked success.
            if (accepted is not null && await ActiveAsync(path, ct))
            {
                if (outcome == "CliExit0") outcome = "CliExit12";
                SaveReceipt(receipt, new(lease.ProfileId, outcome, null, lease), true);
                using var rejected = await PostAsync(path + "complete", new { outcome }, ct);
                rejected.EnsureSuccessStatusCode();
            }
            return;
        }
        completed.EnsureSuccessStatusCode();
        if (completed.StatusCode != HttpStatusCode.NoContent) throw new InvalidDataException();
    }

    static void SaveReceipt(string receipt, Receipt result, bool replace)
    {
        var temporary = receipt + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var durable = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                durable.Write(JsonSerializer.SerializeToUtf8Bytes(result, Json));
                durable.Flush(true);
            }
            File.Move(temporary, receipt, overwrite: replace);
        }
        finally { File.Delete(temporary); }
    }

    async Task<bool> ActiveAsync(string path, CancellationToken ct)
    {
        using var response = await PostAsync(path + "heartbeat", new { }, ct);
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.NoContent) throw new InvalidDataException();
        return true;
    }

    async Task<string?> RunAsync(string path, string[] argv, Attempt? attempt, TimeSpan interval, CancellationToken ct)
    {
        using var running = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // Reconfirm after durable reservation. Measure the lease from before sending the request.
        var renewed = System.Diagnostics.Stopwatch.StartNew();
        var budget = TimeSpan.FromSeconds(20);
        running.CancelAfter(budget);
        if (!await ActiveAsync(path, running.Token)) return null;
        var execution = Task.Run(() =>
        {
            running.Token.ThrowIfCancellationRequested();
            if (renewed.Elapsed >= budget) throw new OperationCanceledException();
            if (attempt is not null && argv[0] == "pipeline" && argv.Count(arg => arg == "--json") <= 1)
                return PipelineCommand.ExecuteAsync(argv.Where(arg => arg != "--json").ToArray(), TextWriter.Null,
                    TextWriter.Null, true, running.Token, attempt);
            return execute(argv, running.Token);
        }, running.Token);
        try
        {
            while (!execution.IsCompleted)
            {
                if (await Task.WhenAny(execution, Task.Delay(interval, running.Token)) == execution) break;
                var renewal = System.Diagnostics.Stopwatch.StartNew();
                if (!await ActiveAsync(path, running.Token)) return null;
                var remaining = budget - renewal.Elapsed;
                if (running.IsCancellationRequested || remaining <= TimeSpan.Zero) return null;
                running.CancelAfter(remaining);
            }
            var exit = await execution;
            running.Token.ThrowIfCancellationRequested();
            return "CliExit" + exit.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            await running.CancelAsync();
            try { await execution; }
            catch (OperationCanceledException) when (running.IsCancellationRequested) { }
        }
    }
}
