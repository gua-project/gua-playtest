using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Live;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

[Collection("Preparation owner timing")]
public sealed partial class LivePlannerTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);
    private static LiveInput Input(int n = 1) =>
        new("test-run", $"request-{n}", $"obs-{n}", "Choose STAR.", ["left", "right"], 4 - n, 3 - n, 20000);
    private static readonly byte[] Image = [1, 2, 3];

    [Fact]
    public async Task BrowserReleaseDoesNotConfirmAPersistentlyLockedWindowsProfile()
    {
        if (!OperatingSystem.IsWindows()) return;
        var peer = new BrowserPeer();
        string directory = peer.Profile.FullName;
        try
        {
            using var locked = File.Create(Path.Combine(directory, "DIPS"));
            Assert.False(await peer.ReleaseAsync().WaitAsync(Bound));
            Assert.True(Directory.Exists(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task BrowserReleaseWaitsForDelayedWindowsProfileHandles()
    {
        var peer = new BrowserPeer();
        string directory = peer.Profile.FullName;
        try
        {
            Task<bool> release;
            using (File.Create(Path.Combine(directory, "DIPS")))
            {
                release = peer.ReleaseAsync();
                // A Chromium helper can keep files open after the main process exits.
                if (OperatingSystem.IsWindows()) await Task.Delay(650);
            }
            Assert.True(await release.WaitAsync(Bound));
            Assert.False(Directory.Exists(directory));
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }

    private sealed class Peer : ILiveConnection
    {
        private readonly Channel<JsonElement> incoming = Channel.CreateUnbounded<JsonElement>();
        private readonly Channel<bool> requests = Channel.CreateUnbounded<bool>();
        public readonly ConcurrentQueue<JsonElement> Sent = [];
        public readonly ConcurrentQueue<string> Sequence = [];
        public readonly TaskCompletionSource Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Lost = new();
        public CancellationToken Disconnected => Lost.Token;
        public string Stage => "Test";
        private bool connected;
        public Func<bool>? IsLost;
        public bool Connected => connected && IsLost?.Invoke() != true;
        public int Opens, Shows, Releases;
        public bool FailedClose, FailedRelease, StalledVideo, WrongUpdate, WithholdClose;
        public JsonElement Configuration;
        public bool? Closed;
        public Action? BeforeShow, DuringClose;
        public Task OpenAsync(object session, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Configuration = JsonSerializer.SerializeToElement(session);
            Opens++;
            connected = true;
            return Task.CompletedTask;
        }
        public Task<MediaSample> ShowAsync(byte[] png, CancellationToken token)
        {
            BeforeShow?.Invoke();
            token.ThrowIfCancellationRequested();
            Sequence.Enqueue("media");
            Shows++;
            return Task.FromResult(new MediaSample(StalledVideo ? 0 : 2 * Shows, 111 * Shows, "data:image/jpeg;base64,/9j/view"));
        }

        public Task SendAsync(object command, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var value = JsonSerializer.SerializeToElement(command);
            Sent.Enqueue(value);
            var type = value.Text("type")!;
            Sequence.Enqueue(type == "response.item.create" ? value.GetProperty("item").Text("type")! : type);
            if (type == "response.create") requests.Writer.TryWrite(true);
            if (type == "session.update")
                Push(new { type = "session.updated", client_event_id = WrongUpdate ? "stale" : value.Text("event_id") });
            if (type == "session.close")
            {
                if (FailedClose) throw new IOException("Private failure data");
                DuringClose?.Invoke();
                if (!WithholdClose) Push(new { type = "session.closed", usage = new { seconds = 30 } });
            }
            return Task.CompletedTask;
        }
        public async Task<JsonElement> ReceiveAsync(CancellationToken token) => await incoming.Reader.ReadAsync(token);
        public ValueTask StopVideoAsync(CancellationToken token)
        {
            Sequence.Enqueue("stop");
            return ValueTask.CompletedTask;
        }
        public Task<bool> ReleaseAsync(bool closed)
        {
            Closed = closed;
            connected = false;
            Releases++;
            Sequence.Enqueue("release");
            Released.TrySetResult();
            return Task.FromResult(!FailedRelease);
        }
        public void Push(object item) => incoming.Writer.TryWrite(JsonSerializer.SerializeToElement(item));
        public void Drop() { connected = false; incoming.Writer.TryComplete(new IOException("Private failure data")); }
        public async Task RequestedAsync() => await requests.Reader.ReadAsync().AsTask().WaitAsync(Bound);
        public void Event(object data, string owner = "delegation") =>
            Push(new { type = "response.event", delegation_id = owner, @event = data });
        public void Created(int n = 1, string owner = "delegation", bool? announce = null, string? announcedResponse = null)
        {
            if (announce ?? n == 1)
                Push(new { type = "session.delegation.created", delegation = new
                    { id = owner, target = "responses", response_id = announcedResponse ?? $"response-{n}" } });
            Event(new { type = "response.created", response = new { id = $"response-{n}" } }, owner);
        }
        public static string Arguments(int n) => JsonSerializer.Serialize(new
        {
            runId = Input().RunId, decisionRequestId = Input(n).DecisionRequestId,
            basedOnObservationId = Input(n).BasedOnObservationId, targetId = n == 3 ? "right" : "left"
        });
        public void Call(int n = 1, string? args = null, string owner = "delegation", string? callId = null,
            string name = "propose_click", string status = "completed") => Event(new
        {
            type = "response.output_item.done",
            item = new { type = "function_call", name, status, call_id = callId ?? $"call-{n}", arguments = args ?? Arguments(n) }
        }, owner);
        public void Completed(int n = 1, string status = "completed", object[]? output = null, string owner = "delegation") => Event(new
        {
            type = "response.completed",
            response = new
            {
                id = $"response-{n}", status, output = output ?? [],
                usage = new { input_tokens = 200, input_tokens_details = new { cached_tokens = 100 }, output_tokens = 30 }
            }
        }, owner);
        public void Propose(int n = 1) { Created(n); Call(n); Completed(n); }
        public JsonElement[] Items(string kind) => Sent.Where(e => e.Text("type") == "response.item.create")
            .Select(e => e.GetProperty("item")).Where(e => e.Text("type") == kind).ToArray();
        public string[] Results => Items("function_call_output").Select(item =>
            JsonElement.Parse(item.Text("output")!).Text("status")!).ToArray();
    }

    [Fact]
    public async Task Each_request_gets_one_correlated_decision_and_one_host_result_even_when_the_image_repeats()
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        for (var n = 1; n <= 3; ++n)
        {
            var request = Input(n);
            var deciding = planner.DecideAsync(request, Image, default);
            await peer.RequestedAsync();
            Assert.Equal(n - 1, peer.Results.Length);
            Assert.False(planner.MayDispatch(request.DecisionRequestId));
            peer.Push(new { type = "session.usage.updated", usage = new { seconds = 9 } });
            var owner = n == 3 ? "delegation-next" : "delegation";
            peer.Created(n, owner, announce: n != 2);
            peer.Event(new { type = "response.function_call_arguments.delta", delta = "untrusted" });
            peer.Call(n, owner: owner);
            Assert.False(deciding.IsCompleted);
            peer.Completed(n, owner: owner);
            var reply = await deciding.WaitAsync(Bound);
            Assert.Equal(LiveStatus.Completed, reply.Status);
            var parsed = PlannerExchange.Validate(reply.Decision!, "plannerDecision");
            Assert.True(parsed.IsValid);
            var proposal = Assert.IsType<PlannerDecisionDocument>(parsed.Document);
            Assert.Equal(request.RunId, proposal.RunId);
            Assert.Equal(request.DecisionRequestId, proposal.DecisionRequestId);
            Assert.Equal(request.BasedOnObservationId, proposal.BasedOnObservationId);
            Assert.Equal(n == 3 ? "right" : "left", proposal.Decision["action"]!["selector"]!["id"]!["value"]!.GetValue<string>());
            Assert.True(planner.MayDispatch(request.DecisionRequestId));
            var authorizations = 0;
            Assert.False(planner.BeginDispatch("different", () => authorizations++));
            Assert.True(planner.BeginDispatch(request.DecisionRequestId, () => authorizations++));
            Assert.False(planner.BeginDispatch(request.DecisionRequestId, () => authorizations++));
            Assert.Equal(1, authorizations);
            planner.RecordResult(request.DecisionRequestId, n == 3 ? LiveResult.Failed : LiveResult.Succeeded);
            planner.RecordResult(request.DecisionRequestId, LiveResult.Failed);
            Assert.False(planner.MayDispatch(request.DecisionRequestId));
        }
        var closing = planner.BeginClose();
        Assert.Same(closing, planner.BeginClose());
        Assert.True(await closing.WaitAsync(Bound));
        Assert.True(peer.Closed);
        Assert.Equal(1, peer.Opens);
        Assert.Equal(1, peer.Releases);
        Assert.Equal(3, peer.Shows);
        Assert.Equal(["Succeeded", "Succeeded", "Failed"], peer.Results);
        Assert.Equal(["call-1", "call-2", "call-3"], peer.Items("function_call_output").Select(item => item.Text("call_id")));
        Assert.Equal(["media", "session.instructions.append", "message", "response.create",
            "function_call_output", "session.update", "media", "session.instructions.append", "message", "response.create",
            "function_call_output", "session.update", "media", "session.instructions.append", "message", "response.create",
            "stop", "function_call_output", "session.close", "release"], peer.Sequence);
        Assert.Equal(3, planner.Summary.OutputsSent);
        Assert.Equal(new LiveUsage(30, true, .035m), planner.Summary.Live);
        Assert.Equal(new BackendUsage(3, 600, 300, 90, .0006525m), planner.Summary.Responses);
        Assert.Contains(Input().Objective, peer.Configuration.GetRawText(), StringComparison.Ordinal);
        Assert.False(peer.Configuration.GetProperty("store").GetBoolean());
        var settings = new[] { peer.Configuration }.Concat(peer.Sent.Where(e => e.Text("type") == "session.update")
            .Select(e => e.GetProperty("session"))).ToArray();
        Assert.Equal(3, settings.Length);
        for (var index = 0; index < settings.Length; index++)
        {
            Assert.Equal("responses", settings[index].GetProperty("delegation").Text("type"));
            var schema = settings[index].GetProperty("delegation").GetProperty("responses").GetProperty("tools")[0]
                .GetProperty("parameters").GetProperty("properties");
            Assert.Equal(Input().RunId, Assert.Single(schema.GetProperty("runId").GetProperty("enum").EnumerateArray()).GetString());
            Assert.Equal($"request-{index + 1}", Assert.Single(schema.GetProperty("decisionRequestId").GetProperty("enum").EnumerateArray()).GetString());
            Assert.Equal($"obs-{index + 1}", Assert.Single(schema.GetProperty("basedOnObservationId").GetProperty("enum").EnumerateArray()).GetString());
            Assert.Equal(["left", "right"], schema.GetProperty("targetId").GetProperty("enum").EnumerateArray().Select(v => v.GetString()));
        }
        Assert.All(peer.Sent.Where(x => x.Text("type") == "session.instructions.append"),
            msg => Assert.DoesNotContain("request-", msg.GetRawText(), StringComparison.Ordinal));
        var messages = peer.Items("message");
        for (var i = 0; i < 3; i++)
        {
            var content = messages[i].GetProperty("content");
            Assert.Equal($"request-{i + 1}", JsonElement.Parse(content[0].Text("text")!).Text("decisionRequestId"));
            Assert.Equal("input_image", content[1].Text("type"));
        }
        Assert.Equal(LiveStatus.Cancelled, (await planner.DecideAsync(Input(), Image, default)).Status);
    }

    [Theory]
    [InlineData("missing-first")]
    [InlineData("switched")]
    [InlineData("response-mismatch")]
    public async Task A_response_cannot_bind_itself_to_an_unannounced_delegation(string mode)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        var n = mode == "missing-first" ? 1 : 2;
        if (n == 2)
        {
            var first = planner.DecideAsync(Input(), Image, default);
            await peer.RequestedAsync();
            peer.Propose();
            Assert.Equal(LiveStatus.Completed, (await first.WaitAsync(Bound)).Status);
            Assert.True(planner.BeginDispatch("request-1", () => { }));
            planner.RecordResult("request-1", LiveResult.Succeeded);
        }
        var turn = planner.DecideAsync(Input(n), Image, default);
        await peer.RequestedAsync();
        peer.Created(n, "unexpected", mode == "response-mismatch", "other-response");
        peer.Call(n, owner: "unexpected");
        peer.Completed(n, owner: "unexpected");
        Assert.Equal(LiveStatus.OutputInvalid, (await turn.WaitAsync(Bound)).Status);
        Assert.False(planner.MayDispatch(Input(n).DecisionRequestId));
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.Equal(n - 1, peer.Results.Length);
    }

    [Theory]
    [InlineData("mismatched-run")]
    [InlineData("wrong-request")]
    [InlineData("old-view")]
    [InlineData("outside-targets")]
    [InlineData("duplicate-field")]
    [InlineData("extra-control")]
    [InlineData("partial")]
    [InlineData("unknown-tool")]
    [InlineData("unfinished-item")]
    [InlineData("two-calls")]
    [InlineData("no-call")]
    [InlineData("wrong-delegation")]
    [InlineData("wrong-response")]
    [InlineData("invalid-response-owner")]
    [InlineData("null-response-owner")]
    [InlineData("null-announcement")]
    [InlineData("incomplete")]
    [InlineData("mixed-output")]
    [InlineData("second-delegation")]
    public async Task Invalid_or_ambiguous_response_stops_before_dispatch(string kind)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        var request = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        if (kind == "null-announcement")
        {
            peer.Push(new { type = "session.delegation.created", delegation = new
                { id = "delegation", target = "responses", response_id = (string?)null } });
            peer.Created(announce: false);
        }
        else peer.Created();
        var args = Peer.Arguments(1);
        switch (kind)
        {
            case "mismatched-run": peer.Call(args: args.Replace("test-run", "other")); break;
            case "wrong-request": peer.Call(args: args.Replace("request-1", "request-99")); break;
            case "old-view": peer.Call(args: args.Replace("obs-1", "obs-0")); break;
            case "outside-targets": peer.Call(args: args.Replace("left", "setup")); break;
            case "duplicate-field": peer.Call(args: args.Replace("{", "{\"targetId\":\"right\",")); break;
            case "extra-control": peer.Call(args: args.Replace("{", "{\"shell\":\"cmd\",")); break;
            case "partial": peer.Call(args: args[..^3]); break;
            case "unknown-tool": peer.Call(name: "click"); break;
            case "unfinished-item": peer.Call(status: "in_progress"); break;
            case "two-calls": peer.Call(); peer.Call(callId: "also"); break;
            case "no-call": break;
            case "wrong-delegation": peer.Call(owner: "autonomous"); break;
            case "wrong-response": peer.Call(); peer.Completed(2); break;
            case "null-announcement": peer.Call(); break;
            case "invalid-response-owner":
            case "null-response-owner":
                peer.Event(new { type = "response.output_item.done", response_id = kind == "invalid-response-owner" ? 42 : (int?)null,
                    item = new { type = "function_call", name = "propose_click", status = "completed", call_id = "call-1",
                        arguments = Peer.Arguments(1) } });
                break;
            case "incomplete": peer.Call(); peer.Completed(status: "incomplete"); break;
            case "mixed-output": peer.Call(); peer.Completed(output: [new { type = "message" }]); break;
            case "second-delegation":
                peer.Push(new { type = "session.delegation.created", delegation = new { id = "another", target = "responses" } });
                break;
            default: throw new InvalidOperationException();
        }
        peer.Completed();
        var rejected = await request.WaitAsync(Bound);
        Assert.Equal(LiveStatus.OutputInvalid, rejected.Status);
        if (kind == "old-view") Assert.Equal("ObservationMismatch", planner.Summary.Failure);
        if (kind == "wrong-request") Assert.Equal("RequestMismatch", planner.Summary.Failure);
        if (kind == "mismatched-run") Assert.Equal("RunMismatch", planner.Summary.Failure);
        if (kind == "outside-targets") Assert.Equal("TargetDenied", planner.Summary.Failure);
        Assert.Null(rejected.Decision);
        Assert.False(planner.BeginDispatch(Input().DecisionRequestId, () => throw new InvalidOperationException()));
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.True(peer.Closed);
        Assert.Empty(peer.Results);
        Assert.Null(planner.Summary.Responses.EstimatedUsd);
    }

    [Theory]
    [InlineData("response.failed", "rate_limit_exceeded", LiveStatus.UsageLimit)]
    [InlineData("response.failed", "insufficient_quota", LiveStatus.UsageLimit)]
    [InlineData("response.failed", "server_error", LiveStatus.ConnectionFailure)]
    [InlineData("error", "rate_limit_exceeded", LiveStatus.UsageLimit)]
    [InlineData("error", "unknown", LiveStatus.ConnectionFailure)]
    [InlineData("wrong-id", "insufficient_quota", LiveStatus.OutputInvalid)]
    [InlineData("wrong-owner", "rate_limit_exceeded", LiveStatus.OutputInvalid)]
    public async Task Backend_failure_is_correlated_and_classified_before_any_dispatch(
        string type, string code, LiveStatus expected)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        var decision = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        peer.Created();
        if (type == "error") peer.Event(new { type, code, message = "Private failure data" });
        else peer.Event(new { type = "response.failed", response = new
        {
            id = type == "wrong-id" ? "wrong-response" : "response-1", status = "failed",
            error = new { code, message = "Private failure data" }
        } }, type == "wrong-owner" ? "unannounced" : "delegation");
        // A late tool item must never supersede a terminal stream error.
        peer.Call(); peer.Completed();
        Assert.Equal(expected, (await decision.WaitAsync(Bound)).Status);
        Assert.False(planner.MayDispatch(Input().DecisionRequestId));
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.Empty(peer.Results);
        Assert.Null(planner.Summary.Responses.EstimatedUsd);
        Assert.DoesNotContain("Private failure data", JsonSerializer.Serialize(planner.Summary));
    }

    [Theory]
    [InlineData("delegate")]
    [InlineData("response")]
    public async Task Extra_backend_activity_during_close_preserves_unknown_cost(string kind)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        var decision = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        peer.Propose();
        Assert.Equal(LiveStatus.Completed, (await decision.WaitAsync(Bound)).Status);
        peer.DuringClose = () =>
        {
            if (kind == "delegate")
                peer.Push(new { type = "session.delegation.created", delegation = new { id = "other", target = "responses" } });
            else peer.Created(2);
        };
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.False(planner.MayDispatch(Input().DecisionRequestId));
        Assert.Equal(["NotSent"], peer.Results);
        Assert.Single(peer.Sequence, e => e == "response.create");
        Assert.Equal(1, planner.Summary.Responses.Responses);
        Assert.Null(planner.Summary.Responses.EstimatedUsd);
        Assert.NotNull(planner.Summary.Live.EstimatedUsd);
    }

    [Fact]
    public async Task No_close_acknowledgment_starts_fallback_before_the_sample_cleanup_share()
    {
        var peer = new Peer { WithholdClose = true, FailedRelease = true };
        var planner = new LivePlanner(peer);
        var decision = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        peer.Propose();
        Assert.Equal(LiveStatus.Completed, (await decision.WaitAsync(Bound)).Status);
        var closing = planner.BeginClose();
        var withinShare = await Task.WhenAny(peer.Released.Task, Task.Delay(1800)) == peer.Released.Task;
        Assert.False(await closing.WaitAsync(Bound));
        Assert.True(withinShare);
        Assert.False(peer.Closed);
        Assert.Equal(1, peer.Releases);
        Assert.False(planner.Summary.ReleaseConfirmed);
    }

    [Theory]
    [InlineData("lost-media", LiveStatus.ConnectionFailure)]
    [InlineData("lost-sideband", LiveStatus.ConnectionFailure)]
    [InlineData("closed", LiveStatus.ConnectionFailure)]
    [InlineData("timeout", LiveStatus.Cancelled)]
    [InlineData("manual", LiveStatus.Cancelled)]
    [InlineData("quota", LiveStatus.UsageLimit)]
    [InlineData("service-error", LiveStatus.ConnectionFailure)]
    public async Task Interruptions_discard_late_output_and_release_once(string kind, LiveStatus expected)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        using var timeout = new CancellationTokenSource();
        var pending = planner.DecideAsync(Input(), Image, timeout.Token);
        await peer.RequestedAsync();
        switch (kind)
        {
            case "lost-media": peer.Lost.Cancel(); break;
            case "lost-sideband": peer.Drop(); break;
            case "closed": peer.Push(new { type = "session.closed" }); break;
            case "timeout": timeout.Cancel(); break;
            case "manual": _ = planner.BeginClose(); break;
            default: peer.Push(new { type = "error", error = new
                { code = kind == "quota" ? "insufficient_quota" : "untrusted", message = "Private failure data" } }); break;
        }
        var reply = await pending.WaitAsync(Bound);
        Assert.Equal(expected, reply.Status);
        Assert.Null(reply.Decision);
        peer.Propose();
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.False(planner.BeginDispatch("request-1", () => throw new InvalidOperationException()));
        Assert.NotEqual(LiveStatus.Completed, (await planner.DecideAsync(Input(2), Image, default)).Status);
        Assert.Equal(1, peer.Opens);
        Assert.Equal(1, peer.Releases);
        Assert.Empty(peer.Results);
        Assert.Null(planner.Summary.Responses.EstimatedUsd);
        Assert.DoesNotContain("Private failure data", JsonSerializer.Serialize(planner.Summary));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("spontaneous")]
    [InlineData("disconnected")]
    public async Task Losing_ownership_after_a_proposal_revokes_dispatch(string reason)
    {
        var peer = new Peer();
        var planner = new LivePlanner(peer);
        var first = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        peer.Propose();
        Assert.Equal(LiveStatus.Completed, (await first.WaitAsync(Bound)).Status);
        Assert.True(planner.MayDispatch("request-1"));
        if (reason == "duplicate") peer.Completed();
        else if (reason == "spontaneous") peer.Created(2);
        else peer.Lost.Cancel();
        await peer.Released.Task.WaitAsync(Bound);
        Assert.False(planner.BeginDispatch("request-1", () => throw new InvalidOperationException()));
        Assert.Equal(["NotSent"], peer.Results);
        Assert.Equal(1, peer.Shows);
    }

    [Theory]
    [InlineData("duplicate-request")]
    [InlineData("duplicate-response")]
    [InlineData("duplicate-call")]
    [InlineData("old-decision")]
    [InlineData("different-run")]
    [InlineData("unconfirmed")]
    [InlineData("wrong-update")]
    public async Task No_retry_rebinds_an_old_call_or_repeats_an_unconfirmed_action(string cause)
    {
        var peer = new Peer { WrongUpdate = cause == "wrong-update" };
        var planner = new LivePlanner(peer);
        var first = planner.DecideAsync(Input(), Image, default);
        await peer.RequestedAsync();
        peer.Propose();
        Assert.Equal(LiveStatus.Completed, (await first.WaitAsync(Bound)).Status);
        Assert.True(planner.BeginDispatch("request-1", () => { }));
        if (cause != "unconfirmed") planner.RecordResult("request-1", LiveResult.Succeeded);
        var second = planner.DecideAsync(cause switch
        {
            "duplicate-request" => Input(),
            "different-run" => Input(2) with { RunId = "unrelated" },
            _ => Input(2)
        }, Image, default);
        if (cause is "duplicate-response" or "duplicate-call" or "old-decision")
        {
            await peer.RequestedAsync();
            peer.Created(cause == "duplicate-response" ? 1 : 2, announce: false);
            peer.Call(2, cause == "old-decision" ? Peer.Arguments(1) : null, callId: cause == "duplicate-call" ? "call-1" : "call-2");
            peer.Completed(2);
        }
        Assert.Equal(LiveStatus.OutputInvalid, (await second.WaitAsync(Bound)).Status);
        if (cause == "wrong-update") Assert.Single(peer.Sequence, entry => entry == "response.create");
        Assert.False(planner.BeginDispatch("request-2", () => throw new InvalidOperationException()));
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.Equal(cause == "unconfirmed" ? "Unconfirmed" : "Succeeded", Assert.Single(peer.Results));
    }

    [Fact]
    public async Task Cannot_start_delegation_until_egress_is_confirmed_and_missing_usage_is_unknown()
    {
        var peer = new Peer { StalledVideo = true, FailedClose = true, FailedRelease = true };
        var planner = new LivePlanner(peer);
        var reply = await planner.DecideAsync(Input(), Image, default).WaitAsync(Bound);
        Assert.Equal(LiveStatus.ConnectionFailure, reply.Status);
        Assert.False(await planner.BeginClose().WaitAsync(Bound));
        Assert.False(peer.Closed);
        Assert.DoesNotContain("response.create", peer.Sequence);
        Assert.False(planner.Summary.SessionClosed);
        Assert.False(planner.Summary.ReleaseConfirmed);
        Assert.Null(planner.Summary.Live.EstimatedUsd);
        Assert.Null(planner.Summary.Responses.EstimatedUsd);
    }

    [Fact]
    public async Task Initiating_a_second_turn_or_cancelling_during_capture_never_produces_a_second_request()
    {
        var peer = new Peer();
        using var stop = new CancellationTokenSource();
        peer.BeforeShow = stop.Cancel;
        var planner = new LivePlanner(peer);
        Assert.Equal(LiveStatus.Cancelled, (await planner.DecideAsync(Input(), Image, stop.Token).WaitAsync(Bound)).Status);
        Assert.True(await planner.BeginClose().WaitAsync(Bound));
        Assert.DoesNotContain("response.create", peer.Sequence);
        var another = new Peer();
        var running = new LivePlanner(another);
        var pending = running.DecideAsync(Input(), Image, default);
        await another.RequestedAsync();
        Assert.Equal(LiveStatus.Cancelled, (await running.DecideAsync(Input(2), Image, default)).Status);
        Assert.True(await running.BeginClose().WaitAsync(Bound));
        Assert.Equal(LiveStatus.Cancelled, (await pending.WaitAsync(Bound)).Status);
        Assert.Equal(1, another.Shows);
    }
}
