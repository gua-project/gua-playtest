using Gua.Cloud.Client;
using Gua.Playtest.Runner.Artifacts;
using System.Text.Json;

namespace Gua.Playtest.Cli;

internal sealed class CloudOutbox(CloudDeliveryPolicy policy, string policyPath, RunnerCloudClient client, TimeProvider clock)
{
    private sealed record Legacy(byte[] Payload, string Sha256, int Attempts, DateTimeOffset NextAttempt);
    // Retry timing and the private local receipt location are caller concerns in QA 1.1.0.
    // The only durable copy of a newly enqueued summary lives in RunOutbox.
    private sealed record Retry(string RunId, string Sha256, QaRunSource? Source, int Attempts, DateTimeOffset NextAttempt);
    private sealed record Schedule(Retry Entry, string PolicyKey);
    private string PathFor(string id) => Path.Combine(policy.DirectoryPath, id + ".retry");

    internal static bool DeliveryError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or JsonException or KeyNotFoundException or InvalidOperationException or HttpRequestException or FormatException
        or ArgumentException or NotSupportedException;

    private void Initialize()
    {
        var directory = ArtifactPathAuthority.LocalStorageRoot(policy.DirectoryPath);
        Directory.CreateDirectory(directory);
        ArtifactPathAuthority.LocalStorageRoot(Path.Combine(directory, "summary-outbox"));
    }

    private static bool ValidId(string id) => Guid.TryParseExact(id, "N", out var guid) && guid.ToString("N") == id;

    private Retry Read(string id)
    {
        var data = QaRunReport.Read(policy.DirectoryPath, id + ".retry", 64 * 1024);
        var schedule = JsonSerializer.Deserialize<Schedule>(data, CloudDeliveryPolicy.Json);
        if (schedule?.Entry is not { } entry || entry.RunId != id || entry.Sha256 is not { Length: 64 } ||
            entry.Attempts is < 0 or > 10 || schedule.PolicyKey != Submission(entry).PolicyKey)
            throw new InvalidDataException();
        return entry;
    }

    private void Save(Retry entry, bool replace) =>
        SaveValue(PathFor(entry.RunId), new Schedule(entry, Submission(entry).PolicyKey), replace);

