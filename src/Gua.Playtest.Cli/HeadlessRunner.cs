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
    IReadOnlyDictionary<string, string[]> profiles, Func<string[], CancellationToken, Task<int>> execute)
{
    internal sealed record Lease(string JobId, string AttemptId, string ProfileId);
    sealed record Receipt(string ProfileId, string Outcome);
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true
    };

    static bool Id(string? id) => id is { Length: > 0 and <= 128 }
        && Regex.IsMatch(id, @"\A[A-Za-z0-9_-]+\z");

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
            using var input = File.OpenRead(file);
            if (input.Length > CliApplication.MaxDocumentBytes) return await Result(2, "InvalidProfiles");
            var profiles = await JsonSerializer.DeserializeAsync<Dictionary<string, string[]>>(input, Json, ct);
            if (profiles is null || profiles.Count == 0 || profiles.Any(p => !Id(p.Key)
                || p.Value is not [("pipeline" or "build" or "source-prepare" or "observe-run" or "click-run" or "fixed-click-run" or "scripted-explore-run" or "replay-run"), ..]
                || p.Value.Any(a => a is null))) return await Result(2, "InvalidProfiles");

            var scoped = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(directory), target.Split('/')[^1])).FullName;
            using var owner = new FileStream(Path.Combine(scoped, "owner.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                BaseAddress = new Uri(origin.TrimEnd('/') + "/api/v1/projects/" + project + "/runner/"),
                Timeout = TimeSpan.FromSeconds(5),
                MaxResponseContentBufferSize = 8192
            };
            var runner = new HeadlessRunner(client, () => CloudCredentialCommand.ReadToken(target), scoped, profiles,
                (argv, token) => CliApplication.ExecuteAsync(argv, TextWriter.Null, TextWriter.Null, token));
            await runner.ListenAsync(ct);
            return await Result(0, "HeadlessStopped");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return await Result(4, "HeadlessInterrupted"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or JsonException or HttpRequestException or ArgumentException or NotSupportedException)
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
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential());
        return await client.SendAsync(request, ct);
    }

    internal async Task PollAsync(CancellationToken ct, TimeSpan? interval = null)
    {
        using var claim = await PostAsync("claim", new { profileIds = profiles.Keys }, ct);
        if (claim.StatusCode == HttpStatusCode.NoContent) return;
        claim.EnsureSuccessStatusCode();
        if (claim.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
        var lease = JsonSerializer.Deserialize<Lease>(await claim.Content.ReadAsByteArrayAsync(ct), Json);
        if (lease is null || !Id(lease.JobId) || !Id(lease.AttemptId) || !Id(lease.ProfileId)) throw new InvalidDataException();
        var path = "jobs/" + lease.JobId + "/attempts/" + lease.AttemptId + "/";
        if (!await ActiveAsync(path, ct)) return;
        // Hash case-sensitive Cloud IDs for Windows filenames.
        static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(id)));
        var marker = Path.Combine(state, Key(lease.JobId));
        var receipt = marker + "." + Key(lease.AttemptId) + ".done";
        string outcome;
        if (File.Exists(receipt))
        {
            var saved = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(receipt), Json) ?? throw new InvalidDataException();
            outcome = saved.ProfileId == lease.ProfileId ? saved.Outcome : "ProfileRejected";
        }
        else
        {
            if (!profiles.TryGetValue(lease.ProfileId, out var argv)) outcome = "ProfileRejected";
            else if (File.Exists(marker)) outcome = "AlreadyClaimed";
            else
            {
                using (var reserved = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    reserved.Flush(true);
                var result = await RunAsync(path, argv, interval ?? TimeSpan.FromSeconds(5), ct);
                if (result is null) return;
                outcome = result;
            }
            var temporary = receipt + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var durable = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                durable.Write(JsonSerializer.SerializeToUtf8Bytes(new Receipt(lease.ProfileId, outcome), Json));
                durable.Flush(true);
            }
            File.Move(temporary, receipt);
        }
        using var completed = await PostAsync(path + "complete", new { outcome }, ct);
        if (completed.StatusCode != HttpStatusCode.Conflict) completed.EnsureSuccessStatusCode();
    }

    async Task<bool> ActiveAsync(string path, CancellationToken ct)
    {
        using var response = await PostAsync(path + "heartbeat", new { }, ct);
        if (response.StatusCode == HttpStatusCode.Conflict) return false;
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.NoContent) throw new InvalidDataException();
        return true;
    }

    async Task<string?> RunAsync(string path, string[] argv, TimeSpan interval, CancellationToken ct)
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
