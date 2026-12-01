using System.Security.Cryptography;
using System.Text.Json;

namespace Gua.Playtest.Cli;

internal sealed class CloudOutbox(CloudDeliveryPolicy policy, string policyPath, HttpClient client, Func<string> credential, TimeProvider clock)
{
    private sealed record Pending(byte[] Payload, string Sha256, int Attempts, DateTimeOffset NextAttempt);
    private string PathFor(string id) => Path.Combine(policy.DirectoryPath, id + ".pending");

    internal static CloudOutbox Open(CloudDeliveryPolicy policy, string policyPath, HttpClient client)
    {
        CloudCredentialCommand.TryTarget(policy.Origin, policy.Project, out var target);
        return new(policy, policyPath, client, () => OperatingSystem.IsWindows() ? CloudCredentialCommand.ReadToken(target)
            : throw new InvalidDataException("CloudCredentialStoreUnavailable"), TimeProvider.System);
    }

    internal void Enqueue(string id, byte[] payload)
    {
        if (!policy.Enabled || !Guid.TryParseExact(id, "N", out _) || payload.Length > 16384) throw new InvalidDataException();
        Directory.CreateDirectory(policy.DirectoryPath);
        var checksum = Convert.ToHexStringLower(SHA256.HashData(payload));
        var path = PathFor(id);
        try { Save(path, new(payload, checksum, 0, DateTimeOffset.MinValue), replace: false); }
        catch (IOException) when (File.Exists(path))
        {
            if (Read(path).Sha256 != checksum) throw new InvalidDataException();
        }
    }

    private static Pending Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > 32768) throw new InvalidDataException();
        var entry = JsonSerializer.Deserialize<Pending>(stream, CloudDeliveryPolicy.Json);
        if (entry?.Payload is null || entry.Attempts is < 0 or > 10 ||
            Convert.ToHexStringLower(SHA256.HashData(entry.Payload)) != entry.Sha256) throw new InvalidDataException();
        return entry;
    }

    private static void Save(string path, Pending entry, bool replace)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, entry, CloudDeliveryPolicy.Json);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: replace);
        }
        finally { File.Delete(temporary); }
    }

    internal static bool DeliveryError(Exception e) => e is IOException or UnauthorizedAccessException or InvalidDataException
        or JsonException or KeyNotFoundException or InvalidOperationException or HttpRequestException or FormatException
        or ArgumentException or NotSupportedException;

    internal async Task<string> DeliverAsync(string id, CancellationToken token)
    {
        if (!policy.Enabled) return "Disabled";
        if (!Guid.TryParseExact(id, "N", out _)) return "Failed";
        string path = PathFor(id);
        // Serialize exchanges across policies for this registration under the same private state root.
        CloudCredentialCommand.TryTarget(policy.Origin, policy.Project, out var target);
        try
        {
            using var owner = new FileStream(Path.Combine(policy.StateDirectory, target.Split('/')[^1] + ".lock"),
                FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            // Let the active job own its heartbeat and delivery window. Standalone items stay queued.
            using var idle = CloudRegistration.TryLock(target, ".attempt");
            if (idle is null) return "Queued";
            Pending entry;
            try { entry = Read(path); }
            catch (FileNotFoundException) { return "Succeeded"; } // Another sender has drained this item.
            using var body = JsonDocument.Parse(entry.Payload);
            if (body.RootElement.GetProperty("runId").GetString() != id) return "Failed";
            if (entry.NextAttempt > clock.GetUtcNow()) return "Queued";
            var attempts = Math.Min(entry.Attempts + 1, 10);
            Save(path, entry with { Attempts = attempts, NextAttempt = clock.GetUtcNow().AddSeconds(Math.Min(300, 1 << attempts)) }, true);
            try { await CloudDelivery.SendAsync(policy, policyPath, client, credential, id, entry.Payload, token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return "Queued"; }
            catch (Exception ex) when (DeliveryError(ex)) { return "Queued"; }
            File.Delete(path);
            return "Succeeded";
        }
        catch (IOException) when (File.Exists(path)) { return "Queued"; }
    }

    internal async Task<bool> FlushAsync(CancellationToken token)
    {
        bool complete = true;
        if (!policy.Enabled) return true;
        Directory.CreateDirectory(policy.DirectoryPath);
        foreach (var path in Directory.EnumerateFiles(policy.DirectoryPath, "*.pending"))
        {
            token.ThrowIfCancellationRequested();
            try { complete &= await DeliverAsync(Path.GetFileNameWithoutExtension(path), token) == "Succeeded"; }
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
        using var client = CloudDelivery.Client();
        try
        {
            while (true)
            {
                var policy = await CloudDeliveryPolicy.LoadAsync(args[2], token);
                if (!policy.Enabled) return await Result(0, "CloudDisabled");
                if (!OperatingSystem.IsWindows()) return await Result(2, "CloudCredentialStoreUnavailable");
                var complete = await Open(policy, args[2], client).FlushAsync(token);
                if (!watch) return await Result(complete ? 0 : 12, complete ? "CloudOutboxFlushed" : "CloudOutboxPending");
                await Task.Delay(TimeSpan.FromSeconds(2), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return await Result(4, "CloudFlushInterrupted"); }
        catch (Exception e) when (DeliveryError(e)) { return await Result(2, "CloudOutboxUnavailable"); }
    }
}
