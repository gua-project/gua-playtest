using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class CheckpointReportTests
{
    // Synthetic container header only. The browser harness separately decodes a real WebM.
    private static byte[] AddVideo(RunArtifactStore store, string problem = "")
    {
        var dir = Directory.CreateDirectory(Path.Combine(store.DirectoryPath, "video")).FullName;
        string PathFor(string name) => Path.Combine(dir, name);
        object Write(string file, Guid artifactId, byte[] bytes)
        {
            File.WriteAllBytes(PathFor(file), bytes);
            return new { artifactId, bytes = bytes.Length, sha256 = Hash(bytes) };
        }
        byte[] Encode(object value) => JsonSerializer.SerializeToUtf8Bytes(value, JsonSerializerOptions.Web);
        var runId = store.RunId;
        if (problem is "Unsupported" or "NotRequested" or "SaveFailed" or "CaptureFailed")
        {
            File.WriteAllBytes(PathFor("manifest.json"), Encode(new { schemaVersion = 1, runId, state = problem }));
            return [];
        }
        var hash = new string('f', 64);
        var identity = new
        {
            runId = problem == "other-run" ? "anotherRun" : runId,
            scenarioId = problem == "scenario" ? "other" : "chests",
            definitionVersion = problem == "version" ? "v2" : "v1",
            scenarioSha256 = problem == "hash" ? hash : Hash(Scenario("宝箱回収")),
            buildId = problem == "build" ? "other" : Build,
            environmentSha256 = problem == "environment" ? hash : EnvironmentHash,
            buildSha256 = problem == "image" ? hash : Build[7..]
        };
        var movie = new byte[problem == "large" ? 1024 * 1024 + 1 : 64];
        if (problem != "format") new byte[] {0x1a,0x45,0xdf,0xa3}.CopyTo(movie,0);
        var videoId = Guid.NewGuid();
        var video = Write("movie.webm", videoId, movie);
        var timelineId = Guid.NewGuid();
        var timeline = Write("timeline.json", timelineId, Encode(new
        {
            schemaVersion = 1, artifactId = problem == "timeline-id" ? videoId : timelineId,
            identity, video, width = 320, height = 240,
            timeBaseNumerator = 1, timeBaseDenominator = problem == "time-base" ? 0 : 1000,
            frames = new object[]
            {
                new { number = 0, pts = 0, runUs = 0 },
                new { number = 1, pts = 30, runUs = 40000 },
                new { number = 2, pts = problem == "pts" ? 30 : 70, runUs = problem == "clock" ? 39999 : 80000,
                    gapBefore = problem == "gap" },
                new { number = 3, pts = 100, runUs = (int?)null },
                new { number = problem == "frame" ? 5 : 4, pts = 150, runUs = 145000, gapBefore = true }
            }
        }));
        var actionId = problem == "reused-id" ? videoId : Guid.NewGuid();
        var actions = Write("actions.json", actionId, Encode(new
        {
            schemaVersion = 1, artifactId = actionId, identity, timeline = problem == "other-track" ? video : timeline,
            entries = new[]
            {
                new { id = "action-1", runUs = 50000, kind = "action", name = "open" },
                new { id = "action-2", runUs = 136000, kind = "action", name = "future" }
            }
        }));
        var stateId = Guid.NewGuid();
        var states = Write("states.json", stateId, Encode(new
        {
            schemaVersion = 1, artifactId = stateId, identity, timeline,
            entries = new object[]
            {
                new { id = "state-3", runUs = 75000, values = new { gems = 1 } },
                new { id = "unrelated", runUs = 90000, values = new { coins = problem == "html" ? Injection : "unrelated" } }
            }
        }));
        File.WriteAllBytes(PathFor("manifest.json"), Encode(new { schemaVersion = 1, runId, format = "webm",
            state = problem == "partial" ? "Partial" : "Saved", timeline, actions, states }));
        if (problem == "changed") File.WriteAllBytes(PathFor("movie.webm"), new byte[movie.Length]);
        if (problem == "missing") File.Delete(PathFor("timeline.json"));
        return movie;
    }

    [Fact]
    public async Task OnlyAdjacentMeasuredFramesCanResolveAnOccurrenceAndItsMatchingReferences()
    {
        var store = Save();
        var bytes = AddVideo(store);
        var detail = await Review(store);
        Assert.Equal("Saved", detail.Video.State);
        Assert.Equal("video/webm", detail.Video.Mime);
        Assert.Equal(bytes, detail.Video.Content);
        Assert.NotNull(detail.Video.Scenes);
        Assert.Equal([new ReviewScene("A",1,1,30000,-35000), new ReviewScene("B",0,0,0,0),
            new ReviewScene("C",1,1,30000,0)], detail.Video.Scenes);
        Assert.Equal("open", Assert.Single(detail.Video.Actions!).Name);
        Assert.Equal(1, Assert.Single(detail.Video.States!).Values["gems"].GetInt32());
        AddVideo(store, "gap");
        Assert.DoesNotContain((await Review(store)).Video.Scenes!, s => s.CheckpointId == "A");
        var evidence = Evidence();
        var reaches = evidence[0].Reaches.ToArray();
        reaches[0] = reaches[0] with { UsesConfirmationTime = true };
        evidence[0] = evidence[0] with { Reaches = reaches };
        store = Save(evidence);
        AddVideo(store, "partial");
        var partial = await Review(store);
        Assert.Equal("Partial", partial.Video.State);
        Assert.DoesNotContain(partial.Video.Scenes!, s => s.CheckpointId == "A");
    }

    [Theory]
    [InlineData(400000, "gap", 1)]
    [InlineData(400001, "gap", null)]
    [InlineData(400001, "", 1)]
    [InlineData(1450000, "", 4)]
    [InlineData(1450001, "", null)]
    public async Task SeekChecksOriginalTicksBeforeRoundingToMicroseconds(long ticks, string problem, int? frame)
    {
        var evidence = Evidence();
        var a = evidence[0];
        var time = TimeSpan.FromTicks(ticks);
        var index = ticks < 1000000 ? 0 : 1;
        var reaches = a.Reaches.ToArray();
        reaches[index] = reaches[index] with { RunElapsed = time, ConditionElapsed = time };
        evidence[0] = a with { Reaches = reaches, FirstConfirmedAt = reaches[0].RunElapsed, LastConfirmedAt = reaches[1].RunElapsed };
        var store = Save(evidence);
        AddVideo(store, problem);
        var detail = await Review(store);
        Assert.Equal("Saved", detail.CheckpointState);
        Assert.Equal("Saved", detail.Video.State);
        var scene = detail.Video.Scenes!.SingleOrDefault(s => s.CheckpointId == "A" && s.Occurrence == index + 1);
        Assert.Equal(frame, scene?.Frame);
        if (scene is not null) Assert.Equal(ticks == 400001 ? -0.1m : 0m, scene.OffsetUs);
    }

    [Theory]
    [InlineData("other-run")]
    [InlineData("scenario")]
    [InlineData("version")]
    [InlineData("hash")]
    [InlineData("build")]
    [InlineData("environment")]
    [InlineData("image")]
    [InlineData("timeline-id")]
    [InlineData("pts")]
    [InlineData("clock")]
    [InlineData("time-base")]
    [InlineData("frame")]
    [InlineData("reused-id")]
    [InlineData("other-track")]
    [InlineData("html")]
    [InlineData("changed")]
    [InlineData("format")]
    [InlineData("missing","Missing")]
    [InlineData("NotRequested","NotRequested")]
    [InlineData("CaptureFailed","CaptureFailed")]
    [InlineData("SaveFailed","SaveFailed")]
    [InlineData("Unsupported","Unsupported")]
    public async Task MissingOrUntrustedVideoCannotLinkToCheckpointsOrChangeResults(string problem, string expected = "Unreadable")
    {
        var store = Save();
        AddVideo(store,problem);
        var review = await Review(store);
        Assert.Equal(expected, review.Video.State);
        Assert.Null(review.Video.Content);
        Assert.Null(review.Video.Mime);
        Assert.Null(review.Video.Scenes);
        Assert.Equal("Saved", review.CheckpointState);
        Assert.Equal("Passed", review.Run.State);
    }

    [Fact]
    public async Task PrivateFilesRefuseHardLinksAndRespectTheReaderBudget()
    {
        var store = Save();
        AddVideo(store, "large");
        var index = new DashboardIndex(Registry, [Runs], [root]);
        var key = Assert.Single((await index.ReadAsync()).Runs).Key;
        Assert.Equal("Unreadable", index.ReadReview(key,true,default).Video.State);
        Assert.Equal("Saved", (await Review(store)).Video.State);
        DashboardTests.CreateHardLink(Path.Combine(root,"alias"),Path.Combine(store.DirectoryPath,"video","movie.webm"));
        Assert.Equal("Unreadable", (await Review(store)).Video.State);
        DashboardTests.CreateHardLink(Path.Combine(root,"second"),Path.Combine(store.DirectoryPath,"checkpoints.json"));
        Assert.Equal("Unreadable", (await Review(store)).CheckpointState);
    }

    [Fact]
    public async Task DashboardServesOnlyTheExpectedVideoAndRechecksItsBytes()
    {
        var store = Save();
        var movie = AddVideo(store);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var ready = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var server = DashboardApplication.RunAsync(new(Registry, [Runs], [root]), port, uri => ready.SetResult(uri), stop.Token);
        try
        {
            using var client = new HttpClient { BaseAddress = await ready.Task.WaitAsync(stop.Token) };
            var snapshot = await client.GetStringAsync("/api/snapshot");
            Assert.DoesNotContain("video",snapshot);
            using var index = JsonDocument.Parse(snapshot);
            var key = index.RootElement.GetProperty("runs")[0].GetProperty("key").GetString();
            var detail = await client.GetStringAsync("/api/runs/" + key);
            using var body = JsonDocument.Parse(detail);
            var url = body.RootElement.GetProperty("video").GetProperty("url").GetString()!;
            Assert.Equal($"/video/{key}/{Hash(movie)}",url);
            Assert.DoesNotContain("unrelated",detail);
            Assert.DoesNotContain("future",detail);
            using var response = await client.GetAsync(url);
            Assert.Equal("video/webm",response.Content.Headers.ContentType!.MediaType);
            Assert.Equal(movie,await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(HttpStatusCode.Forbidden,(await client.PostAsync(url,null)).StatusCode);
            using var cross = new HttpRequestMessage(HttpMethod.Get,url);
            cross.Headers.Add("Sec-Fetch-Site","same-site");
            Assert.Equal(HttpStatusCode.Forbidden,(await client.SendAsync(cross)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await client.GetAsync($"/video/{key}/other")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await client.GetAsync("/api/runs/unknown")).StatusCode);
            AddVideo(store,"changed");
            Assert.Equal(HttpStatusCode.Conflict,(await client.GetAsync(url)).StatusCode);
        }
        finally
        {
            await stop.CancelAsync();
            await server.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }
}
