using System.Net;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Cloud.Client;
using Gua.Execution.Cloud;

namespace Gua.Playtest.Cli;

internal sealed class HeadlessRunner(RunnerCloudClient jobs, RunnerCloudClient submissions,
    RunnerEndpoint endpoint, string runnerId, string state, IReadOnlyDictionary<string, string[]> profiles,
    Func<string[], string, CancellationToken, Task<int>> execute)
{
    internal sealed class Attempt(string target, string runner, JobAttempt job)
    {
        internal string RunId => job.RunId;
        internal AssignedSource? Source => job.Assignment.Source;
        internal AttemptUpload? Pending { get; set; }
        internal bool Matches(CloudDeliveryPolicy policy) => policy.Enabled && runner == policy.RunnerId
            && CloudCredentialCommand.TryEndpoint(policy.Origin, policy.Project, out var candidate)
            && target == candidate.CredentialTarget;
    }

    internal sealed record AttemptUpload(CloudDeliveryPolicy Policy, string PolicyPath, byte[] Payload,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] QaRunSource? Source = null);
    private readonly AttemptDelivery delivery = new(jobs, submissions, endpoint, runnerId, state);
    private readonly string target = endpoint.CredentialTarget;

    private sealed class Profile(HeadlessRunner owner, string project, string id, string[] args,
        CancellationTokenSource poll) : ICloudJobProfile
    {
        public string Project => project;
        public string Id => id;
        public bool SupportsGitHubSource => args is
            ["pipeline", "--config", _, "--profile-policy", _, "--pipeline-sha256", _, "--upload", "--github-source"];

        public Func<JobAttempt, CancellationToken, Task<JobResult>>? Prepare(JobAssignment assignment)
        {
            // Current Cloud includes baseline metadata on label jobs. Playtest does not
            // request baseline permissions or use these hints to select a source or action.
            if ((assignment.Trigger, assignment.Source) switch
                {
                    (null, null) => assignment.BaselineBranch != null || assignment.Baselines != null,
                    ("automatic", not null) => !SupportsGitHubSource,
                    _ => true
                }) return null;

            // A pre-migration job may have acquired resources without returning a result.
            // Do not replay it under a different receipt format.
            if (owner.HasLegacyReservation(assignment.JobId)) return null;
            // QA permits a fresh Attempt for visual comparisons with pinned baselines.
            // A label job can carry those pins even for a Playtest pipeline. It must
            // never grant another game launch. QA handles same-attempt receipt replay
            // before calling Prepare.
            if (assignment.BaselineBranch != null && !owner.ReserveNonVisualJob(assignment.JobId)) return null;
            var argv = SupportsGitHubSource ? args[..^1] : args;
            return (attempt, token) => owner.ExecuteAsync(argv, attempt, poll, token);
        }
    }

    private static string JobKey(string jobId) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(jobId)));

    private bool HasLegacyReservation(string jobId) => File.Exists(Path.Combine(state, JobKey(jobId)));

    private bool ReserveNonVisualJob(string jobId)
    {
        var marker = Path.Combine(state, jobs.RegistrationKey, JobKey(jobId) + ".playtest");
        try { using var reservation = File.Open(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(marker)) { return false; }
        return true;
    }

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
            || !CloudCredentialCommand.TryEndpoint(origin, project, out var endpoint))
            return await Result(2, "HeadlessArgumentsInvalid");
        if (!OperatingSystem.IsWindows()) return await Result(2, "CloudCredentialStoreUnavailable");

        try
        {
            Dictionary<string, string[]> profiles;
            try { profiles = await ReadProfilesAsync(file, ct); }
            catch (InvalidDataException) { return await Result(2, "InvalidProfiles"); }

            var scoped = Directory.CreateDirectory(Path.Combine(Path.GetFullPath(directory), endpoint.CredentialTarget.Split('/')[^1])).FullName;
            using var owner = new FileStream(Path.Combine(scoped, "owner.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            using var identity = new RunnerCloudClient(endpoint);
            var self = await IdentifyAsync(identity, ct);
            using var jobs = new RunnerCloudClient(endpoint, self.Id, RunnerPermissions.WorkJobs);
            using var submissions = new RunnerCloudClient(endpoint, self.Id, RunnerPermissions.SubmitRuns);
            var runner = new HeadlessRunner(jobs, submissions, endpoint, self.Id, scoped, profiles,
                CliApplication.ExecuteForAttemptAsync);
            await runner.ListenAsync(ct);
            return await Result(0, "HeadlessStopped");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return await Result(4, "HeadlessInterrupted"); }
        catch (Exception ex) when (CloudOutbox.DeliveryError(ex) || ex is OperationCanceledException)
        { return await Result(2, "HeadlessUnavailable"); }
    }

    private static bool Transient(HttpRequestException error) =>
        error.StatusCode is null && error.HttpRequestError != HttpRequestError.ConfigurationLimitExceeded
        || error.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout || (int?)error.StatusCode >= 500;

    internal static async Task<RunnerIdentity> IdentifyAsync(RunnerCloudClient client, CancellationToken ct, TimeSpan? pause = null)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await client.GetSelfAsync(ct); }
            catch (HttpRequestException error) when (Transient(error)) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(pause ?? TimeSpan.FromSeconds(2), ct);
        }
    }

    internal async Task ListenAsync(CancellationToken ct, TimeSpan? pause = null)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { await PollAsync(ct); }
            catch (HttpRequestException e) when (Transient(e)) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            await Task.Delay(pause ?? TimeSpan.FromSeconds(2), ct);
        }
    }

    // CloudJobWorker owns claim, durable execution receipts, lease renewal, cancellation and completion.
    // Only the interval between the Playtest summary and the QA result needs separate recovery.
    private ExceptionDispatchInfo? interrupted;
    internal async Task PollAsync(CancellationToken ct)
    {
        // Wait for any standalone exchange *before* QA starts a lease. Hold the
        // registration through the first heartbeat, execution and completion,
        // even on receipt replay where the worker never calls ExecuteAsync.
        using var window = await CloudRegistration.LockAsync(target, ct, ".attempt");
        if (await delivery.TryRecoverAsync(ct)) return;
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var worker = new CloudJobWorker(jobs, state,
            profiles.Select(p => new Profile(this, jobs.Project, p.Key, p.Value, poll)));
        interrupted = null;
        try { await worker.PollAsync(poll.Token); }
        catch (OperationCanceledException) when (interrupted != null) { }
        if (interrupted?.SourceException is HttpRequestException { StatusCode: HttpStatusCode.Conflict }) return;
        interrupted?.Throw();
        // PollAsync also returns normally after an internal HTTP timeout. Keep an
        // accepted upload until recovery confirms completion or loss of its lease.
    }

    private async Task<JobResult> ExecuteAsync(string[] argv, JobAttempt job, CancellationTokenSource poll, CancellationToken token)
    {
        try
        {
            // Recheck after the create-only QA reservation.
            await jobs.HeartbeatAsync(job.Assignment.JobId, job.Assignment.AttemptId, token);
            token.ThrowIfCancellationRequested();
            if (argv[0] != "pipeline" || argv.Count(arg => arg == "--json") > 1)
                return new(await execute(argv, job.RunId, token));

            var attempt = new Attempt(target, runnerId, job);
            var exit = await PipelineCommand.ExecuteAsync(argv.Where(arg => arg != "--json").ToArray(),
                TextWriter.Null, TextWriter.Null, true, token, attempt);
            if (attempt.Pending is not { } upload) return new(exit);
            return await delivery.SubmitAsync(job, upload, exit, token);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            (CloudOutbox.DeliveryError(error) || error is OperationCanceledException))
        {
            // Prevent the generic adapter-fault fallback from completing a recoverable upload as CliExit1.
            interrupted = ExceptionDispatchInfo.Capture(error);
            await poll.CancelAsync();
            throw new OperationCanceledException(poll.Token);
        }
    }
}
