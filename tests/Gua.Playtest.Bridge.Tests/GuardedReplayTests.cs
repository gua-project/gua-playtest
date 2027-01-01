using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

[Collection("UI snapshot native")]
public sealed class GuardedReplayTests
{
    private static ReplayBatch Batch() => new(0, 1,
        """{"schemaVersion":1,"steps":[{"action":"click","target":{"id":"start"},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false}]}""",
        "conditionSynchronized", 0, TimeSpan.FromSeconds(2));
    private sealed class Calls(Action? before = null, Action? after = null, Action? boundary = null) : IReplayCalls
    {
        public int Sends;
        public CancellationToken DispatchClosed { get; init; }
        public Action? BeforeSuffixRead { get; init; }
        public Action? RefuseCompletion { get; init; }
        private bool prefixConfirmed;
        public ValueTask<T> ReadAsync<T>(Func<T> callback, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (prefixConfirmed) BeforeSuffixRead?.Invoke();
            return ValueTask.FromResult(callback());
        }
        public ValueTask<(bool Found, T Result, bool Succeeded)> PollAsync<T>(int index,
            Func<(bool Found, T Result, bool Succeeded)> callback, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var result = callback();
            if (result.Found && RefuseCompletion is { } expired)
            {
                expired();
                return ValueTask.FromResult((false, default(T)!, false));
            }
            prefixConfirmed = result.Found;
            return ValueTask.FromResult(result);
        }
        public ValueTask<T> SendAsync<T>(int index, Func<Action, ReplaySend<T>> callback, CancellationToken token)
        {
            Assert.Equal(0, index); before?.Invoke();
            var result = callback(() => { token.ThrowIfCancellationRequested(); Sends++; boundary?.Invoke(); });
            after?.Invoke(); return ValueTask.FromResult(result.Value);
        }
    }
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ResolvingUiDuringTakeoverMustNotSendOrReserve(bool replay, bool slow)
    {
        using var host = new GuaRuntime();
        using var observation = new BridgeObservations(Start(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        var wire = new GameTimeTests.Wire { Source = click.SourceId, Epoch = click.SessionEpoch };
        wire.State["sessionEpoch"] = click.SessionEpoch;
        var settings = slow ? new GameTimeSettings(GameTimeSettings.Slow, Scale: .5, RequiredScope: ["gameLogic"])
            : new GameTimeSettings(GameTimeSettings.Step, 10, RequiredScope: ["gameLogic"]);
        using var time = new GuaGameTime(settings, new GameInputTimeOwner(wire), TimeSpan.FromSeconds(2));
        await time.PrepareAsync(click.SourceId, click.SessionEpoch, TimeSpan.FromSeconds(5), default);
        time.VerifyUiBoundary(click.SourceId, click.SessionEpoch, default);
        int checks = 0;
        void Guard(GuardedUiClick target)
        {
            Assert.Equal("start", target.Receipt!.NodeId);
            wire.State["owned"] = false;
            checks++;
            time.VerifyUiBoundary(target.SourceId, target.SessionEpoch, default);
        }
        var calls = new Calls();
        if (replay)
        {
            var playback = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
                _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, Guard, (_, _) => { }, TimeSpan.FromMilliseconds(5));
            var batch = Batch();
            Assert.Equal(ReplayCheck.Approved, playback.Check(batch));
            Assert.NotEqual(ReplayReceiptStatus.Succeeded, (await playback.PlayAsync(batch, calls, default)).Status);
        }
        else Assert.False(click.Click("start", () => { Guard(click); calls.Sends++; }, default).DispatchBegan);
        Assert.Equal(1, checks);
        Assert.Equal(0, calls.Sends);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
        Assert.DoesNotContain("game_time_step", wire.Commands);
    }

    private static GameTimeTests.Wire TimeWire(BridgeSessionIdentity identity)
    {
        var wire = new GameTimeTests.Wire { Source = identity.SourceId, Epoch = identity.SessionEpoch };
        wire.State["sessionEpoch"] = identity.SessionEpoch;
        return wire;
    }

    [Fact]
    public async Task StepReplayRefusesAnOrdinaryClickOwnerBeforeDispatch()
    {
        using var host = new GuaRuntime();
        using var observation = new BridgeObservations(Start(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        var calls = new Calls();
        var steps = 0;
        var replay = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { }, (_, _) => { },
            TimeSpan.FromMilliseconds(5), (_, _) => { steps++; return ValueTask.CompletedTask; });
        var batch = Batch();
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () => await replay.PlayAsync(batch, calls, default));
        Assert.Equal("ReplayStepOwnerRequired", error.Message);
        Assert.Equal(0, calls.Sends);
        Assert.Equal(0, steps);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
    }

    [Theory]
    [InlineData(GuaActionType.Click)]
    [InlineData(GuaActionType.Focus)]
    [InlineData(GuaActionType.SetValue)]
    [InlineData(GuaActionType.SetChecked)]
    [InlineData(GuaActionType.Select)]
    [InlineData(GuaActionType.Scroll)]
    [InlineData(GuaActionType.PressKey)]
    [InlineData(GuaActionType.Expand)]
    [InlineData(GuaActionType.Collapse)]
    public async Task ControlledUiDispatchMatchesTheSdkOnTheSameHost(GuaActionType action)
    {
        using var host = new GuaRuntime();
        if (action is GuaActionType.Expand or GuaActionType.Collapse)
            host.EnableCompositeUi(GuaUiFeatures.TreeItems);
        var endpoint = Start(host);
        var role = action switch
        {
            GuaActionType.SetValue or GuaActionType.PressKey => "textbox",
            GuaActionType.SetChecked => "checkbox",
            GuaActionType.Select => "combobox",
            GuaActionType.Scroll => "scrollarea",
            GuaActionType.Expand or GuaActionType.Collapse => "treeitem",
            _ => "button"
        };
        host.BeginFrame("controls");
        if (role == "treeitem")
        {
            host.RegisterNode(new("tree", "tree", "Tree", new(0, 0, 10, 10)) { Lifetime = 1 });
            host.RegisterNode(new("start", role, "Start", new(0, 0, 10, 10), ParentId: "tree", Selected: false)
                { Lifetime = 2, Expanded = action == GuaActionType.Collapse });
        }
        else host.RegisterNode(new("start", role, "Start", new(0, 0, 10, 10)));
        host.EndFrame();
        using var observation = new BridgeObservations(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var identity = observation.Identify();
        var wire = TimeWire(identity);
        using var time = new GuaGameTime(new(GameTimeSettings.Slow, Scale: .5, RequiredScope: ["gameLogic"]),
            new GameInputTimeOwner(wire), TimeSpan.FromSeconds(2));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, TimeSpan.FromSeconds(5), default);
        var request = new GuaActionRequest(action, "start");
        request = action switch
        {
            GuaActionType.SetValue => request with { Value = "fixture-value", Sensitive = true },
            GuaActionType.SetChecked => request with { BoolValue = true },
            GuaActionType.Select => request with { Value = "one" },
            GuaActionType.Scroll => request with { DeltaX = -1, DeltaY = 2, ScrollUnit = 1 },
            GuaActionType.PressKey => request with { Key = "A", Modifiers = 1 },
            _ => request
        };
        var selector = JsonNode.Parse("""{"id":{"value":"start"}}""")!.AsObject();
        (GuaRemoteDispatchState State, bool Began, GuaActionRequest? Received) Send(GuaGameTime? owner)
        {
            using var click = observation.CreateGuardedUiClick(null, owner, () => { });
            var receipt = click.Dispatch(selector, request, () => { }, default);
            if (receipt.State == GuaRemoteDispatchState.Rejected) return (receipt.State, receipt.DispatchBegan, null);
            Assert.Equal(GuaRemoteDispatchState.Enqueued, receipt.State);
            Assert.True(host.TryConsumeAction(action, "start", out var delivered));
            Assert.Equal(receipt.RequestId, delivered.RequestId);
            host.EmitActionResult(delivered, true);
            var completed = click.Poll();
            Assert.True(completed.Succeeded);
            Assert.DoesNotContain("fixture-value", System.Text.Json.JsonSerializer.Serialize(completed));
            return (completed.State, completed.DispatchBegan, delivered with { RequestId = 0 });
        }
        var reference = Send(null);
        Assert.Equal(GuaRemoteDispatchState.Completed, reference.State);
        Assert.Equal(reference, Send(time));
        Assert.True(await time.ReleaseAsync(default));
    }

    [Fact]
    public void EmptyUiSearchStillRequiresThePublishedFrame()
    {
        using var host = new GuaRuntime();
        using var observation = new BridgeObservations(Start(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var basis = observation.Identify();
        var read = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"absent"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}""")!.AsObject();
        var frame = observation.ReadUiSnapshot([read]).Identity.FrameSequence;
        var current = Assert.Single(observation.ReadConditionBatch([read], basis, frame));
        Assert.Equal(ReadAvailability.Available, current.Availability);
        Assert.Empty(current.Reads);
        Assert.Equal("TimeObservationStale", Assert.Throws<InvalidDataException>(() =>
            observation.ReadConditionBatch([read], basis, frame + 1)).Message);
    }

    [Theory]
    [InlineData(false, "get_ui_tree", 1)]
    [InlineData(true, "get_ui_tree", 2)]
    [InlineData(false, "poll_observations", 1)]
    [InlineData(true, "poll_observations", 1)]
    [InlineData(false, "get_observe_snapshot", 1)]
    [InlineData(true, "get_observe_snapshot", 3)]
    [InlineData(false, "get_observe_snapshot", 2)]
    [InlineData(true, "get_observe_snapshot", 4)]
    public async Task EmptyObserveSearchRequiresThePublishedUiFrameEvenInMixedBatches(bool mixed, string stale, int occurrence)
    {
        using var host = new GuaRuntime();
        int remaining = 0, replacements = 0;
        await using var proxy = new GuardedReplyProxy(Start(host), _ => false, (command, bytes) =>
        {
            if (command != stale || Interlocked.Decrement(ref remaining) != 0) return bytes;
            var reply = JsonNode.Parse(bytes)!.AsObject();
            if (command == "get_ui_tree") reply["result"]!["frameSequence"] = 0;
            else reply["result"]!["document"]!["uiFrame"] = 0;
            Interlocked.Increment(ref replacements);
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(reply);
        });
        using var observation = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var basis = observation.Identify();
        var standard = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"absent"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}""")!.AsObject();
        var observe = JsonNode.Parse("""{"target":{"source":"ui","selector":{"id":{"value":"absent"}}},"region":"observe","name":"flag","valueType":{"type":"bool"}}""")!.AsObject();
        var frame = observation.ReadUiSnapshot([standard]).Identity.FrameSequence;
        Assert.True(frame > 0);
        JsonObject[] reads = mixed ? [standard, observe] : [observe];
        var current = observation.ReadConditionBatch(reads, basis, frame);
        Assert.Equal(reads.Length, current.Count);
        Assert.All(current, collection =>
        {
            Assert.Equal(ReadAvailability.Available, collection.Availability);
            Assert.Empty(collection.Reads);
        });

        // The standard group reads one tree bracketed by two snapshots.
        // Only the cursor group is stale, and its query has no identities to check.
        Interlocked.Exchange(ref remaining, occurrence);
        var error = Record.Exception(() => observation.ReadConditionBatch(reads, basis, frame));
        Assert.Equal(1, replacements);
        Assert.Equal("TimeObservationStale", Assert.IsType<InvalidDataException>(error).Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplayAfterStepRequiresAPublishedTreeBeforeWaitingOrSending(bool publish)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var reader = new GuaWebSocketContext(endpoint);
        using var observation = new BridgeObservations(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var identity = observation.Identify();
        var wire = TimeWire(identity);
        using var time = new GuaGameTime(new(GameTimeSettings.Step, 3, RequiredScope: ["gameLogic"]),
            new GameInputTimeOwner(wire), TimeSpan.FromSeconds(2));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, TimeSpan.FromSeconds(5), default);
        await time.StepAsync(default);
        var frame = reader.GetContextStatus().FrameSequence;
        Assert.True(frame < time.PublishedFrame);
        if (publish)
        {
            for (; frame < time.PublishedFrame; frame++)
            {
                host.BeginFrame("title");
                host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10)));
                host.EndFrame();
            }
            Assert.Equal(time.PublishedFrame, reader.GetContextStatus().FrameSequence);
        }
        using var click = observation.CreateGuardedUiClick(null, time, () => { });
        var policy = new GuardedUiReplayPolicy(["click"], [], 100, 65536);
        var batch = Batch();
        var wait = new UiReplayWait(policy.Parse(batch), []);
        if (publish) Assert.NotEmpty(wait.ReadTree(reader, policy, time.PublishedFrame));
        else Assert.Equal("ReplayTreeChanged", Assert.Throws<InvalidDataException>(() =>
            wait.ReadTree(reader, policy, time.PublishedFrame)).Message);
        var calls = new Calls(after: () =>
        {
            if (!publish) return;
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
            host.EmitActionResult(request, true);
        });
        var replay = new GuaGuardedUiReplay(policy, () => click, _ => throw new InvalidOperationException(),
            () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5), time.StepAsync);
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var result = await replay.PlayAsync(batch, calls, default);
        Assert.Equal(publish ? 1 : 0, calls.Sends);
        Assert.Equal(publish, result.Status == ReplayReceiptStatus.Succeeded);
        Assert.Equal(publish ? 2 : 1, wire.Commands.Count(c => c == "game_time_step"));
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
        Assert.True(await time.ReleaseAsync(default));
    }

    [Theory]
    [InlineData("guarded_click_node")]
    [InlineData("guarded_poll_action")]
    public async Task AmbiguousUiReplyCannotAdvanceTheClock(string fault)
    {
        using var host = new GuaRuntime();
        int replacements = 0, steps = 0;
        await using var proxy = new GuardedReplyProxy(Start(host), _ => false, (command, bytes) =>
        {
            if (command != fault) return bytes;
            var reply = JsonNode.Parse(bytes)!.AsObject();
            if (reply["result"] is null) return bytes;
            Interlocked.Increment(ref replacements);
            reply["error"] = "failure";
            return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(reply);
        });
        using var observation = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var identity = observation.Identify();
        var wire = TimeWire(identity);
        using var time = new GuaGameTime(new(GameTimeSettings.Step, 3, RequiredScope: ["gameLogic"]),
            new GameInputTimeOwner(wire), TimeSpan.FromSeconds(2));
        await time.PrepareAsync(identity.SourceId, identity.SessionEpoch, TimeSpan.FromSeconds(5), default);
        using var click = observation.CreateGuardedUiClick(null, time, () => { });
        var calls = new Calls(after: () =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
            host.EmitActionResult(request, true);
        });
        var replay = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { }, (_, _) => { },
            TimeSpan.FromMilliseconds(5), (_, _) => { steps++; return ValueTask.CompletedTask; });
        var batch = Batch();
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var result = await replay.PlayAsync(batch, calls, default);
        Assert.True(await time.ReleaseAsync(default));
        Assert.Equal(1, replacements);
        Assert.Equal(1, calls.Sends);
        Assert.Equal(0, steps);
        Assert.Equal(GuaRemoteDispatchState.Uncertain, click.Receipt!.State);
        Assert.NotEqual(ReplayReceiptStatus.Succeeded, result.Status);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
    }

    [Fact]
    public async Task An_owner_rejected_poll_cannot_publish_a_confirmed_replay_step()
    {
        using var host = new GuaRuntime();
        using var observation = new BridgeObservations(Start(host), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        using var expired = new CancellationTokenSource();
        var calls = new Calls(after: () =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
            host.EmitActionResult(request, true);
        }) { RefuseCompletion = expired.Cancel };
        var receipts = new List<GuardedUiReceipt>();
        var replay = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { },
            (_, receipt) => receipts.Add(receipt), TimeSpan.FromMilliseconds(5));
        var batch = Batch();
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await replay.PlayAsync(batch, calls, expired.Token));
        Assert.Equal(1, calls.Sends);
        Assert.All(receipts, receipt => Assert.Equal("Pending", receipt.Status));
        var completion = Assert.Single(receipts, receipt => receipt.State == GuaRemoteDispatchState.Completed);
        Assert.Equal("HostCompleted", completion.Stage);
        Assert.True(completion.Succeeded);
        Assert.Equal("TimedOut", completion.EndWait(false).Status);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
    }
    [Fact]
    public async Task GoalClosureBeforeQueuedTargetReadOmitsMissingSuffix()
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var observation = new BridgeObservations(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        using var closed = new CancellationTokenSource();
        var batch = Batch(); var json = JsonNode.Parse(batch.RecordingJson)!;
        var suffix = json["steps"]![0]!.DeepClone();
        suffix["target"]!["id"] = "absent";
        json["steps"]!.AsArray().Add(suffix);
        batch = batch with { Count = 2, RecordingJson = json.ToJsonString(), Timeout = TimeSpan.FromSeconds(5) };
        var calls = new Calls(after: () =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
            host.EmitActionResult(request, true);
        }) { DispatchClosed = closed.Token, BeforeSuffixRead = closed.Cancel };
        var replay = new GuaGuardedUiReplay(new(["click"], [], 100, 65536), () => click,
            _ => throw new InvalidOperationException("OmittedStep"), () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5));
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var result = await replay.PlayAsync(batch, calls, default);
        Assert.True(closed.IsCancellationRequested);
        Assert.Equal(ReplayReceiptStatus.Succeeded, result.Status);
        Assert.Equal(1, result.CompletedSteps);
        Assert.Equal(1, calls.Sends);
    }
    [Theory]
    [InlineData("42", "42", true)]
    [InlineData("true", "true", true)]
    [InlineData("false", "false", true)]
    [InlineData("second-snapshot", "42", true)]
    [InlineData("\"42\"", "42", false)]
    [InlineData("\"true\"", "true", false)]
    [InlineData("null", "null", false)]
    [InlineData("missing", "", false)]
    [InlineData("failed-prefix", "42", false)]
    public async Task GuardedWaitRequiresOriginalStringValue(string raw, string expected, bool reject)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        host.BeginFrame("title");
        host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10)));
        host.RegisterNode(new("price", "text", "Price", new(20, 0, 10, 10), Value: expected));
        host.EndFrame();
        var failedPrefix = raw == "failed-prefix";
        var delayed = raw is "null" or "missing";
        var reads = 0;
        await using var proxy = new GuardedReplyProxy(endpoint, _ => false, (type, reply) =>
        {
            if (type != "get_ui_tree") return reply;
            var root = JsonNode.Parse(reply)!;
            var nodes = root["result"]!["nodes"]!.AsArray();
            var price = nodes.Single(n => n!["id"]!.GetValue<string>() == "price")!.AsObject();
            nodes.Single(n => n!["id"]!.GetValue<string>() == "start")!["value"] = 23;
            // Gua takes a diagnostic snapshot followed by the first wait sample.
            if (++reads > 2 && delayed) price["value"] = expected;
            else if (raw == "second-snapshot") price["value"] = reads == 1 ? JsonValue.Create("pending") : JsonValue.Create(42);
            else if (raw == "missing") price.Remove("value");
            else price["value"] = JsonNode.Parse(failedPrefix ? "42" : raw);
            Assert.True(GuaDistribution.ValidateJson("ui-tree.schema.json", root["result"]!.ToJsonString()));
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        });
        using var observation = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        var recording = JsonNode.Parse(Batch().RecordingJson)!;
        var steps = recording["steps"]!.AsArray();
        if (failedPrefix) steps.Add(steps[0]!.DeepClone());
        steps[^1]!["waitCondition"] = "value:%70rice:" + expected;
        var batch = Batch() with { RecordingJson = recording.ToJsonString(), Count = steps.Count, Timeout = TimeSpan.FromSeconds(5) };
        var read = JsonNode.Parse("""
            {"target":{"source":"ui","selector":{"id":{"value":"price"}}},"region":"standard","field":"value","valueType":{"type":"string"}}
            """)!.AsObject();
        var replay = new GuaGuardedUiReplay(new(["click"], [read], 100, 65536), () => click,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5));
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var calls = new Calls(before: () => { if (delayed) Assert.True(reads > 2); }, after: () =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
            host.EmitActionResult(request, !failedPrefix, failedPrefix ? GuaActionError.InvalidArgument : GuaActionError.None);
        });
        ReplayReceipt? result = null;
        var error = await Record.ExceptionAsync(async () => { result = await replay.PlayAsync(batch, calls, default); });
        Assert.True(reads > 0);
        Assert.Equal(reject ? 0 : 1, calls.Sends);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
        if (reject)
        {
            Assert.IsType<ReplayObservationTypeMismatchException>(error);
            if (raw == "second-snapshot") Assert.Equal(2, reads);
            Assert.Null(click.Receipt);
            return;
        }
        Assert.Null(error);
        Assert.Equal(failedPrefix ? ReplayReceiptStatus.Failed : ReplayReceiptStatus.Succeeded, result!.Status);
        Assert.Equal(1, result.CompletedSteps);
    }
    [Theory]
    [InlineData("different-epoch")]
    [InlineData("different-source")]
    public async Task GuardedWaitMustBelongToThePreparedDispatchSession(string mode)
    {
        using var host = new GuaRuntime();
        var endpoint = Start(host);
        using var other = new GuaRuntime();
        using var replacement = new BridgeObservations(Start(other), GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var second = replacement.CreateGuardedUiClick();
        var waiting = false;
        var samples = 0;
        await using var proxy = new GuardedReplyProxy(endpoint, _ => false, (type, reply) =>
        {
            if (!Volatile.Read(ref waiting) || type is not ("get_ui_tree" or "get_context_status")) return reply;
            var root = JsonNode.Parse(reply)!;
            var result = root["result"]!;
            // Both bracketing status reads agree with this tree. Only that
            // temporary session reports the value that satisfies the wait.
            if (mode == "different-epoch") result["sessionEpoch"] = result["sessionEpoch"]!.GetValue<ulong>() + 1;
            if (type == "get_ui_tree")
            {
                result["nodes"]![0]!["value"] = "42";
                Assert.True(GuaDistribution.ValidateJson("ui-tree.schema.json", result.ToJsonString()));
                Interlocked.Increment(ref samples);
            }
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        });
        using var observation = new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        Assert.NotEqual(click.SourceId, second.SourceId);
        Assert.Equal(click.SessionEpoch, second.SessionEpoch);
        var current = click;
        var recording = JsonNode.Parse(Batch().RecordingJson)!;
        recording["steps"]![0]!["waitCondition"] = "value:start:42";
        var batch = Batch() with { RecordingJson = recording.ToJsonString() };
        var read = JsonNode.Parse("""
            {"target":{"source":"ui","selector":{"id":{"value":"start"}}},"region":"standard","field":"value","valueType":{"type":"string"}}
            """)!.AsObject();
        var replay = new GuaGuardedUiReplay(new(["click"], [read], 100, 65536), () => current,
            _ => throw new InvalidOperationException("UnexpectedSuffix"), () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5));
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var calls = new Calls(before: () =>
        {
            Volatile.Write(ref waiting, false);
            if (mode == "different-source") current = second;
        }, after: () =>
        {
            var target = mode == "different-source" ? other : host;
            Assert.True(target.TryConsumeAction(GuaActionType.Click, "start", out var request));
            target.EmitActionResult(request, true);
        });
        Volatile.Write(ref waiting, true);
        var error = await Record.ExceptionAsync(() => replay.PlayAsync(batch, calls, default).AsTask());
        Assert.True(samples > 0);
        Assert.Equal(0, calls.Sends);
        Assert.Null(click.Receipt);
        Assert.Null(second.Receipt);
        Assert.Equal("ReplayTreeChanged", error?.Message);
    }

    private static string Start(GuaRuntime host)
    {
        host.BeginFrame("title"); host.RegisterNode(new("start", "button", "Start", new(0, 0, 10, 10))); host.EndFrame();
        using var port = new TcpListener(IPAddress.Loopback, 0); port.Start(); var number = ((IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number)); return host.InspectorBridgeUrl;
    }
    [Theory]
    [InlineData("recorded")]
    [InlineData("multiple")]
    [InlineData("role")]
    [InlineData("wait")]
    [InlineData("sensitive")]
    [InlineData("offset")]
    [InlineData("focus")]
    [InlineData("modifier")]
    [InlineData("delta")]
    [InlineData("operation")]
    [InlineData("arguments")]
    public void Unsupported_inputs_refuse_before_owner_or_send(string mode)
    {
        var batch = Batch(); var json = JsonNode.Parse(batch.RecordingJson)!; var step = json["steps"]![0]!;
        if (mode == "recorded") batch = batch with { Timing = "recorded" };
        if (mode == "multiple") { json["steps"]!.AsArray().Add(step.DeepClone()); batch = batch with { Count = 2 }; }
        if (mode == "role") step["target"] = new JsonObject { ["role"] = "button", ["name"] = "Start" };
        if (mode == "wait") step["waitCondition"] = "visible:start";
        if (mode == "sensitive") { step["sensitive"] = true; step["secretKey"] = "secret"; }
        if (mode == "offset") step["relativeMilliseconds"] = 2000;
        if (mode == "focus") step["target"] = new JsonObject { ["currentFocus"] = true };
        if (mode == "modifier") step["modifiers"] = 1;
        if (mode == "delta") step["deltaX"] = 1;
        if (mode == "operation") step["operation"] = "key_down";
        if (mode == "arguments") step["arguments"] = new JsonObject { ["code"] = "KeyA" };
        batch = batch with { RecordingJson = json.ToJsonString() };
        var replay = new GuaGuardedClickReplay(() => throw new Exception("owner must not be acquired"),
            () => throw new Exception("no unsupported admission"), _ => { }, TimeSpan.FromMilliseconds(5));
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(batch));
    }
    [Theory]
    [InlineData("id", 255, true)]
    [InlineData("id", 256, false)]
    [InlineData("id", 0, false)]
    [InlineData("unicode", 86, false)]
    [InlineData("unicode", 85, true)]
    [InlineData("role", 32, false)]
    [InlineData("setup", 32, false)]
    [InlineData("missing", 32, false)]
    public void GuardedSensitiveInputRequiresExactTargetAndBoundedFrozenSupply(string mode, int length, bool accepted)
    {
        var batch = Batch();
        var json = JsonNode.Parse(batch.RecordingJson)!;
        var step = json["steps"]![0]!;
        step["action"] = "set_value";
        step["sensitive"] = true;
        step["secretKey"] = "player";
        if (mode == "role") step["target"] = new JsonObject { ["role"] = "textbox" };
        batch = batch with { RecordingJson = json.ToJsonString() };
        var values = new Dictionary<string, string>();
        var value = new string(mode == "unicode" ? '字' : 'x', length);
        if (mode != "missing") values.Add("player", value);
        var policy = new GuardedUiReplayPolicy(["set_value"], [], 10, 4096, values)
            { SetupTargetId = mode == "setup" ? "start" : null };
        values["player"] = "changed";
        Assert.Equal(accepted, policy.Supports(batch));
        if (!accepted) return;
        var actual = policy.Parse(batch).Steps.Single();
        var request = new GuaActionRequest(GuaActionType.SetValue, "start", value, Sensitive: true);
        Assert.True(policy.MatchesSupply(actual, request));
        Assert.False(policy.MatchesSupply(actual, request with { Sensitive = false }));
        Assert.False(policy.MatchesSupply(actual, request with { Value = "changed" }));
        Assert.False(policy.MatchesSupply(actual, request with { NodeId = "other" }));
    }

    [Fact]
    public void Admission_fault_preserves_original_exception()
    {
        var original = new ArgumentException("owner fault");
        var replay = new GuaGuardedClickReplay(() => throw new Exception(), () => throw original, _ => { }, TimeSpan.FromMilliseconds(5));
        Assert.Same(original, Assert.Throws<ArgumentException>(() => replay.Check(Batch())));
    }
    [Theory]
    [InlineData("success")]
    [InlineData("failed")]
    [InlineData("cancel-before")]
    [InlineData("stale")]
    [InlineData("reset-after")]
    public async Task Real_guarded_host_preserves_one_attempt_completion_and_refusal(string mode)
    {
        using var host = new GuaRuntime(); var endpoint = Start(host);
        // Native composition verifies lifecycle/receipt facts, not one-second connection speed.
        // Keep the separate static Batch() offset boundary independent of this fixture allowance.
        var batch = Batch() with { Timeout = TimeSpan.FromSeconds(5) };
        using var observation = new BridgeObservations(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        using var click = observation.CreateGuardedUiClick();
        using var control = new GuaWebSocketContext(endpoint);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var receipts = new List<GuardedUiReceipt>(); bool cancelledByFixture = false;
        var calls = new Calls(mode == "cancel-before" ? () => { cancelledByFixture = true; cancel.Cancel(); } : null, () =>
        {
            if (mode is "success" or "failed" or "reset-after")
            {
                Assert.True(host.TryConsumeAction(GuaActionType.Click, "start", out var request));
                host.EmitActionResult(request, mode != "failed", mode == "failed" ? GuaActionError.InvalidArgument : GuaActionError.None);
                if (mode == "reset-after") control.Reset();
            }
        }, mode == "stale" ? () => control.Reset() : null);
        var replay = new GuaGuardedClickReplay(() => click, () => { },
            receipt => receipts.Add(receipt), TimeSpan.FromMilliseconds(5));
        if (mode == "cancel-before")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => replay.PlayAsync(batch, calls, cancel.Token).AsTask());
            Assert.True(cancelledByFixture); // an outer watchdog is not this control's evidence
            Assert.Equal(0, calls.Sends);
        }
        else
        {
            var result = await replay.PlayAsync(batch, calls, cancel.Token);
            Assert.Equal(mode == "success" ? ReplayReceiptStatus.Succeeded : mode == "reset-after" ? ReplayReceiptStatus.Unconfirmed : ReplayReceiptStatus.Failed, result.Status);
            Assert.Equal(mode is "success" or "failed" ? 1 : 0, result.CompletedSteps);
            if (mode == "stale")
            {
                Assert.Equal(GuaRemoteDispatchState.Rejected, click.Receipt!.State);
                Assert.Equal(GuaActionFailureKind.Rejected, Assert.IsType<GuaActionException>(result.OriginalException).Kind);
            }
            Assert.Equal(1, calls.Sends);
        }
        var sends = calls.Sends;
        Assert.Throws<InvalidOperationException>(() => { _ = replay.PlayAsync(batch, calls, default); });
        Assert.Equal(sends, calls.Sends);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "start", out _));
    }
}
