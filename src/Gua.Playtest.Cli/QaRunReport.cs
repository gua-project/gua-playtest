using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Reporting;
using QaReport = Gua.Reporting.LocalReport;

namespace Gua.Playtest.Cli;

// The Run owner, not a new scan of the output directory, supplies the four identities.
// Reporting 1.0.1 checks their roles, paths, sizes and hashes before publishing the envelope.
internal sealed record QaRunReport(string State, string? ManifestSha256 = null)
{
    private static readonly string[] Roles = ["run", "primary", "completion", "result"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    internal const int MetadataLimit = 4096;
    internal const int DestinationLimit = 1024;

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string? Setting(JsonElement header, string name)
    {
        var setting = header.GetProperty("settings").EnumerateArray().SingleOrDefault(s => s.GetProperty("name").ValueEquals(name));
        return setting.ValueKind == JsonValueKind.Object ? setting.GetProperty("value").GetString() : null;
    }

    private static ReportEnvelope Envelope(string id, JsonElement header, JsonElement result, int exit)
    {
        var hash = Setting(header, "gameExecutableSha256");
        // A remote build ID and the public device label are not an executable hash or a QA device UUID.
        var environment = new ReportEnvironment(header.GetProperty("profile").GetString()!, Guid.Empty,
            hash is null ? "Other" : "Windows", hash ?? "");
        return new(id, "playtest", environment, null, header.GetProperty("startedAt").GetDateTimeOffset(),
            result.GetProperty("finishedAt").GetDateTimeOffset(), result.GetProperty("status").GetString()!, exit, []);
    }

    internal static async Task<QaRunReport> PublishAsync(RunArtifactStore store, int exit)
    {
        try
        {
            var files = Roles.Select(role =>
            {
                var file = store.PublishedSummary(role + ".json");
                using var input = Open(store.DirectoryPath, file.FileName, store.SummaryMaxBytes);
                if (input.Length != file.Bytes) throw new InvalidDataException();
                return new ArtifactReference(store.RunId, "playtest-" + role, file.FileName, file.Bytes, file.Sha256);
            }).ToArray();
            var manifest = JsonSerializer.SerializeToUtf8Bytes(files, Json);
            using var run = JsonDocument.Parse(Read(store.DirectoryPath, "run.json", store.SummaryMaxBytes));
            using var result = JsonDocument.Parse(Read(store.DirectoryPath, "result.json", store.SummaryMaxBytes));
            var envelope = Envelope(store.RunId, run.RootElement, result.RootElement, exit);
            int envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope with { Artifacts = files }, Json).Length;
            if (envelopeBytes > MetadataLimit || manifest.Length > MetadataLimit) throw new InvalidDataException();
            foreach (var name in new[] { "envelope.json", "transfer.json", "sharing.json" })
                if (Path.Exists(Path.Combine(store.DirectoryPath, name))) throw new IOException();
            // LocalOnly and Submitted have the same maximum wire length.
            int transferBytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, runId = store.RunId,
                status = TransferStatus.LocalOnly }, Json).Length;
            store.PublishReportManifest(manifest, envelopeBytes, transferBytes, DestinationLimit);
            var report = new QaReport(Path.GetDirectoryName(store.DirectoryPath)!, store.RunId);
            await report.SavePlaytestAsync(envelope);
            await report.SaveTransferAsync(TransferStatus.LocalOnly);
            return new("Saved", Hash(manifest));
        }
        catch (KeyNotFoundException) { return new("Unavailable"); }
        catch (Exception e) when (CloudOutbox.DeliveryError(e)) { return new("SaveFailed"); }
    }

    // No LocalReport constructor on read-only paths: it would create missing directories.
    private static FileStream Open(string directory, string name, long maxBytes)
    {
        var path = Path.Combine(directory, name);
        RunArtifactStore.CheckPath(path);
        var input = FileIdentity.OpenRegular(path).Stream;
        try
        {
            _ = FileIdentity.Read(input.SafeFileHandle, singleLink: true);
            if (input.Length < 1 || input.Length > maxBytes) throw new InvalidDataException();
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal static void CheckFile(string directory, string name, int maxBytes)
    {
        using var input = Open(directory, name, maxBytes);
    }

    internal static byte[] Read(string directory, string name, int maxBytes = MetadataLimit)
    {
        using var input = Open(directory, name, maxBytes);
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static bool HasMetadata(string directory) =>
        new[] { "artifacts.json", "envelope.json", "transfer.json", "sharing.json" }.Any(name => Path.Exists(Path.Combine(directory, name)));

    internal sealed record Snapshot(ArtifactReference[] Files, string? Digest, bool HasEnvelope, long RemainingBytes);

    internal static Snapshot VerifyReview(RunReview review, CancellationToken token) =>
        Verify(review.DirectoryPath ?? throw new InvalidDataException(), review.Run.RunId, null, token,
            review.MaxFileBytes, review.RemainingBytes, review.Run.Result, review.Video.ManifestSha256);

    // Use the same read-only checks for display, offline export and retries. An archive
    // predating the envelope is never sufficient authority to enqueue a new summary.
    internal static Snapshot Verify(string directory, string id, string? expectedHash, CancellationToken token,
        int fileLimit = 16 * 1024 * 1024, long budget = 256L * 1024 * 1024, ResultDocument? reviewed = null,
        string? videoHash = null)
    {
        token.ThrowIfCancellationRequested();
        var indexed = expectedHash != null || HasMetadata(directory);
        var manifest = indexed ? Read(directory, "artifacts.json", Math.Min(fileLimit, MetadataLimit)) : null;
        var digest = manifest is null ? null : Hash(manifest);
        if (expectedHash != null && expectedHash != digest) throw new InvalidDataException();
        var hasEnvelope = expectedHash != null || Path.Exists(Path.Combine(directory, "envelope.json")) ||
            Path.Exists(Path.Combine(directory, "transfer.json")) || Path.Exists(Path.Combine(directory, "sharing.json"));
        var saved = hasEnvelope ? Read(directory, "envelope.json", Math.Min(fileLimit, MetadataLimit)) : null;
        budget -= (manifest?.Length ?? 0) + (saved?.Length ?? 0);
        var files = new List<ArtifactReference>(Roles.Length);
        JsonDocument Document(string role, string kind)
        {
            token.ThrowIfCancellationRequested();
            var name = role + ".json";
            if (budget < 1) throw new InvalidDataException();
            var data = Read(directory, name, (int)Math.Min(fileLimit, budget));
            budget -= data.Length;
            files.Add(new(id, "playtest-" + role, name, data.Length, Hash(data)));
            var doc = JsonDocument.Parse(data, new() { AllowDuplicateProperties = false });
            try
            {
                var root = doc.RootElement;
                if (!root.GetProperty("runId").ValueEquals(id) || !root.GetProperty("kind").ValueEquals(kind) ||
                    root.GetProperty(role == "result" ? "schemaVersion" : "storageVersion").GetInt32() != 1)
                    throw new InvalidDataException();
                return doc;
            }
            catch { doc.Dispose(); throw; }
        }

        using var run = Document("run", "playtestRunStorage");
        using var primary = Document("primary", "playtestPrimaryStorage");
        using var completion = Document("completion", "playtestCompletionStorage");
        using var result = Document("result", "result");
        if (manifest != null && !files.SequenceEqual(JsonSerializer.Deserialize<ArtifactReference[]>(manifest, Json)
                ?? throw new InvalidDataException())) throw new InvalidDataException();
        var first = primary.RootElement.GetProperty("result");
        var cause = first.GetProperty("cause");
        var final = result.RootElement;
        var post = final.GetProperty("postProcessing");
        var reasons = completion.RootElement.GetProperty("postProcessing").EnumerateArray()
            .Select(p => p.GetProperty("reason").GetString()).Distinct().ToArray();
        var complete = post.GetProperty("complete").GetBoolean();
        if (!final.GetProperty("status").ValueEquals(first.GetProperty("status").GetString()) ||
            new[] { "reason", "phase", "origin" }.Any(key => !final.GetProperty(key).ValueEquals(cause.GetProperty(key).GetString())) ||
            !reasons.SequenceEqual(post.GetProperty("reasons").EnumerateArray().Select(p => p.GetString())) ||
            complete != reasons.All(reason => reason == "Cancelled") ||
            videoHash != null && !completion.RootElement.GetProperty("video").GetProperty("sha256").ValueEquals(videoHash))
            throw new InvalidDataException();
        if (reviewed != null && (!final.GetProperty("status").ValueEquals(reviewed.Status.ToString()) ||
            !final.GetProperty("reason").ValueEquals(reviewed.Reason) || !final.GetProperty("phase").ValueEquals(reviewed.Phase) ||
            !final.GetProperty("origin").ValueEquals(reviewed.Origin) || complete != reviewed.PostProcessing.Complete ||
            !reasons.SequenceEqual(reviewed.PostProcessing.Reasons) || final.GetProperty("finishedAt").GetDateTimeOffset() != reviewed.FinishedAt))
            throw new InvalidDataException();
        if (saved != null)
        {
            using var envelope = JsonDocument.Parse(saved, new() { AllowDuplicateProperties = false });
            var exit = envelope.RootElement.GetProperty("exitCode").GetInt32();
            var expected = final.GetProperty("status").ValueEquals("Passed") && !complete ? 11 : first.GetProperty("exitCode").GetInt32();
            // A Replay can fail to save the trial after result.json was published.
            if (exit != expected && !(exit == 11 && expected == 0 && Setting(run.RootElement, "driver") == "guarded-ui-replay"))
                throw new InvalidDataException();
            var value = Envelope(id, run.RootElement, final, exit) with { Artifacts = files };
            if (!JsonElement.DeepEquals(envelope.RootElement, JsonSerializer.SerializeToElement(value, Json)))
                throw new InvalidDataException();
        }
        return new([.. files], digest, hasEnvelope, budget);
    }
}
