using System.Security.Cryptography;
using System.Text.Json;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Dashboard;

internal sealed record ReviewedCheckpoint(CheckpointLabel Label, CheckpointResult Evidence);
internal sealed record RunReview(DashboardRun Run, string CheckpointState, ReviewedCheckpoint[] Checkpoints,
    VideoReview Video, bool? GoalVerified = null, bool GoalUnreadable = false)
{
    // Private authority for the CLI's read-only common report adapter. No absolute paths in browser JSON.
    internal string? DirectoryPath { get; init; }
    internal GameTimeReport? TimeControl { get; init; }
    internal int RootNumber { get; init; }
    internal int MaxFileBytes { get; init; }
    internal long RemainingBytes { get; init; }
}

public sealed partial class DashboardIndex
{
    // The list, Cloud summary and Plan reader never materialize this private evidence.
    private sealed record ReviewSource(string Directory, DashboardRun Run, RunIdentity? Identity, string? CopyHash,
        CheckpointLabel[]? Labels, ReviewReceipt Receipt, string? BuildSha256, string? VideoRequest);
    private readonly record struct ReviewReceipt(JsonElement? Checkpoints, bool? GoalVerified, bool GoalUnreadable)
    {
        internal JsonElement? Video { get; init; }
        internal GameTimeReport? TimeControl { get; init; }
        internal static ReviewReceipt Read(JsonElement completion, ResultDocument? result, bool goalWithoutSuccessCondition)
        {
            JsonElement? points = completion.TryGetProperty("checkpoints", out var saved) ? saved.Clone() : null;
            if (!completion.TryGetProperty("goalVerified", out var flag) || flag.ValueKind == JsonValueKind.Null)
                return new(points, null, false);
            // Only flag contradictions. A later failure or cancellation may
            // win arbitration after the machine has confirmed the Goal.
            if (goalWithoutSuccessCondition || flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new(points, null, true);
            var confirmed = flag.GetBoolean();
            var inconsistent = result?.Status switch
            {
                ResultStatus.Passed => !confirmed,
                ResultStatus.Unverified => true,
                ResultStatus.Failed => confirmed && result.Reason is
                    nameof(RunReason.SuccessUnconfirmed) or nameof(RunReason.GoalImpossible),
                _ => false
            };
            return inconsistent ? new(points, null, true) : new(points, confirmed, false);
        }
    }
    private Dictionary<string, ReviewSource> reviews = new(StringComparer.Ordinal);

    internal static async ValueTask<RunReview> ReadStoredReviewAsync(string directory, string[] allowedRoots,
        bool includeVideo, CancellationToken token, bool readVideo = true)
    {
        directory = ArtifactPathAuthority.AuthorizeDirectory(directory, allowedRoots, "ReportRunDirectoryRequired");
        directory = Path.TrimEndingDirectorySeparator(directory);
        var index = new DashboardIndex(Path.Combine(directory, "run.json"), [directory], allowedRoots,
            new DashboardLimits(MaxFileBytes: 16 * 1024 * 1024, MaxIndexBytes: 256L * 1024 * 1024));
        index.remaining = index.limits.MaxIndexBytes;
        var key = index.RunKey(directory);
        var run = await index.ReadRunAsync(directory, key, token);
        if (run.State == "RunUnreadable" && run.Result is null) throw new InvalidDataException("ReportRunDirectoryRequired");
        return index.ReadReview(key, includeVideo, token, readVideo);
    }

    internal RunReview ReadReview(string key, bool includeVideo, CancellationToken token, bool readVideo = true)
    {
        token.ThrowIfCancellationRequested();
        if (!reviews.TryGetValue(key, out var source)) throw new FileNotFoundException();
        // The directory name is private unless the header or the independent
        // result establishes its Run ID. Never turn an Unknown-* key into a path.
        if (source.Run.State == "RunUnreadable" && source.Run.Result is null)
            return new(source.Run, "RunUnreadable", [], new("Unbound"));
        // Detail reads have a fresh, bounded budget and cannot consume the index's
        // remaining bytes. Retain only the frozen snapshot's names and receipt.
        var reader = new DashboardIndex(registry, roots, allowedRoots, limits) { remaining = limits.MaxIndexBytes };
        if (reader.RunKey(source.Directory) != key) throw new InvalidDataException("RunChanged");
        RunReview review;
        if (source.Identity is null)
            review = new(source.Run, source.Run.State == "RunUnreadable" ? "RunUnreadable" : "Legacy", [], new("Unbound"));
        else
        {
            var (state, points) = reader.ReadCheckpoints(source, token);
            var video = readVideo ? reader.ReadVideo(source, points, includeVideo, token) : new VideoReview("NotRequested");
            review = new(source.Run, state, points, video, source.Receipt.GoalVerified, source.Receipt.GoalUnreadable)
                { TimeControl = source.Receipt.TimeControl };
        }
        token.ThrowIfCancellationRequested();
        return review with
        {
            DirectoryPath = source.Directory, MaxFileBytes = limits.MaxFileBytes, RemainingBytes = reader.remaining,
            RootNumber = Array.FindIndex(roots, root => Path.TrimEndingDirectorySeparator(root) == Path.GetDirectoryName(source.Directory)) + 1
        };
    }

    private (string State, ReviewedCheckpoint[] Items) ReadCheckpoints(ReviewSource source, CancellationToken token)
    {
        if (source.Run.Details.Any(d => d.State == "CompletionUnreadable")) return ("CompletionUnreadable", []);
        if (source.Receipt.Checkpoints is not { } receipt)
            return (source.Labels is { Length: 0 } ? "NotDefined" : "Legacy", []);
        try
        {
            if (Text(receipt, "state") == "SaveFailed" && receipt.EnumerateObject().Count() == 1) return ("SaveFailed", []);
            if (source.Labels is not { Length: > 0 } || source.CopyHash is null ||
                Text(receipt, "state") != "Saved" || receipt.EnumerateObject().Count() != 3) throw new InvalidDataException();
            var path = Path.Combine(source.Directory, CheckpointArchive.FileName);
            var bytes = ReadVerified(path, receipt.GetProperty("bytes").GetInt64(), Text(receipt, "sha256"),
                SummaryIdentities(source.Directory, token), limits.MaxFileBytes, token);
            var archive = JsonSerializer.Deserialize<CheckpointArchive>(bytes, CheckpointArchive.Json) ?? throw new InvalidDataException();
            archive.Validate(source.Run.RunId, source.Identity!, source.CopyHash, source.Labels);
            return ("Saved", archive.Checkpoints.Select((point, i) => new ReviewedCheckpoint(source.Labels[i], point)).ToArray());
        }
        catch (FileNotFoundException) { return ("Missing", []); }
        catch (Exception error) when (ReadFailure(error)) { return ("Unreadable", []); }
    }

    private byte[] ReadVerified(string path, long length, string? digest, HashSet<FileIdentity> identities,
        int maximum, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (length < 1 || length > maximum || !Hash(digest)) throw new InvalidDataException();
        using var stream = Open(path, maximum);
        if (stream.Length != length || !identities.Add(FileIdentity.Read(stream.SafeFileHandle, singleLink: true)))
            throw new InvalidDataException();
        Charge(length);
        var bytes = new byte[checked((int)length)];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest) throw new InvalidDataException();
        return bytes;
    }
}
