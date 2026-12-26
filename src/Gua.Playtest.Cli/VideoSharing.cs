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

    // Eligibility for the offline preview only. Export still verifies all bytes and
    // requires independent review of this exact Run, inventory and progress selection.
    internal static bool CanPreview(RunReview review) =>
        review.Run is { Result: not null } run && Guid.TryParseExact(run.RunId, "N", out var id) && id.ToString("N") == run.RunId &&
        review.Video is { ManifestSha256: not null, Binding: { Format: "mp4", Timeline: not null }, Timeline: not null } &&
        CheckpointLabel.ValidId(run.ScenarioId) && CheckpointLabel.ValidId(run.DefinitionVersion) && CheckpointLabel.ValidId(run.BuildId);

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
        if (!CanPreview(review) || !preview && approvedRun != run.RunId) throw new InvalidDataException(Rejected);
        var manifest = video.Binding!;
        var progress = ids.Length == 0 ? null : CheckpointSharing.Prepare(review, ids, run.RunId);
        var snapshot = QaRunReport.Verify(directory, run.RunId, null, token, review.MaxFileBytes, review.RemainingBytes,
            run.Result, video.ManifestSha256);
        var files = snapshot.Files.Select(file => new Reference(file.RunId, file.Kind, file.Path, file.Bytes, file.Sha256, null)).ToList();
        void Asset(string role, string name, VideoAsset? asset)
        {
            if (asset is not null) files.Add(new(run.RunId, "playtest-" + role, "video/" + name,
                asset.Bytes, asset.Sha256, asset.ArtifactId));
        }
        Asset("video", "movie.mp4", video.Timeline!.Video);
        Asset("timeline", "timeline.json", manifest.Timeline);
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
            if (progress is not null)
                await WriteAsync(Path.Combine(staging, "playtest-progress.json"),
                    JsonSerializer.SerializeToUtf8Bytes(progress, JsonSerializerOptions.Web), token);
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
        return QaRunReport.Read(directory, name, 16 * 1024 * 1024);
    }

    private static async Task WriteAsync(string path, byte[] bytes, CancellationToken token)
    {
        RunArtifactStore.CheckPath(Path.GetDirectoryName(path)!);
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(bytes, token);
        file.Flush(flushToDisk: true);
    }
}