    private static void SaveValue<T>(string path, T value, bool replace)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value, CloudDeliveryPolicy.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: replace);
        }
        finally { File.Delete(temporary); }
    }

    private QaSubmission Submission(Retry entry) => new(policy, policyPath, client, policy.DirectoryPath,
        entry.RunId, entry.Source, entry.Sha256);

    // Keep initial receipt publication and migration outside QA's send lock, but
    // never race them against another Playtest process flushing this same Run.
    private FileStream Lock(string id) => new(Path.Combine(policy.DirectoryPath, id + ".prepare.lock"),
        FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

    internal async Task EnqueueAsync(string id, byte[] payload, QaRunSource? source, CancellationToken token)
    {
        if (!policy.Enabled || !ValidId(id)) throw new InvalidDataException();
        Initialize();
        using var owner = Lock(id);
        await PrepareAsync(new(id, QaRunReport.Hash(payload), source, 0, DateTimeOffset.MinValue), payload, false, token);
    }

    private async Task<bool> PrepareAsync(Retry entry, byte[] payload, bool imported, CancellationToken token)
    {
        var body = QaSubmission.Parse(payload);
        CloudDelivery.CheckSummary(body, policy, entry.RunId);
        if (QaRunReport.Hash(JsonSerializer.SerializeToUtf8Bytes(body)) != entry.Sha256) throw new InvalidDataException();
        var path = PathFor(entry.RunId);
        var resuming = File.Exists(path);
        if (resuming)
        {
            var previous = Read(entry.RunId);
            if (previous.Sha256 != entry.Sha256 || previous.Source != entry.Source) throw new InvalidDataException();
            entry = previous;
        }
        else Save(entry, replace: false);
        try { return await Submission(entry).PrepareAsync(body, resuming || imported, token); }
        catch
        {
            if (!resuming) File.Delete(path);
            throw;
        }
    }

    private async Task MigrateAsync(string id, string path, CancellationToken token)
    {
        var data = QaRunReport.Read(policy.DirectoryPath, id + ".pending", 32768);
        var old = JsonSerializer.Deserialize<Legacy>(data, CloudDeliveryPolicy.Json);
        if (old?.Payload is not { Length: > 0 and <= 16384 } || old.Attempts is < 0 or > 10 ||
            QaRunReport.Hash(old.Payload) != old.Sha256) throw new InvalidDataException();
        // Retain just the import identity, so a restored backup can be distinguished
        // from an unrelated .pending reusing the ID after QA has acknowledged it.
        var entry = new Retry(id, old.Sha256, null, old.Attempts, old.NextAttempt);
        var key = Submission(entry).PolicyKey;
        var receipt = Path.Combine(policy.DirectoryPath, id + ".import");
        var imported = File.Exists(receipt);
        if (imported && JsonSerializer.Deserialize<string>(QaRunReport.Read(policy.DirectoryPath, id + ".import")) != key)
            throw new InvalidDataException();
        var created = await PrepareAsync(entry, old.Payload, imported, token);
        if (!imported) SaveValue(receipt, key, replace: false);
        // After an interrupted import, require a successful QA send/recovery before
        // retiring the only known good legacy bytes. File existence alone proves nothing.
        if (created) File.Delete(path);
    }

    internal async Task<string> DeliverAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!policy.Enabled) return "Disabled";
        if (!ValidId(id)) return "Failed";
        var target = new RunnerEndpoint(policy.Origin, policy.Project).CredentialTarget;
        try
        {
            using var owner = new FileStream(Path.Combine(policy.StateDirectory, target.Split('/')[^1] + ".lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            using var idle = CloudRegistration.TryLock(target, ".attempt");
            if (idle is null) return "Queued";
            using var gate = Lock(id);
            var legacy = Path.Combine(policy.DirectoryPath, id + ".pending");
            var migrating = File.Exists(legacy);
            if (migrating) await MigrateAsync(id, legacy, token);
            if (!File.Exists(PathFor(id)))
            {
                // Another sender may already have drained this item. Never report
                // success for a pending QA entry whose local binding has been lost.
                return QaSubmission.Pending(policy.DirectoryPath, client.RegistrationKey, token).Contains(id)
                    ? "Failed" : "Succeeded";
            }
            var entry = Read(id);
            if (entry.NextAttempt > clock.GetUtcNow()) return "Queued";
            var attempts = Math.Min(entry.Attempts + 1, 10);
            Save(entry with { Attempts = attempts, NextAttempt = clock.GetUtcNow().AddSeconds(Math.Min(300, 1 << attempts)) }, true);
            try { await Submission(entry).SendAsync(token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "Queued"; }
            catch (Exception ex) when (DeliveryError(ex)) { return "Queued"; }
            if (migrating && File.Exists(legacy)) File.Delete(legacy);
            File.Delete(PathFor(id));
            return "Succeeded";
        }
        catch (IOException) { return "Queued"; }
    }

    internal async Task<bool> FlushAsync(CancellationToken token)
    {
        if (!policy.Enabled) return true;
        Initialize();
        var work = new HashSet<string>(StringComparer.Ordinal);
        // Also revisit interrupted imports and acknowledgements where QA has marked the
        // body delivered but the local transfer receipt has not yet been updated.
        foreach (var pattern in new[] { "*.pending", "*.retry" })
            foreach (var path in Directory.EnumerateFiles(policy.DirectoryPath, pattern))
            {
                token.ThrowIfCancellationRequested();
                work.Add(Path.GetFileNameWithoutExtension(path));
            }
        bool complete = true;
        try
        {
            foreach (var id in QaSubmission.Pending(policy.DirectoryPath, client.RegistrationKey, token))
            {
                token.ThrowIfCancellationRequested();
                work.Add(id);
            }
        }
        catch (Exception e) when (DeliveryError(e)) { complete = false; }
        foreach (var id in work)
        {
            token.ThrowIfCancellationRequested();
            try { complete &= await DeliverAsync(id, token) == "Succeeded"; }
            catch (Exception e) when (DeliveryError(e)) { complete = false; }
        }
        return complete;
    }

    internal static async Task<int> CommandAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token)
    {
        Task<int> Result(int exit, string code) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);
        bool watch = args is ["cloud-flush", "--config", _, "--watch"];
        if (args is not ["cloud-flush", "--config", _] && !watch) return await Result(2, "CloudFlushArgumentsInvalid");
        try
        {
            while (true)
            {
                var policy = await CloudDeliveryPolicy.LoadAsync(args[2], token);
                if (!policy.Enabled) return await Result(0, "CloudDisabled");
                if (!OperatingSystem.IsWindows()) return await Result(2, "CloudCredentialStoreUnavailable");
                using var client = CloudDelivery.Client(policy);
                var complete = await new CloudOutbox(policy, args[2], client, TimeProvider.System).FlushAsync(token);
                if (!watch) return await Result(complete ? 0 : 12, complete ? "CloudOutboxFlushed" : "CloudOutboxPending");
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return await Result(4, "CloudFlushInterrupted"); }
        catch (Exception e) when (DeliveryError(e)) { return await Result(2, "CloudOutboxUnavailable"); }
    }
}
