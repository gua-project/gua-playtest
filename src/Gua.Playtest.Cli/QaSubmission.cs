using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Execution.Cloud;
using Gua.Playtest.Runner.Artifacts;
using Gua.Reporting;
using Gua.Reporting.Cloud;
using QaReport = Gua.Reporting.LocalReport;

namespace Gua.Playtest.Cli;

// This private pointer lets QA update transfer.json in the Run that was actually executed.
// An old .pending file has no pointer. It must never choose a local directory from its body.
internal sealed record QaRunSource(string Directory, string ManifestSha256)
{
    internal static QaRunSource From(JsonElement run)
    {
        var details = run.GetProperty("details");
        var receipt = details.GetProperty("qaReport").Deserialize<QaRunReport>(CloudDeliveryPolicy.Json);
        if (receipt is not { State: "Saved", ManifestSha256.Length: 64 }) throw new InvalidDataException();
        return new(details.GetProperty("artifactDirectory").GetString()!, receipt.ManifestSha256);
    }

    internal string Verify(string id, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(Directory) || Path.GetFileName(Directory) != id ||
            ManifestSha256 is not { Length: 64 }) throw new InvalidDataException();
        var path = ArtifactPathAuthority.LocalStorageRoot(Directory);
        QaRunReport.Verify(path, id, ManifestSha256, token);
        return Path.GetDirectoryName(path)!;
    }
}

// QA owns the immutable body, registration check, per-Run lock, acknowledgement and transfer state.
// Attempt recovery selects its own queue under the job lease. cloud-flush cannot enumerate that queue.
internal sealed class QaSubmission(CloudDeliveryPolicy policy, string policyPath, RunnerCloudClient client,
    string state, string id, QaRunSource? source, string bodyHash, JobAttempt? job = null, int? exit = null)
{
    internal string PolicyKey => QaRunReport.Hash(JsonSerializer.SerializeToUtf8Bytes(new
    {
        scope = Path.GetFileName(policy.DirectoryPath), client.RegistrationKey, id, source, bodyHash, jobId = job?.Assignment.JobId,
        attemptId = job?.Assignment.AttemptId
    }));

    private QaDestination Destination(QaRunSource run) => new(1, id, run.ManifestSha256,
        policy.OrganizationId == null ? null : policy.Origin, policy.OrganizationId, policy.Project);

    // QA 1.0.1 reads queue files into memory. The v1 payload is at most 16 KiB.
    private const int EntryLimit = 64 * 1024;
    internal static IEnumerable<string> Pending(string directory, string registration, CancellationToken token)
    {
        var queue = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(directory, "summary-outbox"));
        if (Directory.Exists(queue))
            foreach (var path in Directory.EnumerateFiles(queue, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                QaRunReport.CheckFile(queue, Path.GetFileName(path), EntryLimit);
            }
        return new RunOutbox(directory).PendingSummaryIds(registration);
    }

    internal static JsonElement Parse(byte[] payload)
    {
        if (payload.Length is 0 or > 16384) throw new InvalidDataException();
        using var document = JsonDocument.Parse(payload, new() { AllowDuplicateProperties = false });
        return document.RootElement.Clone();
    }

    private string Runs(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (client.Project != policy.Project || !policy.Enabled) throw new InvalidDataException();
        ArtifactPathAuthority.LocalStorageRoot(Path.Combine(state, "summary-outbox"));
        return source?.Verify(id, token) ?? ArtifactPathAuthority.LocalStorageRoot(Path.Combine(state, "runs"));
    }

    internal async Task<bool> PrepareAsync(JsonElement body, bool resume, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CloudDelivery.CheckSummary(body, policy, id, job, exit);
        var runs = Runs(token);
        var report = new QaReport(runs, id);
        if (source is null)
        {
            // Old queues retained only the public summary. The sentinel values mean unknown.
            // Do not manufacture Run documents, times, a product hash or a device identity.
            var envelope = new ReportEnvelope(id, "playtest", new("summary-only", Guid.Empty, policy.DeviceOs, ""),
                body.GetProperty("commitSha").GetString(), DateTimeOffset.MinValue, DateTimeOffset.MinValue,
                body.GetProperty("result").GetProperty("status").GetString()!, body.GetProperty("cli").GetProperty("exitCode").GetInt32(), []);
            if (!File.Exists(Path.Combine(report.DirectoryPath, "envelope.json")))
                await report.SaveAsync(envelope, token);
        }
        else Destination(source).Save(report.DirectoryPath);
        var queue = new RunOutbox(state, runs);
        try { queue.PrepareSummary(body, client.RegistrationKey, PolicyKey); }
        catch (IOException e) when (resume && (e.HResult & 0xffff) is 17 or 80 or 183)
        {
            // Recovery after the atomic QA publication. SendSummaryAsync verifies the frozen
            // content and registration again and does not repost an acknowledged entry.
            return false;
        }
        // Publication is durable. If the mutable receipt is temporarily unavailable,
        // keep the retry metadata. QA rewrites it before making any network request.
        try { await report.SaveTransferAsync(TransferStatus.Pending, CancellationToken.None); }
        catch (Exception error) when (CloudOutbox.DeliveryError(error)) { }
        return true;
    }

    private void CheckBinding(JsonElement body, string? key)
    {
        if (key != PolicyKey || QaRunReport.Hash(JsonSerializer.SerializeToUtf8Bytes(body)) != bodyHash)
            throw new InvalidDataException();
    }

    internal async Task SendAsync(CancellationToken token)
    {
        var runs = Runs(token);
        var queue = new RunOutbox(state, runs);
        if (source != null) Destination(source).Check(source.Directory);
        // QA 1.0.1 skips the authorization callback when recovering an acknowledgement.
        // Check the caller's binding even then, before QA can mark this Run Submitted.
        // The queue remains read-only here. QA verifies its own hash and registration.
        using var entry = JsonDocument.Parse(QaRunReport.Read(Path.Combine(state, "summary-outbox"), id + ".json", EntryLimit),
            new() { AllowDuplicateProperties = false });
        CheckBinding(entry.RootElement.GetProperty("Body"), entry.RootElement.GetProperty("PolicyKey").GetString());
        await queue.SendSummaryAsync(id, client, (body, key, ct) =>
        {
            CheckBinding(body, key);
            return CloudDelivery.AuthorizeAsync(policy, policyPath, id, body, ct, job, exit);
        }, token);
    }
}
