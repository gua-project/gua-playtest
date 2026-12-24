using System.Net;
using System.Net.Sockets;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Playtest.GuaIntegration;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Testing.Recording;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

// Real native runtime and public Gua playback; this fixture does not establish engine acceptance.
public sealed class ReplayAdapterTests
{
    private readonly object lifecycle = new();
    private sealed class Lease(object gate) : IDisposable
    {
        private readonly object gate = Enter(gate);
        private static object Enter(object gate) { Monitor.Enter(gate); return gate; }
        public void Dispose() => Monitor.Exit(gate);
    }
    private sealed class Calls(Action? afterSend = null, int? goalStopAt = null, Action? beforeSend = null) : IReplayCalls
    {
        public int Sends;
        public CancellationToken DispatchClosed { get; init; }
        public ValueTask<T> ReadAsync<T>(Func<T> callback, CancellationToken token)
        { token.ThrowIfCancellationRequested(); return ValueTask.FromResult(callback()); }
        public ValueTask<T> SendAsync<T>(int index, Func<Action, ReplaySend<T>> callback, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Assert.Equal(Sends, index);
            if (index == goalStopAt) throw new ReplayDispatchClosedException();
            beforeSend?.Invoke();
            var result = callback(() => { token.ThrowIfCancellationRequested(); Sends++; });
            afterSend?.Invoke(); return ValueTask.FromResult(result.Value);
        }
    }
    private static ReplayBatch Batch(string timing = "conditionSynchronized", string? wait = null, string target = "\"id\":\"buy\"")
        => new(0, 1, "{\"schemaVersion\":1,\"steps\":[{\"action\":\"click\",\"target\":{" + target +
            "},\"relativeMilliseconds\":0,\"preRevision\":1,\"postRevision\":2,\"sensitive\":false" +
            (wait is null ? "" : ",\"waitCondition\":\"" + wait + "\"") + "}]}", timing, 0, TimeSpan.FromSeconds(2));
    private static string Start(GuaRuntime runtime)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        Assert.True(runtime.StartInspectorBridge(port)); return runtime.InspectorBridgeUrl;
    }
    private void Ui(GuaRuntime runtime, params string[] ids)
    {
        lock (lifecycle)
        {
            runtime.BeginFrame("shop");
            foreach (var id in ids) runtime.RegisterNode(new(id, "button", "Buy", new(0, 0, 10, 10)));
            runtime.EndFrame();
        }
    }
    private GuaUiReplay Playback(IGuaContext context) => new(context, () => new Lease(lifecycle),
        (_, _) => ReplayCheck.Approved, TimeSpan.FromMilliseconds(5));

    [Theory]
    [InlineData("guarded", false)]
    [InlineData("guarded", true)]
    [InlineData("lease", false)]
    [InlineData("lease", true)]
    [InlineData("snapshot", false)]
    [InlineData("snapshot", true)]
    public async Task OptionalUiEpochUsesBracketedIdentityAndRejectsMismatch(string lane, bool mismatch)
    {
        using var host = new GuaRuntime(); Ui(host, "buy");
        var reads = 0;
        await using var proxy = new GuardedReplyProxy(Start(host), _ => false, (type, reply) =>
        {
            if (type != "get_ui_tree") return reply;
            var root = JsonNode.Parse(reply)!;
            var tree = root["result"]!.AsObject();
            if (mismatch) tree["sessionEpoch"] = tree["sessionEpoch"]!.GetValue<ulong>() + 1;
            else Assert.True(tree.Remove("sessionEpoch"));
            Assert.True(GuaDistribution.ValidateJson("ui-tree.schema.json", tree.ToJsonString()));
            reads++;
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        });
        using var reader = lane == "lease" ? null :
            new BridgeObservations(proxy.Endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536);
        var visible = JsonNode.Parse("""
            {"target":{"source":"ui","selector":{"id":{"value":"buy"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}
            """)!.AsObject();
        if (lane == "snapshot")
        {
            var identity = reader!.Identify();
            if (mismatch)
                Assert.Equal("UiSnapshotIdentityChanged", Assert.Throws<InvalidOperationException>(() => reader.ReadUiSnapshot([visible])).Message);
            else
            {
                var snapshot = reader.ReadUiSnapshot([visible]);
                Assert.Equal(identity.SessionEpoch, snapshot.Identity.SessionEpoch);
                Assert.True(Assert.Single(snapshot.Collections[0].Reads).Value!.Value.GetProperty("value").GetBoolean());
            }
            Assert.Equal(1, reads);
            return;
        }
        using var click = reader?.CreateGuardedUiClick();
        using var context = lane == "lease" ? new GuaWebSocketContext(proxy.Endpoint) : null;
        IReplayPlayback replay = context is not null ? Playback(context) : new GuaGuardedUiReplay(
            new(["click"], [visible], 100, 65536), () => click!, _ => throw new InvalidOperationException("UnexpectedSuffix"),
            () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5));
        var batch = Batch(wait: "visible:buy") with { Timeout = TimeSpan.FromSeconds(5) };
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var calls = new Calls(() =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "buy", out var request));
            host.EmitActionResult(request, true);
        });
        if (mismatch)
        {
            var error = await Record.ExceptionAsync(() => replay.PlayAsync(batch, calls, default).AsTask());
            Assert.Equal(lane == "guarded" ? "ReplayTreeChanged" : "ReplayQueryChanged", error?.Message);
            Assert.Equal(0, calls.Sends);
        }
        else
        {
            var result = await replay.PlayAsync(batch, calls, default);
            Assert.Equal(ReplayReceiptStatus.Succeeded, result.Status);
            Assert.Equal(1, result.CompletedSteps);
            Assert.Equal(1, calls.Sends);
        }
        Assert.True(reads > 0);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "buy", out _));
    }

    [Theory]
    [InlineData("42", "42", false)]
    [InlineData("true", "True", false)]
    [InlineData("\"42\"", "42", true)]
    public async Task LeasedUiWaitDoesNotCoerceAValueOfAnotherType(string value, string expected, bool matches)
    {
        using var host = new GuaRuntime(); Ui(host, "buy");
        var samples = 0;
        await using var proxy = new GuardedReplyProxy(Start(host), _ => false, (type, reply) =>
        {
            if (type != "get_ui_tree") return reply;
            var root = JsonNode.Parse(reply)!;
            var tree = root["result"]!;
            tree["nodes"]![0]!["value"] = JsonNode.Parse(value);
            Assert.True(GuaDistribution.ValidateJson("ui-tree.schema.json", tree.ToJsonString()));
            samples++;
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        });
        using var context = new GuaWebSocketContext(proxy.Endpoint);
        var replay = Playback(context);
        var batch = Batch(wait: "value:%62uy:" + expected);
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var calls = new Calls(() =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "buy", out var request));
            host.EmitActionResult(request, true);
        });
        var error = await Record.ExceptionAsync(() => replay.PlayAsync(batch, calls, default).AsTask());
        Assert.True(samples > 0);
        Assert.Equal(matches ? 1 : 0, calls.Sends);
        if (matches) Assert.Null(error);
        else Assert.IsType<ReplayObservationTypeMismatchException>(error);
    }

    [Theory]
    [InlineData("epoch")]
    [InlineData("reset-after-wait")]
    [InlineData("revision")]
    [InlineData("duplicate")]
    [InlineData("omitted-epoch")]
    public async Task LeasedUiWaitChecksTheSampleThatActuallySatisfiedTheWait(string mode)
    {
        using var host = new GuaRuntime(); Ui(host, "buy");
        var samples = 0;
        var statusAfterMatch = 0;
        await using var proxy = new GuardedReplyProxy(Start(host), _ => false, (type, reply) =>
        {
            // A replacement after a consistent matching sample can return
            // a perfectly self-consistent tree and selector in the new epoch.
            if (mode == "reset-after-wait" && samples >= 2 && type == "get_context_status" && ++statusAfterMatch > 1)
            {
                var envelope = JsonNode.Parse(reply)!;
                var status = envelope["result"]!;
                status["sessionEpoch"] = status["sessionEpoch"]!.GetValue<ulong>() + 1;
                return System.Text.Encoding.UTF8.GetBytes(envelope.ToJsonString());
            }
            if (type != "get_ui_tree") return reply;
            var root = JsonNode.Parse(reply)!;
            var tree = root["result"]!.AsObject();
            var nodes = tree["nodes"]!.AsArray();
            if (++samples == 2)
            {
                nodes[0]!["value"] = "42";
                if (mode == "epoch") tree["sessionEpoch"] = tree["sessionEpoch"]!.GetValue<ulong>() + 1;
                if (mode == "revision") tree["revision"] = tree["revision"]!.GetValue<ulong>() + 1;
                if (mode == "duplicate")
                {
                    var other = nodes[0]!.DeepClone();
                    other["value"] = "other";
                    nodes.Add(other);
                }
                if (mode == "omitted-epoch") Assert.True(tree.Remove("sessionEpoch"));
            }
            else
            {
                nodes[0]!.AsObject().Remove("value");
                if (mode == "reset-after-wait" && statusAfterMatch > 1)
                    tree["sessionEpoch"] = tree["sessionEpoch"]!.GetValue<ulong>() + 1;
            }
            Assert.True(GuaDistribution.ValidateJson("ui-tree.schema.json", tree.ToJsonString()));
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        });
        using var context = new GuaWebSocketContext(proxy.Endpoint);
        var replay = Playback(context);
        var calls = new Calls(() =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.Click, "buy", out var request));
            host.EmitActionResult(request, true);
        });
        var batch = Batch(wait: "value:buy:42");
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        if (mode == "omitted-epoch")
        {
            Assert.Equal(ReplayReceiptStatus.Succeeded, (await replay.PlayAsync(batch, calls, default)).Status);
            Assert.Equal(1, calls.Sends);
        }
        else
        {
            var error = await Record.ExceptionAsync(() => replay.PlayAsync(batch, calls, default).AsTask());
            Assert.Equal(0, calls.Sends);
            Assert.Equal("ReplayQueryChanged", error?.Message);
        }
        Assert.True(samples >= 2);
        if (mode == "reset-after-wait") Assert.True(statusAfterMatch > 1);
    }

    [Theory]
    [InlineData("visible:buy:extra")]
    [InlineData("value:buy")]
    [InlineData("unknown:buy")]
    [InlineData("visible:")]
    public void LeasedUiRejectsMalformedWaitInSuffixBeforeAnyAction(string wait)
    {
        using var host = new GuaRuntime(); Ui(host, "buy");
        using var context = new GuaWebSocketContext(Start(host));
        var first = Batch();
        var json = JsonNode.Parse(first.RecordingJson)!;
        json["steps"]!.AsArray().Add(JsonNode.Parse(Batch(wait: wait).RecordingJson)!["steps"]![0]!.DeepClone());
        var batch = first with { Count = 2, RecordingJson = json.ToJsonString() };
        Assert.Equal(ReplayCheck.Unsupported, Playback(context).Check(batch));
    }

    [Theory]
    [InlineData("guarded", "reply")]
    [InlineData("lease", "reply")]
    [InlineData("guarded", "wait")]
    [InlineData("lease", "wait")]
    [InlineData("guarded", "query")]
    [InlineData("lease", "query")]
    [InlineData("guarded", "recheck")]
    [InlineData("lease", "recheck")]
    [InlineData("guarded", "number")]
    [InlineData("lease", "number")]
    [InlineData("guarded", "boolean")]
    [InlineData("lease", "boolean")]
    [InlineData("guarded", "expected")]
    [InlineData("lease", "expected")]
    [InlineData("guarded", "next")]
    [InlineData("lease", "next")]
    public async Task SensitiveReplayDoesNotExposeEchoesThroughSdkDiagnostics(string lane, string stage)
    {
        var marker = stage switch
        {
            "number" => "781492", "boolean" => "false", "expected" => "My private+PIN", _ => "private-replay-非公開"
        };
        using var host = new GuaRuntime();
        void Publish(bool echo)
        {
            host.BeginFrame(echo ? marker : "shop");
            host.RegisterNode(new("buy", "textbox", echo ? marker : "Input", new(0, 0, 10, 10),
                Value: echo ? marker : "pending"));
            host.EndFrame();
        }
        Publish(stage is "wait" or "query");
        var endpoint = Start(host);
        var scalar = stage is "number" or "boolean";
        var samples = 0;
        await using var proxy = !scalar ? null : new GuardedReplyProxy(endpoint, _ => false, (type, bytes) =>
        {
            if (type != "get_ui_tree") return bytes;
            var root = JsonNode.Parse(bytes)!;
            var tree = root["result"]!;
            tree["nodes"]![0]!["value"] = JsonNode.Parse(marker);
            Assert.True(GuaDistribution.ValidateJson("ui-tree.schema.json", tree.ToJsonString()));
            samples++;
            return System.Text.Encoding.UTF8.GetBytes(root.ToJsonString());
        });
        endpoint = proxy?.Endpoint ?? endpoint;
        using var observation = lane == "guarded"
            ? new BridgeObservations(endpoint, GuaObservationProfile.Debug, TimeSpan.FromSeconds(5), 100, 65536) : null;
        using var click = observation?.CreateGuardedUiClick();
        using var context = lane == "lease" ? new GuaWebSocketContext(endpoint) : null;
        var recording = JsonNode.Parse(Batch().RecordingJson)!;
        var step = recording["steps"]![0]!;
        step["action"] = "set_value";
        step["sensitive"] = true;
        step["secretKey"] = "player";
        if (stage == "wait") step["waitCondition"] = "value:buy:ready";
        if (scalar) step["waitCondition"] = "text:buy:ready";
        if (stage == "expected") step["waitCondition"] = "text:buy:" + Uri.EscapeDataString(marker);
        var batch = Batch() with { RecordingJson = recording.ToJsonString(), Timeout = TimeSpan.FromSeconds(5) };
        var read = JsonNode.Parse("""
            {"target":{"source":"ui","selector":{"id":{"value":"buy"}}},"region":"standard","field":"value","valueType":{"type":"string"}}
            """)!.AsObject();
        if (scalar || stage == "expected") read["field"] = "text";
        var policy = new GuardedUiReplayPolicy(["set_value", "click"], [read], 100, 65536, new Dictionary<string, string> { ["player"] = marker });
        IReplayPlayback replay = context is null
            ? new GuaGuardedUiReplay(policy, () => click!, _ => throw new InvalidOperationException("UnexpectedSuffix"),
                () => { }, _ => { }, (_, _) => { }, TimeSpan.FromMilliseconds(5))
            : new GuaUiReplay(context, () => new Lease(lifecycle), (_, _) => ReplayCheck.Approved,
                TimeSpan.FromMilliseconds(5), _ => marker);
        var check = replay.Check(batch);
        var calls = new Calls(() =>
        {
            Assert.True(host.TryConsumeAction(GuaActionType.SetValue, "buy", out var request));
            Assert.True(request.Sensitive && request.Value == marker);
            Publish(true);
            if (stage == "next") host.EmitActionResult(request, true);
            else host.EmitActionResult(request, false, GuaActionError.InvalidArgument);
        }, beforeSend: () => { if (stage == "recheck") Publish(true); });
        if (stage == "next")
        {
            Assert.Equal(ReplayCheck.Approved, check);
            Assert.Equal(ReplayReceiptStatus.Succeeded, (await replay.PlayAsync(batch, calls, default)).Status);
            Assert.Equal(1, calls.Sends);
            // A checkpoint starts a new scheduler invocation with no sensitive step.
            batch = Batch(wait: "value:buy:ready") with { BeforeStep = 1 };
            check = replay.Check(batch);
            calls = new Calls();
        }
        ReplayReceipt? result = null;
        var thrown = await Record.ExceptionAsync(async () => { result = await replay.PlayAsync(batch, calls, default); });
        var error = thrown ?? result?.OriginalException;
        Assert.NotNull(error);
        Assert.DoesNotContain(marker, error.ToString());
        Assert.Equal(stage == "reply" ? 1 : 0, calls.Sends);
        if (scalar) Assert.True(samples > 0);
        if (stage == "expected")
        {
            Assert.Equal(lane == "guarded" ? ReplayCheck.Unsupported : ReplayCheck.Approved, check);
            Assert.IsType<InvalidDataException>(error);
            return;
        }
        Assert.Equal(ReplayCheck.Approved, check);
        if (stage != "reply") Assert.IsType<ReplayPrivateObservationException>(error);
        else
        {
            Assert.Equal(ReplayReceiptStatus.Failed, result!.Status);
            Assert.Equal(GuaActionFailureKind.Failed, Assert.IsType<GuaActionException>(error).Kind);
        }
    }

    [Fact]
    public async Task MissingLeasedUiSupplyInSuffixPreventsEarlierClick()
    {
        using var host = new GuaRuntime(); Ui(host, "buy");
        using var context = new GuaWebSocketContext(Start(host));
        var first = Batch();
        var json = JsonNode.Parse(first.RecordingJson)!;
        var suffix = json["steps"]![0]!.DeepClone();
        suffix["action"] = "set_value";
        suffix["sensitive"] = true;
        suffix["secretKey"] = "player";
        json["steps"]!.AsArray().Add(suffix);
        var batch = first with { Count = 2, RecordingJson = json.ToJsonString() };
        var resolves = 0;
        var replay = new GuaUiReplay(context, () => new Lease(lifecycle), (_, _) => ReplayCheck.Approved,
            TimeSpan.FromMilliseconds(5), key => { Assert.Equal("player", key); resolves++; return null; });
        var calls = new Calls();
        var receipt = await replay.PlayAsync(batch, calls, default);
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status);
        Assert.Equal(0, calls.Sends);
        Assert.Equal(1, resolves);
        Assert.False(host.TryConsumeAction(GuaActionType.Click, "buy", out _));
    }

    [Fact]
    public void BothUiAdaptersValidateDerivedSelectorsBeforeAdmission()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy");
        using var context = new GuaWebSocketContext(Start(runtime));
        var batch = Batch(target: "\"role\":\"button\",\"name\":\"\"");
        var policy = new GuardedUiReplayPolicy(["click"], [], 100, 65536);
        Assert.True(GuaDistribution.ValidateJson("recording.schema.json", batch.RecordingJson));
        Assert.False(policy.Supports(batch));
        Assert.Equal(ReplayCheck.Unsupported, Playback(context).Check(batch));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UiPreflightRejectsGameInputBeforeAdmission(bool mixed)
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy"); using var context = new GuaWebSocketContext(Start(runtime));
        var admissions = 0;
        var replay = new GuaUiReplay(context, () => new Lease(lifecycle), (_, _) => { admissions++; return ReplayCheck.Approved; }, TimeSpan.FromMilliseconds(5));
        // Public 1.1.1's UI enum rejects game_input during parsing already. Do not
        // mistake that existing refusal for a pre-fix capability-check reproduction.
        Assert.DoesNotContain("game_input", Enum.GetNames<GuaRecordedAction>());
        var batch = GameBatch();
        if (mixed)
        {
            var json = System.Text.Json.Nodes.JsonNode.Parse(batch.RecordingJson)!;
            json["steps"]!.AsArray().Insert(0, System.Text.Json.Nodes.JsonNode.Parse(Batch().RecordingJson)!["steps"]![0]!.DeepClone());
            batch = batch with { Count = 3, RecordingJson = json.ToJsonString(), OffsetBaseMilliseconds = 0 };
        }
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(batch)); Assert.Equal(0, admissions);
    }

    [Fact]
    public async Task UiRecordedPreflightRejectsResponseCoupledSchedule()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy"); using var context = new GuaWebSocketContext(Start(runtime));
        var admissions = 0;
        var replay = new GuaUiReplay(context, () => new Lease(lifecycle), (_, _) => { admissions++; return ReplayCheck.Approved; }, TimeSpan.FromMilliseconds(5));
        var first = Batch("recorded"); var json = System.Text.Json.Nodes.JsonNode.Parse(first.RecordingJson)!;
        var second = json["steps"]![0]!.DeepClone(); second["relativeMilliseconds"] = 100;
        json["steps"]!.AsArray().Add(second);
        var batch = first with { Count = 2, RecordingJson = json.ToJsonString() };
        GuaRecordingFile.Validate(JsonSerializer.Deserialize<GuaRecording>(batch.RecordingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!);
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(batch)); Assert.Equal(0, admissions);
        var calls = new Calls(); var receipt = await replay.PlayAsync(batch, calls, default);
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status); Assert.Equal(0, receipt.CompletedSteps);
        Assert.IsType<NotSupportedException>(receipt.OriginalException); Assert.Equal(0, calls.Sends);
    }
    [Fact]
    public async Task PublishedPlaybackPreservesWaitAndConfirmsRealNativeAction()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy");
        using var context = new GuaWebSocketContext(Start(runtime)); var replay = Playback(context);
        var batch = Batch(wait: "visible:buy"); Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var calls = new Calls(() =>
        {
            lock (lifecycle)
            {
                Assert.True(runtime.TryConsumeAction(GuaActionType.Click, "buy", out var request));
                runtime.EmitActionResult(request, true);
            }
        });
        var receipt = await replay.PlayAsync(batch, calls, default);
        Assert.Equal(ReplayReceiptStatus.Succeeded, receipt.Status); Assert.Equal(1, receipt.CompletedSteps);
        Assert.Equal(1, calls.Sends); Assert.True(receipt.NeutralConfirmed);
    }
    [Fact]
    public void TrustedUiAdmissionExceptionIsNotMisclassifiedAsUnsupported()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy");
        using var context = new GuaWebSocketContext(Start(runtime)); var original = new ArgumentException("admission fault");
        var replay = new GuaUiReplay(context, () => new Lease(lifecycle), (_, _) => throw original, TimeSpan.FromMilliseconds(5));
        Assert.Same(original, Assert.Throws<ArgumentException>(() => replay.Check(Batch())));
    }
    [Fact]
    public void RecordedTimingCannotSilentlyDropExistingWait()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy");
        using var context = new GuaWebSocketContext(Start(runtime));
        Assert.Equal(ReplayCheck.Unsupported, Playback(context).Check(Batch("recorded", "visible:buy")));
    }
    [Fact]
    public async Task MultipleSameSelectorMatchesRejectWithoutRepairOrEnqueue()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy", "another");
        using var context = new GuaWebSocketContext(Start(runtime)); var calls = new Calls();
        await Assert.ThrowsAnyAsync<Exception>(() => Playback(context).PlayAsync(Batch(target: "\"role\":\"button\",\"name\":\"Buy\""), calls, default).AsTask());
        Assert.Equal(0, calls.Sends); Assert.False(runtime.TryConsumeAction(GuaActionType.Click, "buy", out _));
        Assert.False(runtime.TryConsumeAction(GuaActionType.Click, "another", out _));
    }
    [Fact]
    public async Task SessionResetAfterNativeCompletionDoesNotConfirmOldAction()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy"); var endpoint = Start(runtime);
        using var context = new GuaWebSocketContext(endpoint); using var control = new GuaWebSocketContext(endpoint);
        var calls = new Calls(() =>
        {
            lock (lifecycle)
            {
                Assert.True(runtime.TryConsumeAction(GuaActionType.Click, "buy", out var request));
                runtime.EmitActionResult(request, true); control.Reset();
            }
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Playback(context).PlayAsync(Batch(), calls, default).AsTask());
        Assert.Equal("ReplaySessionChanged", error.Message); Assert.Equal(1, calls.Sends);
    }

    private sealed class SegmentClock : IGuaSegmentRealtime
    {
        public double Milliseconds { get; private set; }
        public void Advance(double milliseconds) => Milliseconds += milliseconds;
        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Advance(delay.TotalMilliseconds);
            return Task.CompletedTask;
        }
    }

    private sealed class TimedHost : IGuaTimedSegmentHost
    {
        public bool OrderedApplication => true;
        public bool ApplicationTimes => false;
        public bool SameTickApplication => false;
        public string? SimulationScope => null;
        public double SimulationMilliseconds => 0;
        public string? ExecutionFailureCode { get { CleanupFault("health"); return null; } }
        public bool IsNeutral { get { CleanupFault("neutral"); return true; } }
        public GuaTimedSegment? Segment;
        public int Releases, Ends;
        public Exception? SendFault { get; set; }
        public bool CompletionSuccess = true;
        public double? AppliedTime;
        public string? CleanupFaultAt { get; set; }
        public Exception? OriginalCleanupFault { get; set; }
        public Action? OnSend { get; set; }
        public List<GuaTimedInput> Sent { get; } = [];
        public void Begin(GuaTimedSegment segment) => Segment = segment;
        public ulong Send(GuaTimedInput input, JsonElement? secret, Action boundary)
        {
            boundary(); if (SendFault is { } fault) throw fault;
            Sent.Add(input); OnSend?.Invoke(); return (ulong)Sent.Count;
        }
        private void CleanupFault(string phase) { if (Releases > 0 && CleanupFaultAt == phase) throw OriginalCleanupFault!; }
        public GuaTimedCompletion? Poll(ulong id) { CleanupFault("poll"); return new(id == 100 || CompletionSuccess, HostAppliedMilliseconds: id == 100 ? null : AppliedTime); }
        public ulong ReleaseAll() { Releases++; CleanupFault("release"); return 100; }
        public void End() { Ends++; CleanupFault("end"); }
    }
    [Theory]
    [InlineData("100.000000000000000000000000000001")]
    [InlineData("100.1")]
    public void FractionalRecordingTimeNeverGetsRoundedIntoAnApprovedBatch(string token)
    {
        var host = new TimedHost();
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        var original = GameBatch();
        var invalid = original with { RecordingJson = original.RecordingJson.Replace(":100,", ":" + token + ",", StringComparison.Ordinal) };
        Assert.NotEqual(original, invalid);
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(invalid));
    }

    private static ReplayBatch GameBatch() => new(0, 2,
        """{"schemaVersion":2,"steps":[{"action":"game_input","operation":"key_down","arguments":{"code":"KeyA","leaseMs":5000},"relativeMilliseconds":100,"sensitive":false},{"action":"game_input","operation":"key_up","arguments":{"code":"KeyA"},"relativeMilliseconds":100,"sensitive":false}]}""",
        "recorded", 100, TimeSpan.FromSeconds(2));
    private static GuaReplayTimingPolicy Timing(bool strict = false) => new(1000, 100, 100, GuaSegmentClock.Realtime, strict, strict);

    [Fact]
    public void MissingInputDataOrSecretResolverCannotReachAdmission()
    {
        var host = new TimedHost();
        var replay = new GuaTimedReplay(host, (_, _) => throw new InvalidOperationException("unexpected admission"), Timing());
        var key = GameBatch();
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(key with
            { RecordingJson = key.RecordingJson.Replace("\"code\":\"KeyA\",", "") }));
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(key with
            { RecordingJson = key.RecordingJson.Replace("\"leaseMs\":5000", "\"leaseMs\":-5") }));
        var sensitive = new ReplayBatch(0, 1,
            """{"schemaVersion":2,"steps":[{"action":"game_input","operation":"text_input","arguments":{},"relativeMilliseconds":0,"sensitive":true,"secretKey":"input"}]}""",
            "recorded", 0, TimeSpan.FromSeconds(2));
        Assert.Equal(ReplayCheck.SecretUnavailable, replay.Check(sensitive));
        Assert.Null(host.Segment); Assert.Empty(host.Sent);
    }

    [Fact]
    public async Task NativeHostRequiresNewConsentDespiteRecordedConfirmation()
    {
        using var runtime = new GuaRuntime();
        runtime.EnableGameInput(GuaGameInputCapabilities.Semantic, () => { });
        runtime.PublishGameInputActions("shop", [new("buy", "Buy", GuaGameInputValueType.Button, RequiresConfirmation: true)]);
        var confirmations = 0;
        var host = new GuaRuntimeSegmentHost(runtime, true, confirmation: action =>
        {
            Assert.Equal("buy", action.Id);
            confirmations++;
            return false;
        });
        var batch = new ReplayBatch(0, 1,
            """{"schemaVersion":2,"steps":[{"action":"game_input","operation":"press_game_input_action","arguments":{"actionId":"buy","confirmed":true},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false}]}""",
            "recorded", 0, TimeSpan.FromSeconds(2));
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing(), _ => GuaGameInputValueType.Button);
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        var calls = new Calls();
        await Assert.ThrowsAsync<InvalidOperationException>(() => replay.PlayAsync(batch, calls, default).AsTask());
        Assert.Equal(1, confirmations);
        Assert.Equal(0, calls.Sends);
        Assert.False(runtime.TryConsumeGameInput(out _));
    }

    [Fact]
    public void SemanticTypeProviderFaultKeepsOriginalException()
    {
        var original = new ArgumentException("semantic provider fault");
        var batch = new ReplayBatch(0, 1,
            """{"schemaVersion":2,"steps":[{"action":"game_input","operation":"press_game_input_action","arguments":{"actionId":"jump"},"relativeMilliseconds":0,"sensitive":false}]}""",
            "recorded", 0, TimeSpan.FromSeconds(2));
        var host = new TimedHost();
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing(), _ => throw original);
        Assert.Same(original, Assert.Throws<ArgumentException>(() => replay.Check(batch)));
        Assert.Empty(host.Sent); Assert.Null(host.Segment);
    }
    [Fact]
    public async Task SecretProviderFaultSurvivesPublicGuaSanitization()
    {
        var original = new IOException("secret provider fault");
        var batch = new ReplayBatch(0, 1,
            """{"schemaVersion":2,"steps":[{"action":"game_input","operation":"text_input","arguments":{},"relativeMilliseconds":0,"sensitive":true,"secretKey":"input"}]}""",
            "recorded", 0, TimeSpan.FromSeconds(2));
        var host = new TimedHost();
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing(), secretResolver: _ => throw original);
        Assert.Equal(ReplayCheck.Approved, replay.Check(batch));
        Assert.Same(original, await Assert.ThrowsAsync<IOException>(() => replay.PlayAsync(batch, new Calls(), default).AsTask()));
        Assert.Contains(nameof(SecretProviderFaultSurvivesPublicGuaSanitization), original.StackTrace);
        Assert.Empty(host.Sent); Assert.Null(host.Segment);
    }

    [Fact]
    public async Task PublicTimedImportKeepsEqualOffsetOrderAndNormalRelease()
    {
        var host = new TimedHost(); var calls = new Calls();
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        Assert.Equal(ReplayCheck.Approved, replay.Check(GameBatch()));
        var receipt = await replay.PlayAsync(GameBatch(), calls, default);
        Assert.Equal(ReplayReceiptStatus.Succeeded, receipt.Status); Assert.Equal(2, receipt.CompletedSteps);
        Assert.Equal("legacy-unknown", host.Segment!.TimingProvenance);
        Assert.Equal(new long[] { 0, 0 }, host.Sent.Select(x => x.OffsetMilliseconds));
        Assert.Equal(new[] { GuaGameInputOperation.Down, GuaGameInputOperation.Up }, host.Sent.Select(x => x.Operation));
        Assert.Equal(1, host.Releases); Assert.Equal(1, host.Ends); Assert.True(receipt.NeutralConfirmed);
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GoalClosureSettlesOnlyActualTimedPrefixAndRequiresSuccessfulReceipts(bool completionSuccess)
    {
        var host = new TimedHost { CompletionSuccess = completionSuccess }; var calls = new Calls(goalStopAt: 1);
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        var receipt = await replay.PlayAsync(GameBatch(), calls, default, new SegmentClock());
        Assert.Equal(completionSuccess ? ReplayReceiptStatus.Succeeded : ReplayReceiptStatus.Failed, receipt.Status);
        Assert.Equal(1, receipt.CompletedSteps); Assert.Equal(1, calls.Sends); Assert.Single(host.Sent);
        Assert.True(receipt.NeutralConfirmed); Assert.True(host.Releases >= 1); Assert.Equal(1, host.Ends);
    }
    [Fact]
    public async Task LateFirstSendFailsBeforeGoalClosure()
    {
        var clock = new SegmentClock();
        var policy = Timing();
        var host = new TimedHost { OnSend = () => clock.Advance(policy.MaxLatenessMilliseconds + 1) };
        var calls = new Calls(goalStopAt: 1);
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, policy);
        var receipt = await replay.PlayAsync(GameBatch(), calls, default, clock);
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status);
        Assert.True(receipt.TimingViolation);
        Assert.Equal(GuaSegmentOutcome.Late, replay.LastResult!.Outcome);
        Assert.Equal("send-exceeded-max-lateness", replay.LastResult.FailureCode);
        Assert.Equal(1, receipt.CompletedSteps);
        Assert.Single(host.Sent);
        Assert.True(receipt.NeutralConfirmed);
    }

    [Fact]
    public async Task GoalClosureCannotHideMeasuredApplicationTimingFailure()
    {
        var host = new TimedHost { AppliedTime = 500 }; var calls = new Calls(goalStopAt: 1);
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        var receipt = await replay.PlayAsync(GameBatch(), calls, default, new SegmentClock());
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status); Assert.Equal(1, receipt.CompletedSteps);
        Assert.Single(host.Sent); Assert.True(host.Releases >= 1);
    }
    [Fact]
    public async Task GoalClosureStopsPublicUiAfterConfirmedNativePrefix()
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy");
        using var context = new GuaWebSocketContext(Start(runtime));
        var batch = Batch(); var json = System.Text.Json.Nodes.JsonNode.Parse(batch.RecordingJson)!;
        json["steps"]!.AsArray().Add(json["steps"]![0]!.DeepClone()); batch = batch with { Count = 2, RecordingJson = json.ToJsonString() };
        var calls = new Calls(() =>
        {
            lock (lifecycle)
            {
                Assert.True(runtime.TryConsumeAction(GuaActionType.Click, "buy", out var request));
                runtime.EmitActionResult(request, true);
            }
        }, goalStopAt: 1);
        var receipt = await Playback(context).PlayAsync(batch, calls, default);
        Assert.Equal(ReplayReceiptStatus.Succeeded, receipt.Status); Assert.Equal(1, receipt.CompletedSteps);
        Assert.Equal(1, calls.Sends); Assert.False(runtime.TryConsumeAction(GuaActionType.Click, "buy", out _));
    }
    [Theory]
    [InlineData("success", ReplayReceiptStatus.Succeeded, 1)]
    [InlineData("failure", ReplayReceiptStatus.Failed, 1)]
    [InlineData("missing", ReplayReceiptStatus.Unconfirmed, 0)]
    public async Task GoalClosesOnlyUnsentUiWaitAndPreservesPendingResult(string mode, ReplayReceiptStatus status, int completed)
    {
        using var runtime = new GuaRuntime(); Ui(runtime, "buy");
        using var context = new GuaWebSocketContext(Start(runtime));
        using var closed = new CancellationTokenSource();
        var batch = Batch();
        var json = System.Text.Json.Nodes.JsonNode.Parse(batch.RecordingJson)!;
        var suffix = json["steps"]![0]!.DeepClone();
        suffix["waitCondition"] = "visible:never";
        json["steps"]!.AsArray().Add(suffix);
        batch = batch with { Count = 2, RecordingJson = json.ToJsonString() };
        var calls = new Calls(() =>
        {
            lock (lifecycle)
            {
                Assert.True(runtime.TryConsumeAction(GuaActionType.Click, "buy", out var request));
                closed.Cancel();
                if (mode != "missing")
                    runtime.EmitActionResult(request, mode == "success", mode == "success" ? GuaActionError.None : GuaActionError.InvalidArgument);
            }
        }, goalStopAt: 1) { DispatchClosed = closed.Token };
        var playback = Playback(context);
        Assert.Equal(ReplayCheck.Approved, playback.Check(batch));
        var result = await playback.PlayAsync(batch, calls, default);
        Assert.Equal(status, result.Status);
        Assert.Equal(completed, result.CompletedSteps);
        Assert.Equal(1, calls.Sends);
        Assert.False(runtime.TryConsumeAction(GuaActionType.Click, "buy", out _));
    }
    [Fact]
    public void StrictTimingRejectsHostWithoutMeasuredCapability()
    {
        var host = new TimedHost(); var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing(true));
        Assert.Equal(ReplayCheck.Unsupported, replay.Check(GameBatch()));
        Assert.Null(host.Segment); Assert.Empty(host.Sent);
    }
    [Fact]
    public async Task PublicTimedExceptionRetainsOriginalAndStillRunsFreshSafetyRelease()
    {
        var original = new IOException("host dispatch fault"); var host = new TimedHost { SendFault = original };
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        var receipt = await replay.PlayAsync(GameBatch(), new Calls(), default);
        Assert.Equal(ReplayReceiptStatus.Unconfirmed, receipt.Status); Assert.Same(original, receipt.OriginalException);
        // A dispatch fault without a request ID cannot settle the ordinary request or prove neutral.
        Assert.Equal(1, host.Releases); Assert.Equal(1, host.Ends); Assert.False(receipt.NeutralConfirmed);
    }
    [Theory]
    [InlineData("release")]
    [InlineData("end")]
    [InlineData("poll")]
    [InlineData("health")]
    [InlineData("neutral")]
    public async Task TimedCleanupPreservesOriginalAbsorbedHostFault(string phase)
    {
        var original = new IOException("cleanup host fault");
        var host = new TimedHost { CleanupFaultAt = phase, OriginalCleanupFault = original };
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        var receipt = await replay.PlayAsync(GameBatch(), new Calls(), default);
        Assert.Equal(ReplayReceiptStatus.Failed, receipt.Status); Assert.False(receipt.NeutralConfirmed);
        Assert.Same(original, receipt.OriginalException); Assert.Equal(1, host.Ends);
    }
    [Fact]
    public async Task CancellationAfterHoldStillRunsIndependentGuaSafetyRelease()
    {
        using var cancellation = new CancellationTokenSource(); var host = new TimedHost { OnSend = cancellation.Cancel };
        var replay = new GuaTimedReplay(host, (_, _) => ReplayCheck.Approved, Timing());
        var receipt = await replay.PlayAsync(GameBatch(), new Calls(), cancellation.Token);
        Assert.NotEqual(ReplayReceiptStatus.Succeeded, receipt.Status);
        Assert.Equal(GuaGameInputOperation.Down, Assert.Single(host.Sent).Operation);
        Assert.Equal(2, host.Releases); Assert.Equal(1, host.Ends); Assert.True(receipt.NeutralConfirmed);
    }
}
