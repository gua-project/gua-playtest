using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;

namespace Gua.Playtest.Cli;

/// <summary>Offline #92 adapter. QA owns the envelope, permission checks for
/// each upload and the durable outbox. Never use live or capture consent here.</summary>
internal static class VideoSharing
{
    private const string Rejected = "VideoSharingRejected";
    private sealed record Reference(string RunId, string Kind, string Path, long Bytes, string Sha256,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ArtifactId);
    private static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };

    internal static async Task<int> ExecuteAsync(string directory, string[] roots, string requested, string? destination,
        string? approvedRun, bool reviewed, string[] ids, TextWriter output, TextWriter diagnostics, CancellationToken token)
    {
        var preview = requested == "preview";
        if (preview ? destination is not null || approvedRun is not null || reviewed :
            destination is null || approvedRun is null || !reviewed)
            throw new InvalidDataException("SharingApprovalRequired");
        directory = ArtifactPathAuthority.AuthorizeDirectory(directory, roots, Rejected);
        var review = await DashboardIndex.ReadStoredReviewAsync(directory, roots, false, token);
        var video = review.Video;
        var run = review.Run;
        if (run.Result is not { } result || !Guid.TryParseExact(run.RunId, "N", out var guid) ||
            guid.ToString("N") != run.RunId || (!preview && approvedRun != run.RunId) ||
            video.ManifestSha256 is null || video.Binding is not { Timeline: { } timeline } manifest ||
            video.Timeline is not { } index || manifest.Format != "mp4" ||
            !CheckpointLabel.ValidId(run.ScenarioId) || !CheckpointLabel.ValidId(run.DefinitionVersion) ||
            !CheckpointLabel.ValidId(run.BuildId)) throw new InvalidDataException(Rejected);
        var progress = ids.Length == 0 ? null : CheckpointSharing.Prepare(review, ids, run.RunId);
        var files = new List<Reference>();
        foreach (var role in new[] { "run", "primary", "completion", "result" })
        {
            var name = role + ".json";
            var bytes = Read(directory, name, token);
            using var doc = JsonDocument.Parse(bytes, Strict);
            var root = doc.RootElement;
            if (root.GetProperty("runId").GetString() != run.RunId) throw new InvalidDataException(Rejected);
            if (role == "primary")
            {
                var primary = root.GetProperty("result");
                var cause = primary.GetProperty("cause");
                if (root.GetProperty("kind").GetString() != "playtestPrimaryStorage" ||
                    root.GetProperty("storageVersion").GetInt32() != 1 ||
                    primary.GetProperty("status").GetString() != result.Status.ToString() ||
                    cause.GetProperty("reason").GetString() != result.Reason || cause.GetProperty("phase").GetString() != result.Phase ||
                    cause.GetProperty("origin").GetString() != result.Origin) throw new InvalidDataException(Rejected);
            }
            if (role == "completion")
            {
                var reasons = root.GetProperty("postProcessing").EnumerateArray().Select(p => p.GetProperty("reason").GetString()).Distinct();
                if (!reasons.SequenceEqual(result.PostProcessing.Reasons) ||
                    result.PostProcessing.Complete != reasons.All(reason => reason == "Cancelled") ||
                    root.GetProperty("video").GetProperty("sha256").GetString() != video.ManifestSha256)
                    throw new InvalidDataException(Rejected);
            }
            files.Add(new(run.RunId, "playtest-" + role, name, bytes.Length, VideoBundle.Hash(bytes), null));
        }
        void Asset(string role, string name, VideoAsset? asset)
        {
            if (asset is not null) files.Add(new(run.RunId, "playtest-" + role, "video/" + name,
                asset.Bytes, asset.Sha256, asset.ArtifactId));
        }
        Asset("video", "movie.mp4", index.Video);
        Asset("timeline", "timeline.json", timeline);
        Asset("actions", "actions.json", manifest.Actions);
        Asset("states", "states.json", manifest.States);
        var inventory = JsonSerializer.SerializeToUtf8Bytes(files, JsonSerializerOptions.Web);
        var approvalSha256 = VideoBundle.Hash(JsonSerializer.SerializeToUtf8Bytes(new
        {
            artifactsSha256 = VideoBundle.Hash(inventory), video.ManifestSha256, progress
        }, JsonSerializerOptions.Web));
        token.ThrowIfCancellationRequested();
        if (preview)
            return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "PlaytestVideoPreview", 0,
                new { run.RunId, approvalSha256, files, checkpoints = ids, sharing = "NotApproved", transfer = "NotSent" });
        if (requested != approvalSha256) throw new InvalidDataException(Rejected);
        var parent = ArtifactPathAuthority.AuthorizeDirectory(destination!, roots, Rejected);
        if (ArtifactPathAuthority.ContainsDirectory(directory, parent)) throw new InvalidDataException("ReportOutputInsideSource");
        var target = Path.Combine(parent, run.RunId);
        if (Directory.Exists(target) || File.Exists(target)) throw new InvalidDataException("ReportOutputExists");
        var staging = Path.Combine(parent, ".qa-pending-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            Directory.CreateDirectory(Path.Combine(staging, "video"));
            foreach (var file in files)
            {
                var data = Read(directory, file.Path, token);
                if (data.Length != file.Bytes || VideoBundle.Hash(data) != file.Sha256) throw new InvalidDataException(Rejected);
                await WriteAsync(Path.Combine(staging, file.Path), data, token);
            }
            await WriteAsync(Path.Combine(staging, "artifacts.json"), inventory, token);
            token.ThrowIfCancellationRequested();
            Directory.Move(staging, target);
        }
        finally { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "PlaytestVideoPrepared", 0,
            new { run.RunId, approvalSha256, files, playtestProgress = progress, sharing = "PreparedForQA", transfer = "NotSent" });
    }

    private static byte[] Read(string directory, string name, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var path = Path.Combine(directory, name);
        RunArtifactStore.CheckPath(path);
        using var stream = FileIdentity.OpenRegular(path).Stream;
        _ = FileIdentity.Read(stream.SafeFileHandle, singleLink: true);
        if (stream.Length is < 1 or > 16 * 1024 * 1024) throw new InvalidDataException(Rejected);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static async Task WriteAsync(string path, byte[] bytes, CancellationToken token)
    {
        RunArtifactStore.CheckPath(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, token);
        file.Flush(flushToDisk: true);
    }
}
