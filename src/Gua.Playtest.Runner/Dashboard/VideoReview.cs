using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Runner.Dashboard;

internal sealed record ReviewScene(string CheckpointId, int Occurrence, int Frame, long MediaUs, decimal OffsetUs);
internal sealed record ReviewAction(string Id, long RunUs, string Kind, string Name);
internal sealed record ReviewState(string Id, long RunUs, Dictionary<string, JsonElement> Values);
internal sealed record VideoReview(string State, string? Mime = null, string? Sha256 = null,
    ReviewScene[]? Scenes = null, ReviewAction[]? Actions = null, ReviewState[]? States = null)
{
    internal byte[]? Content { get; init; }
}

public sealed partial class DashboardIndex
{
    // Optional, local #99 producer boundary. Names are fixed here, never supplied
    // by a recording, URL or browser. Operation Recording belongs to Gua.
    private sealed record Asset(Guid ArtifactId, long Bytes, string Sha256);
    private sealed record VideoManifest(int SchemaVersion, string RunId, string State, string? Format = null,
        Asset? Timeline = null, Asset? Actions = null, Asset? States = null);
    private sealed record VideoIdentity(string RunId, string ScenarioId, string DefinitionVersion,
        string ScenarioSha256, string BuildId, string EnvironmentSha256, string BuildSha256);
    private sealed record Frame(int Number, long Pts, long? RunUs, bool GapBefore = false);
    private sealed record Timeline(int SchemaVersion, Guid ArtifactId, VideoIdentity Identity, Asset Video,
        int Width, int Height, int TimeBaseNumerator, int TimeBaseDenominator, Frame[] Frames);
    private sealed record Track<T>(int SchemaVersion, Guid ArtifactId, VideoIdentity Identity, T[] Entries, Asset Timeline);
    private const long MaxTimeUs = 86_400_000_000;

