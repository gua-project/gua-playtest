using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution.Cloud;

namespace Gua.Playtest.Cli;

// QA persists the JobResult after the adapter returns. Bridge a crash *inside* the adapter,
// after Playtest has settled its Run but before the Cloud acknowledgement is durable.
// No QA receipt is read or modified. A single poll is active per registration.
internal sealed class AttemptDelivery(RunnerCloudClient jobs, RunnerCloudClient submissions, RunnerEndpoint endpoint,
    string runnerId, string state)
{
    private sealed record Pending(JobAttempt Job, HeadlessRunner.AttemptUpload Upload, int Exit, string Digest, bool Accepted);
    private readonly string file = Path.Combine(state, jobs.RegistrationKey, "playtest-upload.json");

    internal async Task<JobResult> SubmitAsync(JobAttempt job, HeadlessRunner.AttemptUpload upload, int exit, CancellationToken token)
    {
        // Baseline pins belong to QA's assignment receipt, never to the Playtest result.
        var execution = job with { Assignment = job.Assignment with { BaselineBranch = null, Baselines = null } };
        var pending = new Pending(execution, upload, exit, Digest(execution, upload, exit, false), false);
        Save(pending, false);
        return await SendAsync(pending, recovering: false, token);
    }

    private static string Digest(JobAttempt job, HeadlessRunner.AttemptUpload upload, int exit, bool accepted) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { job, upload, exit, accepted }, CloudDeliveryPolicy.Json)));

    private async Task<JobResult> SendAsync(Pending pending, bool recovering, CancellationToken token)
    {
        var (job, upload, exit, digest, accepted) = pending;
        if (job is not { Assignment: { } assignment } || !HeadlessRunner.Id(assignment.JobId)
            || !HeadlessRunner.Id(assignment.AttemptId) || !HeadlessRunner.Id(assignment.ProfileId)
            || !Guid.TryParseExact(job.RunId, "N", out _) || exit is < 0 or > 99
            || upload is not { Policy: { } policy, Payload.Length: > 0 and <= 16384 }
            || !policy.Valid() || !new HeadlessRunner.Attempt(endpoint.CredentialTarget, runnerId, job).Matches(policy)
            || Digest(job, upload, exit, accepted) != digest)
            throw new InvalidDataException();

        using var summary = JsonDocument.Parse(upload.Payload, new() { AllowDuplicateProperties = false });
        CloudDelivery.CheckSummary(summary.RootElement, policy, job.RunId, job, exit);
        await jobs.HeartbeatAsync(assignment.JobId, assignment.AttemptId, token);
        if (!accepted)
        {
            try
            {
                var queue = new QaSubmission(policy, upload.PolicyPath, submissions,
                    Path.Combine(state, jobs.RegistrationKey, "attempt-runs"), job.RunId, upload.Source,
                    Convert.ToHexStringLower(SHA256.HashData(upload.Payload)), job, exit);
                await queue.PrepareAsync(summary.RootElement, recovering, token);
                await queue.SendAsync(token);
            }
            catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
            {
                return new(exit == 0 ? 12 : exit);
            }
            Save(pending with { Accepted = true, Digest = Digest(job, upload, exit, true) }, true);
        }
        return new(exit, job.RunId);
    }

    internal async Task<bool> TryRecoverAsync(CancellationToken token)
    {
        if (!File.Exists(file)) return false;
        Pending pending;
        using (var input = File.OpenRead(file))
        {
            if (input.Length > 65536) throw new InvalidDataException();
            pending = await JsonSerializer.DeserializeAsync<Pending>(input, CloudDeliveryPolicy.Json, token)
                ?? throw new InvalidDataException();
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            var result = await SendAsync(pending, recovering: true, deadline.Token);
            var assignment = pending.Job.Assignment;
            string outcome = "CliExit" + result.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var body = result.RegisteredRunId == null ? JsonSerializer.SerializeToElement(new { outcome })
                : JsonSerializer.SerializeToElement(new { outcome, runId = result.RegisteredRunId });
            try { await jobs.CompleteAsync(assignment.JobId, assignment.AttemptId, body, deadline.Token); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict && result.RegisteredRunId != null)
            {
                await jobs.HeartbeatAsync(assignment.JobId, assignment.AttemptId, deadline.Token);
                if (result.ExitCode == 0) outcome = "CliExit12";
                await jobs.CompleteAsync(assignment.JobId, assignment.AttemptId,
                    JsonSerializer.SerializeToElement(new { outcome }), deadline.Token);
            }
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Conflict) { /* expired attempt */ }
        File.Delete(file);
        return true;
    }

    private void Save(Pending value, bool replace)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, CloudDeliveryPolicy.Json);
                stream.Flush(true);
            }
            File.Move(temporary, file, replace);
        }
        finally { File.Delete(temporary); }
    }
}
