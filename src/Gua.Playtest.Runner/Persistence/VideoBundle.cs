using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Runner.Artifacts;

// The local manifest is the root of the QA v1 asset chain. The movie is
// independent of Gua's input Recording and never supplies a verdict.
internal sealed record VideoAsset(Guid ArtifactId, long Bytes, string Sha256);
internal sealed record VideoIdentity(string RunId, string ScenarioId, string DefinitionVersion,
    string ScenarioSha256, string BuildId, string EnvironmentSha256, string BuildSha256)
{
    internal static VideoIdentity From(string runId, RunIdentity identity, string buildSha256) =>
        new(runId, identity.ScenarioId, identity.DefinitionVersion, identity.ScenarioSha256, identity.BuildId,
            identity.EnvironmentSha256, buildSha256);
}
internal sealed record VideoFrame(int Number, long Pts, long? RunUs, bool GapBefore = false);
internal sealed record VideoTimeline(int SchemaVersion, Guid ArtifactId, VideoIdentity Identity, VideoAsset Video,
    int Width, int Height, int TimeBaseNumerator, int TimeBaseDenominator, VideoFrame[] Frames,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? HasAudio = null)
{
    internal const long MaxTimeUs = 86_400_000_000;
    internal long MediaUs(int index)
    {
        var frame = Frames[index] ?? throw new InvalidDataException();
        var us = ((Int128)frame.Pts * TimeBaseNumerator * 1_000_000 + TimeBaseDenominator / 2) / TimeBaseDenominator;
        if (frame.Number != index || frame.Pts < 0 || us > MaxTimeUs) throw new InvalidDataException();
        return (long)us;
    }
}
internal sealed record VideoTrack<T>(int SchemaVersion, Guid ArtifactId, VideoIdentity Identity, T[] Entries, VideoAsset Timeline);
internal sealed record ReviewAction(string Id, long RunUs, string Kind, string Name);
internal sealed record ReviewState(string Id, long RunUs, Dictionary<string, JsonElement> Values);
internal sealed record VideoManifest(int SchemaVersion, string RunId, string State, string? Format = null,
    VideoAsset? Timeline = null, VideoAsset? Actions = null, VideoAsset? States = null,
    long? DurationUs = null, long? StoppedRunUs = null, string? Reason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? TrailingGapUs = null);
internal sealed record VideoReceipt(string State, long? Bytes = null, string? Sha256 = null,
    long? DurationUs = null, long? StoppedRunUs = null, string? Reason = null, long? TrailingGapUs = null)
{
    internal static VideoReceipt For(VideoManifest manifest, byte[] bytes) =>
        new(manifest.State, bytes.Length, VideoBundle.Hash(bytes), manifest.DurationUs, manifest.StoppedRunUs,
            manifest.Reason, manifest.TrailingGapUs);
}
internal sealed record EncodedMovie(byte[] Mp4, int Width, int Height, int TimeBaseNumerator, int TimeBaseDenominator,
    VideoFrame[] Frames, long DurationUs);

internal sealed class VideoBundle
{
    internal VideoManifest Manifest { get; }
    internal IReadOnlyDictionary<string, byte[]> Files { get; }
    internal VideoReceipt Receipt { get; }
    internal VideoIdentity? Identity { get; }
    internal string? MovieHash { get; private init; }

    private VideoBundle(VideoManifest manifest, Dictionary<string, byte[]> files, VideoIdentity? identity)
    {
        Manifest = manifest;
        Identity = identity;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, CheckpointArchive.Json);
        files.Add("manifest.json", bytes);
        Files = files;
        Receipt = VideoReceipt.For(manifest, bytes);
    }

    internal static VideoBundle Failure(string runId, string state, string reason) =>
        new(new(1, runId, state, Reason: reason), [], null);

    internal static VideoBundle Create(VideoIdentity identity, EncodedMovie movie, ReviewAction[] actions,
        ReviewState[] states, long stoppedRunUs, string? partialReason, ArtifactLimits limits, long trailingGapUs = 0)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        VideoAsset Add(string name, Guid id, byte[] bytes)
        {
            if (bytes.Length == 0 || bytes.Length > limits.MaxFileBytes) throw new ArtifactLimitException();
            files.Add(name, bytes);
            return new(id, bytes.Length, Hash(bytes));
        }
        VideoAsset Document(string name, Guid id, object value)
        {
            using var buffer = new RunArtifactStore.LimitedBuffer(limits.MaxFileBytes);
            using (var json = new Utf8JsonWriter(buffer)) JsonSerializer.Serialize(json, value, CheckpointArchive.Json);
            return Add(name, id, buffer.ToArray());
        }
        var video = Add("movie.mp4", Guid.NewGuid(), movie.Mp4);
        var id = Guid.NewGuid();
        var index = new VideoTimeline(1, id, identity, video, movie.Width, movie.Height,
            movie.TimeBaseNumerator, movie.TimeBaseDenominator, movie.Frames, false);
        if (movie.Frames.Length is < 1 or > 36000 || movie.Frames.Length > limits.MaxItems ||
            actions.Length > Math.Min(limits.MaxItems, 8192) || states.Length > Math.Min(limits.MaxItems, 8192) ||
            stoppedRunUs is < 0 or > VideoTimeline.MaxTimeUs || movie.DurationUs is <= 0 or > VideoTimeline.MaxTimeUs ||
            index.TimeBaseNumerator <= 0 || index.TimeBaseDenominator <= 0 ||
            index.Width is < 1 or > 1920 || index.Height is < 1 or > 1080) throw new InvalidDataException();
        long previous = -1, media = -1;
        for (var i = 0; i < index.Frames.Length; i++)
        {
            var at = index.MediaUs(i);
            if (at <= media || at >= movie.DurationUs || index.Frames[i].RunUs is not long time ||
                time <= previous || time > stoppedRunUs) throw new InvalidDataException();
            media = at;
            previous = time;
        }
        if (trailingGapUs != 0 && (partialReason is null || trailingGapUs != stoppedRunUs - previous) ||
            partialReason is null && index.Frames.Any(frame => frame.GapBefore) ||
            partialReason is not null && !CheckpointLabel.ValidId(partialReason) ||
            !ValidTrack(actions.Select(a => (a.Id, a.RunUs, a.Kind is "event" or "action" && CheckpointLabel.ValidId(a.Name)))) ||
            !ValidTrack(states.Select(s => (s.Id, s.RunUs, s.Values.Count is > 0 and <= 128 &&
                s.Values.All(p => CheckpointLabel.ValidId(p.Key) && p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)))))
            throw new InvalidDataException();
        bool ValidTrack(IEnumerable<(string Id, long Time, bool Valid)> entries)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            long last = 0;
            foreach (var (key, time, valid) in entries)
            {
                if (!valid || !CheckpointLabel.ValidId(key) || !ids.Add(key) || time < last || time > stoppedRunUs)
                    return false;
                last = time;
            }
            return true;
        }
        var timeline = Document("timeline.json", id, index);
        VideoAsset? Track<T>(string name, T[] entries)
        {
            if (entries.Length == 0) return null;
            var trackId = Guid.NewGuid();
            return Document(name, trackId, new VideoTrack<T>(1, trackId, identity, entries, timeline));
        }
        return new(new(1, identity.RunId, partialReason is null ? "Saved" : "Partial", "mp4", timeline,
            Track("actions.json", actions), Track("states.json", states), movie.DurationUs, stoppedRunUs, partialReason,
            trailingGapUs == 0 ? null : trailingGapUs),
            files, identity) { MovieHash = video.Sha256 };
    }

    internal static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