    private VideoReview ReadVideo(ReviewSource source, ReviewedCheckpoint[] points, bool includeVideo, CancellationToken token)
    {
        string PathFor(string name) => Path.Combine(source.Directory, "video", name);
        var found = false;
        try
        {
            token.ThrowIfCancellationRequested();
            using var input = Open(PathFor("manifest.json"));
            found = true;
            if (input.Length is <= 0 or > 4096) throw new InvalidDataException();
            Charge(input.Length);
            var files = SummaryIdentities(source.Directory, token);
            if (!files.Add(FileIdentity.Read(input.SafeFileHandle, singleLink: true))) throw new InvalidDataException();
            var raw = new byte[(int)input.Length]; input.ReadExactly(raw);
            var manifest = JsonSerializer.Deserialize<VideoManifest>(raw, CheckpointArchive.Json) ?? throw new InvalidDataException();
            if (manifest.SchemaVersion != 1 || manifest.RunId != source.Run.RunId) throw new InvalidDataException();
            if (manifest.State is "NotRequested" or "Unsupported" or "CaptureFailed" or "SaveFailed")
            {
                if (manifest.Format is not null || manifest.Timeline is not null || manifest.Actions is not null ||
                    manifest.States is not null) throw new InvalidDataException();
                return new(manifest.State);
            }
            if (manifest.State is not ("Saved" or "Partial") || manifest.Format is not ("mp4" or "webm") ||
                manifest.Timeline is null) throw new InvalidDataException();
            var ids = new HashSet<Guid>();
            byte[] Read(string name, Asset asset)
            {
                if (asset.ArtifactId == Guid.Empty || !ids.Add(asset.ArtifactId)) throw new InvalidDataException();
                return ReadVerified(PathFor(name), asset.Bytes, asset.Sha256, files, limits.MaxFileBytes, token);
            }
            var timeline = JsonSerializer.Deserialize<Timeline>(Read("timeline.json", manifest.Timeline), CheckpointArchive.Json)
                ?? throw new InvalidDataException();
            var expected = source.Identity!;
            var pinned = expected.BuildId.StartsWith("sha256-", StringComparison.Ordinal) ? expected.BuildId[7..] : null;
            if (Hash(pinned) && source.BuildSha256 is not null && source.BuildSha256 != pinned)
                throw new InvalidDataException();
            var buildHash = source.BuildSha256 ?? pinned;
            if (!Hash(buildHash) || timeline.Identity != new VideoIdentity(source.Run.RunId, expected.ScenarioId,
                expected.DefinitionVersion, expected.ScenarioSha256, expected.BuildId, expected.EnvironmentSha256, buildHash!))
                throw new InvalidDataException();
            if (timeline.SchemaVersion != 1 || timeline.ArtifactId != manifest.Timeline.ArtifactId ||
                timeline.Width is < 1 or > 8192 || timeline.Height is < 1 or > 8192 ||
                timeline.Width * timeline.Height > 16_777_216 || timeline.TimeBaseNumerator <= 0 ||
                timeline.TimeBaseDenominator <= 0 || timeline.Frames.Length is < 1 or > 36000) throw new InvalidDataException();
            var scenes = MatchScenes(points, timeline);
            T[] ReadTrack<T>(string name, Asset? asset, Func<T, (string Id, long RunUs, bool Valid)> check)
            {
                if (asset is null) return [];
                var track = JsonSerializer.Deserialize<Track<T>>(Read(name, asset), CheckpointArchive.Json)
                    ?? throw new InvalidDataException();
                if (track.SchemaVersion != 1 || track.ArtifactId != asset.ArtifactId || track.Identity != timeline.Identity ||
                    track.Timeline != manifest.Timeline || track.Entries.Length > 8192) throw new InvalidDataException();
                long previous = -1;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in track.Entries)
                {
                    if (item is null) throw new InvalidDataException();
                    var (id, runUs, valid) = check(item);
                    if (!valid || !Token(id) || !seen.Add(id) || runUs is < 0 or > MaxTimeUs || runUs < previous)
                        throw new InvalidDataException();
                    previous = runUs;
                }
                return track.Entries;
            }
            var actions = ReadTrack<ReviewAction>("actions.json", manifest.Actions,
                a => (a.Id, a.RunUs, a.Kind is "action" or "event" && Token(a.Name)));
            var states = ReadTrack<ReviewState>("states.json", manifest.States,
                s => (s.Id, s.RunUs, s.Values.Count is > 0 and <= 128 && s.Values.All(p => Token(p.Key) && PublicValue(p.Value))));
            var bytes = Read("movie." + manifest.Format, timeline.Video);
            // A matching digest alone must not make arbitrary local content a movie.
            // Actual codec support and decoding remain the browser's responsibility.
            if (bytes.Length < 12 || (manifest.Format == "webm"
                ? bytes is not [0x1a, 0x45, 0xdf, 0xa3, ..]
                : !bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8))) throw new InvalidDataException();
            var actionRefs = new Dictionary<string, long>(StringComparer.Ordinal);
            var stateRefs = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var point in points)
            {
                var evidence = point.Evidence;
                if (evidence.Initial is { } initial) Reference(initial);
                foreach (var item in evidence.Reaches) Reference(item);
            }
            void Reference(Execution.CheckpointReach reach)
            {
                var time = reach.RunElapsed.Ticks / 10;
                if (reach.PreviousActionNumber is { } action)
                {
                    var id = FormattableString.Invariant($"action-{action}");
                    actionRefs[id] = Math.Max(actionRefs.GetValueOrDefault(id), time);
                }
                foreach (var id in reach.TraceObservationIds)
                    stateRefs[id] = Math.Max(stateRefs.GetValueOrDefault(id), time);
            }
            return new(manifest.State, "video/" + manifest.Format, timeline.Video.Sha256, scenes,
                actions.Where(a => a.Kind == "action" && actionRefs.TryGetValue(a.Id, out var at) && a.RunUs <= at).ToArray(),
                states.Where(s => stateRefs.TryGetValue(s.Id, out var at) && s.RunUs <= at).ToArray())
                { Content = includeVideo ? bytes : null };
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        { return new(found ? "Missing" : "NotRecorded"); }
        catch (Exception e) when (ReadFailure(e)) { return new("Unreadable"); }
    }

    private static bool PublicValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.Number => value.TryGetDouble(out var n) && Math.Abs(n) <= 9007199254740991,
        JsonValueKind.String => Token(value.GetString()),
        _ => false
    };

    private static ReviewScene[] MatchScenes(ReviewedCheckpoint[] points, Timeline timeline)
    {
        // Only a measured frame or an interval bounded by two adjacent measured
        // frames is navigable. Never interpolate across missing samples or a gap.
        var frames = timeline.Frames;
        var media = new long[frames.Length];
        var observed = new SortedList<long, int>();
        long previous = -1;
        for (int i = 0; i < frames.Length; i++)
        {
            var frame = frames[i] ?? throw new InvalidDataException();
            var us = ((Int128)frame.Pts * timeline.TimeBaseNumerator * 1_000_000 +
                timeline.TimeBaseDenominator / 2) / timeline.TimeBaseDenominator;
            if (frame.Number != i || frame.Pts < 0 || us > MaxTimeUs || i > 0 && us <= media[i - 1])
                throw new InvalidDataException();
            media[i] = (long)us;
            if (frame.RunUs is not { } at) continue;
            if (at <= previous || at > MaxTimeUs) throw new InvalidDataException();
            // A reach one tick past a measured frame may already be in a gap.
            previous = at; observed.Add(at * TimeSpan.TicksPerMicrosecond, i);
        }
        var times = observed.Keys.ToArray();
        var scenes = new List<ReviewScene>();
        foreach (var point in points)
        {
            if (point.Label.Id.Length == 0) continue;
            var evidence = point.Evidence;
            if (evidence.Initial is { } initial) Match(initial, 0);
            for (int i = 0; i < evidence.Reaches.Count; i++) Match(evidence.Reaches[i], i + 1);

            void Match(Execution.CheckpointReach reach, int occurrence)
            {
                if (reach.UsesConfirmationTime) return;
                long ticks = reach.RunElapsed.Ticks;
                var position = Array.BinarySearch(times, ticks);
                if (position < 0)
                {
                    position = ~position - 1;
                    if (position < 0 || position + 1 >= times.Length ||
                        observed.Values[position + 1] != observed.Values[position] + 1 ||
                        frames[observed.Values[position + 1]].GapBefore) return;
                }
                var index = observed.Values[position];
                scenes.Add(new(point.Label.Id, occurrence, index, media[index],
                    (times[position] - ticks) / (decimal)TimeSpan.TicksPerMicrosecond));
            }
        }
        return scenes.ToArray();
    }
}
