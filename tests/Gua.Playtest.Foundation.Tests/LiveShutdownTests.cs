using System.Net;
using System.Net.Http.Json;
using Gua.Playtest.Planners.Live;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class LivePlannerTests
{
    // Intercept all HTTP locally. No real browser, subscription or API is used.
    private sealed class SessionHandler : HttpMessageHandler
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Created = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<string> Requests = [];
        public bool RejectHangup;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            var path = request.RequestUri!.AbsolutePath;
            Requests.Add(path);
            if (path == "/v1/live/sessions/late-id/hangup")
                return new(RejectHangup ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            Assert.Equal("/v1/live/sessions", path);
            Started.TrySetResult();
            await Created.Task.WaitAsync(token);
            return new(HttpStatusCode.Created) { Content = JsonContent.Create(new
            {
                session = new { id = "late-id" },
                transport = new { type = "webrtc", sdp = "v=0 m=video H264/90000" }
            }) };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cancellation_during_creation_releases_the_peer_and_only_recovers_an_id_for_hangup(
        bool lateId, bool failedHangup)
    {
        var handler = new SessionHandler { RejectHangup = failedHangup };
        var browser = new BrowserPeer();
        var profile = browser.Profile.FullName;
        var connection = new LiveConnection("local-test", handler, browser);
        using var stop = new CancellationTokenSource();
        var opening = connection.CreateSessionAsync(new { }, "offer", stop.Token);
        await handler.Started.Task.WaitAsync(Bound);
        stop.Cancel();
        Assert.False(Directory.Exists(profile));
        if (lateId) handler.Created.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opening.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal("Create", connection.Stage);
        Assert.Equal(lateId && !failedHangup, await connection.ReleaseAsync(false).WaitAsync(Bound));
        Assert.Equal(lateId ? ["/v1/live/sessions", "/v1/live/sessions/late-id/hangup"] : ["/v1/live/sessions"],
            handler.Requests.ToArray());
    }

    [Fact]
    public async Task Cleanup_owner_expiry_forces_one_immediate_transport_release_if_no_close_arrives()
    {
        var peer = new Peer { WithholdClose = true, FailedRelease = true };
        var planner = new LivePlanner(peer);
        var decision = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        peer.Propose();
        Assert.Equal(LiveStatus.Completed, (await decision.WaitAsync(Bound)).Status);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.DuringClose = () => sent.TrySetResult();
        var close = planner.BeginClose();
        await sent.Task.WaitAsync(Bound);
        using var deadline = new CancellationTokenSource();
        var release = planner.ReleaseAsync(deadline.Token);
        Assert.False(peer.Released.Task.IsCompleted);
        deadline.Cancel();
        Assert.True(peer.Released.Task.IsCompleted);
        Assert.False(await release.AsTask().WaitAsync(Bound));
        Assert.False(await close.WaitAsync(Bound));
        Assert.False(peer.Closed);
        Assert.Equal(1, peer.Releases);
        Assert.False(planner.Summary.ReleaseConfirmed);
        Assert.False(planner.MayDispatch(Input().DecisionRequestId));
        Assert.Single(peer.Sequence, item => item == "session.close");
    }
}
