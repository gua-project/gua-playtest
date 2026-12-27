using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Execution;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class CheckpointReportTests
{
    // Container header for storage tests only. The live-choice smoke decodes
    // the actual H.264 samples and independently checks their presentation order.
    private static VideoBundle Example(RunArtifactStore store, RunIdentity identity) => Example(store, identity, 16);
    private static VideoBundle Example(RunArtifactStore store, RunIdentity identity, int size)
    {
        var bytes = new byte[size];
        "\0\0\0\u0010ftypisom0000"u8.CopyTo(bytes);
        var movie = new EncodedMovie(bytes, 320, 240, 1, 1000,
            [new(0, 0, 0), new(1, 30, 30030), new(2, 80, 80020), new(3, 148, 148035, true)], 160000);
        return VideoBundle.Create(VideoIdentity.From(store.RunId, identity, Build[7..]), movie,
            [new("start", 0, "event", "running"), new("action-1", 50000, "action", "click.box"),
             new("action-2", 130000, "action", "click.done"), new("stop", 160000, "event", "primary-confirmed")],
            [new("state-3", 75000, new() { ["box.visible"] = JsonSerializer.SerializeToElement(true) })],
            160000, "FrameGap", Limits);
    }

    [Theory]
    [InlineData(126, 1, true)]
    [InlineData(127, 1, false)]
    [InlineData(126, 10, false)]
    [InlineData(125, 10, true)]
    public void SyncKeyUsesTheActualOccurrenceWithinThePublicIdLimit(int length, int occurrence, bool fits)
    {
        var id = new string('a', length);
        var scene = new ReviewScene(id, occurrence, 0, 0, 0);
        Assert.Equal(fits ? FormattableString.Invariant($"{id}.{occurrence}") : null, scene.SyncKey);
    }

    [Fact]
    public void TailOnlyExtendsThroughAContiguousStop()
    {
        Assert.Equal(0, PlayerVideoRecorder.TrailingGapUs(50, 375050));
        Assert.Equal(375001, PlayerVideoRecorder.TrailingGapUs(50, 375051));
        Assert.Equal(0, PlayerVideoRecorder.TrailingGapUs(null, 470000));
        Assert.Equal(0, PlayerVideoRecorder.TrailingGapUs(470000, null));
    }

    [Theory]
    [InlineData(false, false, 0, 250)]
    [InlineData(true, false, 250000, 1)]
    [InlineData(true, true, 0, 250)]
    public async Task ShortCaptureLossIsDistinctFromNormalStopAndRecovery(bool missed, bool recovered,
        long expectedGap, long expectedLastMs)
    {
        const long last = 1_000_000, end = 1_250_000;
        var gap = PlayerVideoRecorder.TrailingGapUs(last, end, missed && !recovered);
        Assert.Equal(expectedGap, gap);
        var tail = FfmpegVideoEncoder.LastSampleMilliseconds(last, end - gap);
        Assert.Equal(expectedLastMs, tail);
        var store = Save(recording: (s, id) =>
        {
            var movie = new EncodedMovie(Example(s, id).Files["movie.mp4"], 320, 240, 1, 1000,
                [new(0, 0, 875000), new(1, 125, last, recovered)], 125000 + tail * 1000);
            return VideoBundle.Create(VideoIdentity.From(s.RunId, id, Build[7..]), movie,
                [new("action-1", 1125000, "action", "click.box"), new("stop", end, "event", "primary-confirmed")],
                [], end, missed ? "FrameUnavailable" : null, Limits, gap);
        });
        var (code, text) = await Report(true, "--run", store.DirectoryPath, "--allow-root", root, "--video-frames", "all");
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(text);
        var report = json.RootElement.GetProperty("details");
        var media = report.GetProperty("media");
        Assert.Equal(expectedGap, media.GetProperty("trailingGapUs").GetInt64());
        Assert.Equal(125000 + expectedLastMs * 1000, media.GetProperty("durationUs").GetInt64());
        Assert.Equal(recovered ? 1 : 0, media.GetProperty("gapCount").GetInt32());
        Assert.All(report.GetProperty("interval").GetProperty("actions").EnumerateArray(), item =>
            Assert.Equal(JsonValueKind.Null, item.GetProperty("frame").ValueKind));
        var dest = Directory.CreateDirectory(Path.Combine(root, "qa")).FullName;
        string[] args = ["--run", store.DirectoryPath, "--allow-root", root, "--qa-video"];
        var preview = await Report(true, [..args, "preview"]);
        Assert.Equal(0, preview.Exit);
        using var approval = JsonDocument.Parse(preview.Text);
        var digest = approval.RootElement.GetProperty("details").GetProperty("approvalSha256").GetString()!;
        Assert.Equal(0, (await Report(true, [..args, digest, "--qa-output-root", dest, "--approve-sharing",
            store.RunId, "--reviewed-for-secrets"])).Exit);
        var path = Path.Combine(dest, store.RunId, "completion.json");
        using var copy = JsonDocument.Parse(File.ReadAllBytes(path));
        var receipt = copy.RootElement.GetProperty("video");
        Assert.Equal(expectedGap > 0, receipt.TryGetProperty("trailingGapUs", out var received));
        if (expectedGap > 0)
        {
            Assert.Equal(expectedGap, received.GetInt64());
            var saved = Path.Combine(store.DirectoryPath, "completion.json");
            var metadata = JsonNode.Parse(File.ReadAllBytes(saved))!;
            metadata["video"]!["trailingGapUs"] = expectedGap + 1;
            File.WriteAllText(saved, metadata.ToJsonString());
            Assert.Equal("Unreadable", (await Review(store)).Video.State);
            Assert.True(metadata["video"]!.AsObject().Remove("trailingGapUs"));
            File.WriteAllText(saved, metadata.ToJsonString());
            Assert.Equal(expectedGap, (await Review(store)).Video.Binding!.TrailingGapUs);
        }
    }

    [Fact]
    public async Task WrittenVfrTimelinePreservesMeasuredOffsetsAndDoesNotInferAcrossGaps()
    {
        var store = Save(recording: Example);
        var detail = await Review(store);
        Assert.Equal("Partial", detail.Video.State);
        Assert.Equal("FrameGap", detail.Video.Reason);
        Assert.Equal(160000, detail.Video.Binding!.DurationUs);
        Assert.False(detail.Video.Timeline!.HasAudio);
        Assert.Equal(store.Video!.Sha256, detail.Video.ManifestSha256);
        var all = VideoInterval.Select(detail.Video, "all");
        Assert.Equal([0L, 30, 80, 148], all.Frames.Select(f => f.Pts));
        Assert.Equal([0, 1, null, null], all.Actions.Select(a => a.Frame));
        Assert.Equal([0L, 19970L, null, null], all.Actions.Select(a => a.OffsetUs));
        Assert.Equal(44970, Assert.Single(all.States).OffsetUs);
        Assert.Contains(all.Checkpoints, s => s.SyncKey == "B.0" && s.Frame == 0);
        Assert.Contains(all.Checkpoints, s => s.SyncKey == "A.1" && s.Frame == 1 && s.OffsetUs == -44970m);
        Assert.DoesNotContain(all.Checkpoints, s => s.SyncKey == "A.2");
        var slice = VideoInterval.Select(detail.Video, "2..3");
        Assert.Null(Assert.Single(slice.Actions).Frame);
        Assert.True(slice.Frames[^1].GapBefore);
        Assert.Empty(slice.Checkpoints);
        var (code, text) = await Report(true, "--run", store.DirectoryPath, "--allow-root", root, "--video-frames", "1..1");
        Assert.Equal(0, code);
        using var json = JsonDocument.Parse(text);
        var evidence = json.RootElement.GetProperty("details").GetProperty("interval");
        Assert.Equal(30030, Assert.Single(evidence.GetProperty("frames").EnumerateArray()).GetProperty("runUs").GetInt64());
        Assert.Equal(19970, Assert.Single(evidence.GetProperty("actions").EnumerateArray()).GetProperty("offsetUs").GetInt64());
        Assert.DoesNotContain("click.done", text);
        Assert.DoesNotContain("private-echo", text);
        foreach (var range in new[] { "0..4", "-1..1", "1..0", "0.1", "0..1..2", "1.. +2" })
            Assert.Equal(2, (await Report(true, "--run", store.DirectoryPath, "--allow-root", root, "--video-frames", range)).Exit);
    }

    [Theory]
    [InlineData("completion.json")]
    [InlineData("result.json")]
    public async Task VideoReceiptIsVisibleOnlyAfterCompletionPublishes(string collision)
    {
        var store = Save(recording: Example, existingSummary: collision);
        Assert.Equal("prior", File.ReadAllText(Path.Combine(store.DirectoryPath, collision)));
        var movie = Path.Combine(store.DirectoryPath, "video", "manifest.json");
        Assert.True(File.Exists(movie));
        if (collision == "completion.json")
        {
            Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "result.json")));
            Assert.Equal("SaveFailed", store.Video!.State);
            Assert.Null(store.Video.Sha256);
        }
        else
        {
            Assert.Equal("Partial", store.Video!.State);
            Assert.Equal(Hash(File.ReadAllBytes(movie)), store.Video.Sha256);
        }
        Assert.Equal(2, (await Report(true, "--run", store.DirectoryPath, "--allow-root", root, "--qa-video", "preview")).Exit);
    }

    [Fact]
    public async Task NewRunsNeverTreatAnUnsealedVideoAsALegacyRecording()
    {
        var store = Save(recording: Example);
        var run = Path.Combine(store.DirectoryPath, "run.json");
        var metadata = JsonNode.Parse(File.ReadAllBytes(run))!;
        var settings = metadata["settings"]!.AsArray();
        settings.Add(new JsonObject { ["name"] = "recordVideo", ["value"] = "true", ["source"] = "explicit-command" });
        File.WriteAllText(run, metadata.ToJsonString());
        Assert.Equal("Partial", (await Review(store)).Video.State);
        var completion = Path.Combine(store.DirectoryPath, "completion.json");
        var receipt = JsonNode.Parse(File.ReadAllBytes(completion))!.AsObject();
        Assert.True(receipt.Remove("video"));
        File.WriteAllText(completion, receipt.ToJsonString());
        var read = await Review(store);
        Assert.Equal("Missing", read.Video.State);
        Assert.Null(read.Video.Content);
        Assert.Equal("Passed", read.Run.State);
        Assert.Equal("Saved", read.CheckpointState);
        settings[^1]!["value"] = "false";
        File.WriteAllText(run, metadata.ToJsonString());
        Assert.Equal("NotRequested", (await Review(store)).Video.State);
        settings.Add(settings[^1]!.DeepClone());
        File.WriteAllText(run, metadata.ToJsonString());
        Assert.Equal("Unreadable", (await Review(store)).Video.State);
    }

    [Fact]
    public async Task ManifestOrAssetReplacementCannotSubstituteAnotherRecording()
    {
        foreach (var name in new[] { "manifest.json", "timeline.json", "movie.mp4", "actions.json", "states.json" })
        {
            var store = Save(recording: Example);
            var source = Path.Combine(store.DirectoryPath, "video", name);
            var bytes = File.ReadAllBytes(source);
            if (name == "manifest.json")
            {
                var json = JsonNode.Parse(bytes)!;
                json["durationUs"] = 161000;
                File.WriteAllText(source, json.ToJsonString());
            }
            else { bytes[^1] ^= 1; File.WriteAllBytes(source, bytes); }
            var review = await Review(store);
            Assert.Equal("Passed", review.Run.State);
            Assert.Equal("Saved", review.CheckpointState);
            Assert.Equal("Unreadable", review.Video.State);
            Assert.Null(review.Video.Content);
            Assert.Equal(2, (await Report(true, "--run", store.DirectoryPath, "--allow-root", root, "--qa-video", "preview")).Exit);
        }
    }

    [Theory]
    [InlineData("collision")]
    [InlineData("limit")]
    [InlineData("other-build")]
    [InlineData("bytes-changed")]
    public async Task OptionalVideoCannotReplaceArtifactsOrConsumeTheResultReservation(string problem)
    {
        var store = Save(recording: (s, id) =>
        {
            if (problem == "collision")
            {
                var dir = Directory.CreateDirectory(Path.Combine(s.DirectoryPath, "video"));
                File.WriteAllText(Path.Combine(dir.FullName, "movie.mp4"), "prior");
            }
            var bundle = Example(s, problem == "other-build" ? id with { BuildId = "different" } : id,
                problem == "limit" ? 65536 : 16);
            if (problem == "bytes-changed") bundle.Files["movie.mp4"][^1] ^= 1;
            return bundle;
        }, limits: problem == "limit" ? new(65536, 65536, 10000, 4096) : Limits);
        var review = await Review(store);
        Assert.Equal("Passed", review.Run.State);
        Assert.Equal("Saved", review.CheckpointState);
        Assert.Equal("SaveFailed", review.Video.State);
        Assert.Null(review.Video.Content);
        Assert.True(review.Run.Result!.PostProcessing.Complete);
        Assert.Empty(Directory.EnumerateDirectories(store.DirectoryPath, ".video-pending-*"));
        if (problem == "collision") Assert.Equal("prior", File.ReadAllText(Path.Combine(store.DirectoryPath, "video", "movie.mp4")));
        else Assert.False(Directory.Exists(Path.Combine(store.DirectoryPath, "video")));
    }

    [Theory]
    [InlineData("Unsupported", "PlayerLaunchRequired")]
    [InlineData("CaptureFailed", "SourceUnavailable")]
    [InlineData("SaveFailed", "EncodingFailed")]
    public async Task CaptureStopsWithAnExplicitReasonAndNoDummyMovie(string state, string reason)
    {
        var store = Save(recording: (s, _) => VideoBundle.Failure(s.RunId, state, reason));
        var review = await Review(store);
        Assert.Equal(state, review.Video.State);
        Assert.Equal(reason, review.Video.Reason);
        Assert.Null(review.Video.Content);
        Assert.Equal("manifest.json", Path.GetFileName(Assert.Single(Directory.GetFiles(Path.Combine(store.DirectoryPath, "video")))));
        Assert.Equal("Saved", review.CheckpointState);
        Assert.Equal("Passed", review.Run.State);
    }

    [Fact]
    public async Task HandoffRequiresSeparateReviewOfTheSameRunContentAndCheckpointSelection()
    {
        var store = Save(recording: Example);
        var dest = Directory.CreateDirectory(Path.Combine(root, "qa")).FullName;
        var resultFile = Path.Combine(store.DirectoryPath, "result.json");
        var original = File.ReadAllBytes(resultFile);
        Task<(int Exit, string Text)> Invoke(params string[] args) =>
            Report(true, ["--allow-root", root, "--run", store.DirectoryPath, "--qa-video", ..args]);
        var (code, text) = await Invoke("preview", "--qa-checkpoint", "A");
        Assert.Equal(0, code);
        Assert.Empty(Directory.EnumerateFileSystemEntries(dest));
        using var preview = JsonDocument.Parse(text);
        var details = preview.RootElement.GetProperty("details");
        var hash = details.GetProperty("approvalSha256").GetString()!;
        Assert.Equal("NotApproved", details.GetProperty("sharing").GetString());
        Assert.Equal(8, details.GetProperty("files").GetArrayLength());
        string[] approved = [hash, "--qa-output-root", dest, "--approve-sharing", store.RunId, "--reviewed-for-secrets"];
        Assert.Equal(2, (await Invoke(hash)).Exit);
        Assert.Equal(2, (await Invoke(approved)).Exit);
        Assert.Equal(2, (await Invoke([..approved, "--qa-checkpoint", "B"])).Exit);
        Assert.Equal(2, (await Invoke([..approved[..^1], "--qa-checkpoint", "A"])).Exit);
        Assert.Equal(2, (await Invoke([..approved[..4], "other", "--reviewed-for-secrets", "--qa-checkpoint", "A"])).Exit);
        var copy = Path.Combine(dest, store.RunId);
        string[] options = [..approved, "--qa-checkpoint", "A"];
        File.AppendAllText(resultFile, " ");
        Assert.Equal(2, (await Invoke(options)).Exit);
        Assert.False(Directory.Exists(copy));
        File.WriteAllBytes(resultFile, original);
        var prepared = await Invoke(options);
        Assert.Equal(0, prepared.Exit);
        Assert.Contains("PreparedForQA", prepared.Text);
        Assert.Contains("NotSent", prepared.Text);
        Assert.Contains("A.1", prepared.Text);
        Assert.DoesNotContain("A.2", prepared.Text);
        Assert.DoesNotContain("宝箱", prepared.Text);
        Assert.DoesNotContain("private-echo", prepared.Text);
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(copy, "artifacts.json")));
        Assert.Equal(8, manifest.RootElement.GetArrayLength());
        foreach (var entry in manifest.RootElement.EnumerateArray())
        {
            var data = File.ReadAllBytes(Path.Combine(copy, entry.GetProperty("path").GetString()!));
            Assert.Equal(entry.GetProperty("sha256").GetString(), Hash(data));
            Assert.Equal(entry.GetProperty("bytes").GetInt32(), data.Length);
        }
        Assert.Equal(10, Directory.GetFiles(copy, "*", SearchOption.AllDirectories).Length);
        using var progress = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(copy, "playtest-progress.json")));
        using var response = JsonDocument.Parse(prepared.Text);
        Assert.True(JsonElement.DeepEquals(response.RootElement.GetProperty("details").GetProperty("playtestProgress"),
            progress.RootElement));
        Assert.Equal("A", Assert.Single(progress.RootElement.GetProperty("checkpoints").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(2, (await Invoke(options)).Exit);
        Assert.Equal(original, File.ReadAllBytes(resultFile));
        Assert.False(File.Exists(Path.Combine(store.DirectoryPath, "artifacts.json")));
    }

    [Fact]
    public void PlayerPngDropsAncillaryDataAndRejectsMalformedFrames()
    {
        byte[] Chunk(string type, byte[] bytes)
        {
            var result = new byte[bytes.Length + 12];
            BinaryPrimitives.WriteInt32BigEndian(result, bytes.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(result, 4);
            bytes.CopyTo(result, 8);
            return result;
        }
        byte[] signature = [137,80,78,71,13,10,26,10];
        var header = Chunk("IHDR", [0,0,0,1,0,0,0,1,8,2,0,0,0]);
        byte[] tail = [..Chunk("IDAT", [1,2,3]), ..Chunk("IEND", [])];
        var privateText = Chunk("tEXt", "PRIVATE"u8.ToArray());
        Assert.Equal(signature.Concat(header).Concat(tail), FfmpegVideoEncoder.PixelsOnly([..signature, ..header, ..privateText, ..tail]));
        Assert.Throws<InvalidDataException>(() => FfmpegVideoEncoder.PixelsOnly([..signature, ..header, ..tail, 0]));
        Assert.Throws<InvalidDataException>(() => FfmpegVideoEncoder.PixelsOnly([..signature, ..header, ..Chunk("acTL", []), ..tail]));
        header[8] = 1;
        Assert.Throws<InvalidDataException>(() => FfmpegVideoEncoder.PixelsOnly([..signature, ..header, ..tail]));
    }

    [Fact]
    public void OptionalDispatchHistoryNeverGuessesAnOverwrittenOrUnconfirmedTime()
    {
        var budget = new RunBudget(new(Ms(100), Ms(100), Ms(100), Ms(100), Ms(100), Ms(100), 100, 10, 2, 32), false);
        budget.TrackDispatchTimes();
        var group = budget.Reserve(34)!;
        for (int i = 0; i < 33; i++) group.BeginDispatch(i, Ms(i + 1));
        group.RecordUnconfirmedSend(33);
        Assert.Null(budget.FrozenDispatchTime(2));
        budget.Settle();
        Assert.Null(budget.FrozenDispatchTime(2));
        Assert.Equal(Ms(3), budget.FrozenDispatchTime(3));
        Assert.Null(budget.FrozenDispatchTime(34));
        Assert.Throws<InvalidOperationException>(budget.TrackDispatchTimes);
    }
}
