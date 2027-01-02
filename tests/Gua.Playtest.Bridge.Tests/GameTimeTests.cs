using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

// Fake a game thread at the public protocol, including the publication barrier.
// No wall sleeps, deterministic injected decision latency and one-shot replies.
public sealed class GameTimeTests
{
    private static readonly GameTimeSettings Step = new(GameTimeSettings.Step, 10, RequiredScope: ["gameLogic"]);
    private static readonly GameTimeSettings Slow = new(GameTimeSettings.Slow, Scale: .5, RequiredScope: ["gameLogic"]);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(8);
    private static GuaGameTime Open(Wire wire, GameTimeSettings? settings = null) =>
        new(settings ?? Step, new GameInputTimeOwner(wire), TimeSpan.FromSeconds(2));

    private static Wire NetworkWire()
    {
        var device = Guid.NewGuid();
        var proof = $"network_playtest_v1.{device:N}.approved.{Guid.NewGuid():N}";
        var profile = new RuntimeNetworkProfile(device, "wss://game:7000", false, "approved");
        var pair = profile.BindControl(new(device, "wss://game:7001", false, "approved"), new string('a', 64));
        pair.BindPlayer(new("2", "", "", null, 1, "", [proof]), "player", "source", 7);
        return new() { Authenticated = true, Network = pair, NetworkProof = proof };
    }

    [Theory]
    [InlineData("device")]
    [InlineData("build")]
    [InlineData("restart")]
    [InlineData("unsupported")]
    [InlineData("duplicate")]
    public async Task NetworkIdentityMustMatchBeforeAcquire(string fault)
    {
        var wire = NetworkWire();
        var parts = wire.NetworkProof!.Split('.');
        parts[fault == "device" ? 1 : fault == "build" ? 2 : 3] = Guid.NewGuid().ToString("N");
        wire.NetworkProof = fault == "unsupported" ? null : string.Join('.', parts);
        if (fault == "duplicate")
        {
            var good = NetworkWire();
            var proof = good.NetworkProof!;
            Assert.Throws<InvalidDataException>(() => good.Network!.BindPlayer(
                new("2", "", "", null, 1, "", [proof, proof]), "player", "source", 7));
        }
        using var control = Open(wire);
        await Assert.ThrowsAsync<InvalidDataException>(() => control.PrepareAsync("source", 7, Budget, default).AsTask());
        Assert.Equal(["get_version"], wire.Commands);
        Assert.Equal(fault == "unsupported" ? "unsupported" : "source", control.Report(0).Diagnostic);
    }

    [Theory]
    [InlineData("other", 7, "source")]
    [InlineData("source", 8, "epoch")]
    public async Task NetworkControllerCannotSubstituteItsOwnIdentity(string source, int epoch, string code)
    {
        var wire = NetworkWire();
        wire.Source = source;
        wire.Epoch = (ulong)epoch;
        using var control = Open(wire);
        await Assert.ThrowsAsync<InvalidDataException>(() => control.PrepareAsync(source, (ulong)epoch, Budget, default).AsTask());
        Assert.Equal(["get_version", "get_observe_snapshot"], wire.Commands);
        Assert.Equal(code, control.Report(0).Diagnostic);
    }

    [Fact]
    public async Task NetworkRecoveryCannotConfirmCleanupFromRestartWithReusedEpoch()
    {
        var wire = NetworkWire();
        var observer = wire.Observer = new Wire { Authenticated = true, Network = wire.Network,
            NetworkProof = NetworkWire().NetworkProof };
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        wire.Change = (type, _) => wire.Disconnected = type == "game_time_step";
        await Assert.ThrowsAsync<IOException>(() => control.StepAsync(default).AsTask());
        Assert.False(await control.ReleaseAsync(default));
        Assert.Single(wire.Commands, command => command == "game_time_step");
        Assert.Equal(["get_version"], observer.Commands);
        Assert.Equal("unconfirmed", control.Report(0).InputRelease);
        Assert.Equal("unconfirmed", control.Report(0).Restoration);
    }

    private sealed class Calls : IReplayCalls
    {
        public int Sent;
        public bool RefusePoll, RefuseBoundary;
        public void VerifyStepBoundary()
        {
            if (RefuseBoundary) throw new TimeoutException("Expired at dispatch");
        }
        public ValueTask<(bool Found, T Result, bool Succeeded)> PollAsync<T>(int actionIndex,
            Func<(bool Found, T Result, bool Succeeded)> callback, CancellationToken token)
        {
            var reply = callback();
            if (RefusePoll) throw new TimeoutException("Expired after polling");
            return ValueTask.FromResult(reply);
        }
        public ValueTask<T> ReadAsync<T>(Func<T> read, CancellationToken token) => ValueTask.FromResult(read());
        public ValueTask<T> SendAsync<T>(int index, Func<Action, ReplaySend<T>> send, CancellationToken token)
        {
            Assert.Equal(Sent, index);
            var reply = send(() => { token.ThrowIfCancellationRequested(); Sent++; });
            if (!RefusePoll) reply.ConfirmRejection?.Invoke();
            return ValueTask.FromResult(reply.Value);
        }
    }

    internal sealed class Wire : IGameTimeChannel
    {
        internal readonly List<string> Commands = [];
        internal bool Supported = true, Disconnected, Held, FailHold, Closed;
        internal bool Paired;
        public NetworkPlaytest? Network { get; init; }
        internal string? NetworkProof;
        internal string? MissingInput;
        public bool Authenticated { get; init; }
        internal string? Reject;
        internal Func<string, bool>? Busy;
        internal string Profile = "debug", Source = "source";
        internal ulong Epoch = 7;
        internal int Position;
        internal Action<string, JsonObject>? Change;
        internal Action<string, JsonObject>? ChangeReply;
        internal Wire? Observer;
        public IGameTimeChannel? NewObserver() => Observer;
        internal readonly JsonObject Map = JsonNode.Parse("""
            {"schemaVersion":1,"sessionEpoch":7,"revision":12,"context":"level-1","actions":[
              {"id":"right","description":"Move","valueType":"button","holdable":true,"active":true,
              "bindings":[],"risk":"safe","requiresConfirmation":false}]}
            """)!.AsObject();
        internal readonly JsonObject State = JsonNode.Parse("""
            {"schemaVersion":1,"sessionEpoch":7,"gameLogic":true,"timers":false,"physics":false,"tickUs":20000,
             "canPause":true,"canResume":true,"canStep":true,"canScale":true,"maxStepTicks":50,"maxLeaseMs":30000,
             "minScale":0.1,"maxScale":0.9,"controlled":false,"owned":false,"controlId":0,"paused":false,"scale":0.8,
             "tick":20,"gameTimeUs":400000,"stepId":0,"stepState":"idle","requestedTicks":0,"advancedTicks":0,
             "publishedFrame":0,"lastEnd":"none","restored":false,"cleanup":"none","faulted":false}
            """)!.AsObject();
        private bool paused;
        private double scale;
        private int step, ticks = 20, input;
        private string? operation;
        private void Advance(int count)
        {
            ticks += count;
            State["tick"] = ticks;
            State["gameTimeUs"] = ticks * 20000L;
            if (Held) Position += count;
        }
        public void Decision(int milliseconds)
        {
            if (!State["paused"]!.GetValue<bool>()) Advance((int)(milliseconds * State["scale"]!.GetValue<double>() / 20));
        }
        public ValueTask<JsonElement> ExchangeAsync(JsonObject request, CancellationToken token, Action? beforeSend = null)
        {
            static ValueTask<JsonElement> Reply(object value) => ValueTask.FromResult(JsonSerializer.SerializeToElement(value));
            token.ThrowIfCancellationRequested();
            if (Disconnected || Closed) throw new IOException("private/local/host");
            var type = request["type"]!.GetValue<string>();
            beforeSend?.Invoke();
            Commands.Add(type);
            if (type.StartsWith("game_time_", StringComparison.Ordinal) && type != "game_time_acquire")
                Assert.Equal(42UL, request["controlId"]!.GetValue<ulong>());
            if (type.StartsWith("guarded_", StringComparison.Ordinal))
            {
                Assert.Equal(7UL, request["expectedSessionEpoch"]!.GetValue<ulong>());
                Assert.Equal(Paired || Network is not null ? 1 : 0, request["expectedProfile"]!.GetValue<int>());
                Assert.Equal(type == "guarded_press_physical_key" || operation == "guarded_press_physical_key" ? 0UL : 12UL, request["expectedRevision"]!.GetValue<ulong>());
            }
            if (Busy?.Invoke(type) == true)
                return ValueTask.FromResult(GameTimeChannel.ParseReply(JsonSerializer.SerializeToElement(new
                    { id = 5, ok = false, error = "busy" }), 5, type, Authenticated));
            if (type == Reject)
                return ValueTask.FromResult(GameTimeChannel.ParseReply(JsonSerializer.SerializeToElement(new
                    { id = 5, ok = false, error = "Gua game input rejected: invalid_value" }), 5, type));
            switch (type)
            {
                case "get_version":
                    return Reply(new { protocolSchemaVersion = "2", abiVersion = 1,
                        capabilities = new[] { "observe_v1", "guarded_dispatch_v1", "semantic_game_input_v1", "raw_keyboard_input_v1",
                            "game_input_lease_v1", Supported ? "game_time_v1" : "unknown", Paired ? "local_playtest_v1" : NetworkProof ?? "version_v1" }
                            .Where(name => name != MissingInput) });
                case "get_observe_snapshot":
                    return Reply(new { document = new { profile = Profile, sourceId = Source, sessionEpoch = Epoch } });
                case "get_game_input_actions":
                    ChangeReply?.Invoke(type, Map);
                    return Reply(Map);
                case "guarded_set_game_input_action":
                    Assert.True(request["value"]!.GetValue<bool>());
                    Assert.Equal("right", request["actionId"]!.GetValue<string>());
                    goto case "guarded_release_game_input_action";
                case "guarded_press_physical_key":
                    Assert.Equal(5000, request["leaseMs"]!.GetValue<int>());
                    goto case "guarded_press_game_input_action";
                case "guarded_press_game_input_action":
                case "guarded_release_game_input_action":
                case "release_all_game_inputs":
                    operation = type;
                    return Reply(new { requestId = ++input });
                case "guarded_poll_game_input":
                case "poll_game_input":
                    Assert.Equal((ulong)input, request["requestId"]!.GetValue<ulong>());
                    bool hold = operation == "guarded_set_game_input_action";
                    bool succeeded = !hold || !FailHold;
                    Held = hold && succeeded;
                    operation = null;
                    var terminal = JsonSerializer.SerializeToNode(new { requestId = input, sessionEpoch = 7, completed = true, succeeded, errorCode = succeeded ? 0 : -1 })!.AsObject();
                    ChangeReply?.Invoke(type, terminal);
                    return Reply(terminal);
                case "get_game_input_state":
                    ChangeReply?.Invoke(type, State);
                    return Reply(new { schemaVersion = 1, held = Held ? new[] { "right" } : [] });
                case "game_time_acquire":
                    Assert.Equal(Epoch, request["expectedSessionEpoch"]!.GetValue<ulong>());
                    paused = State["paused"]!.GetValue<bool>(); scale = State["scale"]!.GetValue<double>();
                    State["controlled"] = true; State["owned"] = true; State["controlId"] = 42;
                    break;
                case "game_time_pause": State["paused"] = true; break;
                case "game_time_resume": State["paused"] = false; break;
                case "game_time_slow": State["scale"] = request["scale"]!.DeepClone(); break;
                case "game_time_step":
                    Assert.True(State["paused"]!.GetValue<bool>());
                    Assert.Null(operation);
                    State["stepState"] = "pending"; State["stepId"] = ++step;
                    State["requestedTicks"] = request["ticks"]!.DeepClone(); State["advancedTicks"] = 0; State["publishedFrame"] = 0;
                    break;
                case "get_game_time" when State["stepState"]!.GetValue<string>() == "pending":
                    var count = State["requestedTicks"]!.GetValue<int>();
                    Advance(count); State["advancedTicks"] = count; State["stepState"] = "publishing";
                    break;
                case "get_game_time" when State["stepState"]!.GetValue<string>() == "publishing":
                    State["stepState"] = "completed"; State["publishedFrame"] = step + 50;
                    break;
                case "get_game_time": break;
                case "game_time_release":
                    State["paused"] = paused; State["scale"] = scale; State["restored"] = true;
                    State["controlled"] = false; State["owned"] = false; State["cleanup"] = "confirmed"; State["lastEnd"] = "released";
                    if (State["stepState"]!.GetValue<string>() is "pending" or "publishing") State["stepState"] = "aborted";
                    Held = false;
                    break;
                default: throw new InvalidOperationException(type);
            }
            Change?.Invoke(type, State);
            return Reply(State);
        }
        public void Dispose() => Closed = true;
    }

    [Theory]
    [InlineData("another-game", 7, "source")]
    [InlineData("source", 8, "epoch")]
    public async Task DifferentGameOrRestartHasDistinctDiagnosticAndNeverAcquires(string source, int epoch, string diagnostic)
    {
        var wire = new Wire { Source = source, Epoch = (ulong)epoch };
        using var control = Open(wire);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            control.PrepareAsync("source", 7, Budget, default).AsTask());
        Assert.Equal("TimeControlUnavailable", error.Message);
        Assert.Equal(["get_version", "get_observe_snapshot"], wire.Commands);
        Assert.True(await control.ReleaseAsync(default));
        var result = control.Report(null);
        Assert.Null(result.AppliedMode);
        Assert.Equal("not-required", result.Restoration);
        Assert.Equal(diagnostic, result.Diagnostic);
        Assert.NotNull(GameTimeReport.Read(JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web)));
    }

    [Theory]
    [InlineData(40, false)]
    [InlineData(800, false)]
    [InlineData(2400, false)]
    [InlineData(800, true)]
    [InlineData(1, true, true)]
    [InlineData(2400, true, true)]
    public async Task SameHorizontalMoveIgnoresDecisionLatencyAndUsesOnlyOneTimedOwner(int latencyMs, bool paired, bool network = false)
    {
        var wire = network ? NetworkWire() : new Wire { Paired = paired, Authenticated = paired };
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        var host = new GuaGameTime.StepHost(control, ["right"], 10);
        await host.CheckButtonAsync("right", default);
        var calls = new Calls();
        for (int i = 1; i <= 2; i++)
        {
            wire.Decision(latencyMs);
            var receipt = await host.PlayHoldAsync("right", 2800, 800, calls, default);
            Assert.Null(receipt.OriginalException);
            Assert.Equal(ReplayReceiptStatus.Succeeded, receipt.Status);
            Assert.True(receipt.NeutralConfirmed);
            Assert.Equal(2, calls.Sent);
            calls.Sent = 0;
            Assert.Equal(i * 10, wire.Position);
            Assert.Equal((ulong)i + 50, control.PublishedFrame);
            Assert.False(wire.Held);
            Assert.True(wire.State["paused"]!.GetValue<bool>());
            Assert.True(host.LastResult!.CleanupSucceeded);
            Assert.All(host.LastResult.Inputs, input => Assert.Null(input.HostAppliedMilliseconds));
        }
        Assert.Equal(2, wire.Commands.Count(c => c == "game_time_step"));
        Assert.True(wire.Commands.IndexOf("guarded_poll_game_input") < wire.Commands.IndexOf("game_time_step"));
        Assert.True(wire.Commands.IndexOf("game_time_step") < wire.Commands.IndexOf("guarded_release_game_input_action"));
        Assert.True(await control.ReleaseAsync(default));
        var result = control.Report(2L * latencyMs * 1000);
        Assert.Equal(20UL, result.AdvancedTicks); Assert.Equal(400000UL, result.GameElapsedUs);
        Assert.Equal("confirmed", result.Restoration); Assert.Equal("confirmed", result.InputRelease);
        Assert.False(wire.State["paused"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("game_time_acquire")]
    [InlineData("game_time_pause")]
    [InlineData("game_time_resume")]
    [InlineData("game_time_slow")]
    public async Task ARefusedSetupDuringAnActiveTickRechecksTheSameHostBeforeProceeding(string command)
    {
        var refused = false;
        var wire = new Wire { Paired = true, Authenticated = true };
        wire.State["paused"] = command == "game_time_resume";
        wire.Busy = type =>
        {
            if (type != command || refused) return false;
            refused = true;
            return true;
        };
        using var control = Open(wire, command is "game_time_resume" or "game_time_slow" ? Slow : Step);
        await control.PrepareAsync("source", 7, Budget, default);
        Assert.True(refused);
        Assert.Equal(2, wire.Commands.Count(c => c == command));
        Assert.Equal("get_game_time", wire.Commands[wire.Commands.IndexOf(command) + 1]);
        Assert.True(control.Active);
        Assert.True(await control.ReleaseAsync(default));
        Assert.Equal("confirmed", control.Report(null).Restoration);
        Assert.DoesNotContain("game_time_step", wire.Commands);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("epoch")]
    public async Task BusyAcquisitionCannotCrossACompetingOwnerOrNewSession(string failure)
    {
        var wire = new Wire { Paired = true, Authenticated = true };
        wire.Busy = type =>
        {
            if (type != "game_time_acquire") return false;
            if (failure == "epoch") wire.State["sessionEpoch"] = 8;
            else
            {
                wire.State["controlled"] = true;
                wire.State["controlId"] = 21;
            }
            return true;
        };
        using var control = Open(wire);
        await Assert.ThrowsAsync<InvalidDataException>(() => control.PrepareAsync("source", 7, Budget, default).AsTask());
        Assert.True(await control.ReleaseAsync(default));
        Assert.Equal(failure, control.Report(null).Diagnostic);
        Assert.Equal("not-required", control.Report(null).Restoration);
        Assert.Single(wire.Commands, c => c == "game_time_acquire");
        Assert.DoesNotContain("game_time_release", wire.Commands);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedAcquisitionStopsOnTheAttemptLimitOrCallerCancellation(bool cancel)
    {
        using var caller = new CancellationTokenSource();
        var wire = new Wire { Paired = true, Authenticated = true };
        wire.Busy = type =>
        {
            if (type != "game_time_acquire") return false;
            if (cancel) caller.Cancel();
            return true;
        };
        using var control = new GuaGameTime(Step, new GameInputTimeOwner(wire), TimeSpan.FromSeconds(10));
        Task Prepare() => control.PrepareAsync("source", 7, Budget, caller.Token).AsTask();
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(Prepare);
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(Prepare);
            Assert.Equal("timeout", control.Report(null).Diagnostic);
        }
        Assert.Equal(cancel ? 1 : 32, wire.Commands.Count(c => c == "game_time_acquire"));
        Assert.Equal("game_time_acquire", wire.Commands[^1]);
        Assert.False(control.Active);
        Assert.True(await control.ReleaseAsync(default));
        Assert.Equal("not-required", control.Report(null).InputRelease);
        Assert.Equal("not-required", control.Report(null).Restoration);
        Assert.DoesNotContain("game_time_release", wire.Commands);
    }

    [Theory]
    [InlineData("game_time_step", true, """{"id":7,"ok":false,"error":"busy"}""")]
    [InlineData("game_time_release", true, """{"id":7,"ok":false,"error":"busy"}""")]
    [InlineData("game_time_pause", false, """{"id":7,"ok":false,"error":"busy"}""")]
    [InlineData("game_time_pause", true, """{"id":6,"ok":false,"error":"busy"}""")]
    [InlineData("game_time_pause", true, """{"id":7,"ok":false,"error":"busy","result":{}}""")]
    [InlineData("game_time_pause", true, """{"id":7,"ok":true,"error":"busy"}""")]
    public void NoWaitOnUncertainOrNonPreparationReplies(string command, bool authenticated, string json)
    {
        using var response = JsonDocument.Parse(json);
        Assert.Throws<InvalidDataException>(() => GameTimeChannel.ParseReply(response.RootElement, 7, command, authenticated));
    }

    [Theory]
    [InlineData("semantic_game_input_v1", true, false)]
    [InlineData("raw_keyboard_input_v1", false, true)]
    [InlineData("game_input_lease_v1", true, true)]
    public async Task PairedControllerRejectsMissingInputsBeforeItChangesTheGame(string missing, bool buttons, bool keyboard)
    {
        var wire = new Wire { Paired = true, Authenticated = true, MissingInput = missing };
        using var time = new GuaGameTime(Step, new GameInputTimeOwner(wire, buttons, keyboard), TimeSpan.FromSeconds(2));
        await Assert.ThrowsAsync<InvalidDataException>(() => time.PrepareAsync("source", 7, Budget, default).AsTask());
        Assert.Equal(["get_version"], wire.Commands);
        var report = time.Report(null);
        Assert.Equal("input", report.Diagnostic);
        Assert.Null(report.AppliedMode);
        Assert.Equal("not-required", report.Restoration);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ControlCapabilityMustMatchTheAuthenticatedPlayerPair(bool paired, bool authenticated)
    {
        var wire = new Wire { Paired = paired, Authenticated = authenticated };
        using var control = Open(wire);
        await Assert.ThrowsAsync<InvalidDataException>(() => control.PrepareAsync("source", 7, Budget, default).AsTask());
        Assert.Equal(["get_version"], wire.Commands);
        var report = control.Report(null);
        Assert.Null(report.AppliedMode);
        Assert.Equal("authentication", report.Diagnostic);
        Assert.Equal("not-required", report.Restoration);
        Assert.True(await control.ReleaseAsync(default));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("boundary")]
    [InlineData("corrupt")]
    [InlineData("reset")]
    public async Task UnacceptedSetDoesNotAdvanceOrRepollAndCleanupRechecksOwnership(string fault)
    {
        var wire = new Wire();
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        var host = new GuaGameTime.StepHost(control, ["right"], 10);
        await host.CheckButtonAsync("right", default);
        wire.ChangeReply = (type, data) =>
        {
            if (fault == "corrupt" && type == "guarded_poll_game_input") data["sessionEpoch"] = 8;
            if (fault == "reset" && type == "get_game_input_state") data["sessionEpoch"] = 8;
        };
        var receipt = await host.PlayHoldAsync("right", 2800, 800, new Calls { RefusePoll = fault == "expired", RefuseBoundary = fault == "boundary" }, default);
        if (fault == "reset") Assert.False(receipt.NeutralConfirmed);
        else
        {
            Assert.DoesNotContain("game_time_step", wire.Commands);
            Assert.Single(wire.Commands, c => c == "guarded_poll_game_input");
        }
        Assert.NotEqual(ReplayReceiptStatus.Succeeded, receipt.Status);
        Assert.Single(wire.Commands, c => c == "release_all_game_inputs");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PressUsesAcquisitionOwnerAndFailsClosedAtTakeover(bool raw, bool takeover)
    {
        var wire = new Wire();
        using var control = Open(wire, raw ? Slow : Step);
        await control.PrepareAsync("source", 7, Budget, default);
        var receipt = new GuardedInputReceipt("run", "single", raw ? "press_physical_key" : "right",
            raw ? "KeyD" : "right", raw ? GameInputVerb.PhysicalKey : GameInputVerb.Press,
            new(7, GuaObservationProfile.Player, 12, "source"), GuaRemoteDispatchState.Rejected,
            ActionAttemptStatus.Rejected, ConfirmedActionStage.NotSent, "input-unavailable");
        wire.ChangeReply = (type, _) =>
        {
            if (takeover && type == "get_game_input_actions") wire.State["owned"] = false;
        };
        var sent = 0;
        GuardedInputReceipt Press() => control.Press(receipt, JsonSerializer.SerializeToElement(wire.Map), 10,
            guard => { Assert.Equal(GuaObservationProfile.Debug, guard.Guard.Profile); sent++; }, default);
        if (takeover)
        {
            Assert.Throws<InvalidDataException>(() => Press());
            Assert.Equal(0, sent);
            Assert.DoesNotContain(wire.Commands, c => c.StartsWith("guarded_press", StringComparison.Ordinal));
        }
        else
        {
            var pending = Press();
            Assert.Equal(GuaRemoteDispatchState.Enqueued, pending.State);
            Assert.True(control.PollPress(pending, default).Succeeded);
            Assert.Equal(1, sent);
            Assert.Single(wire.Commands, c => c.StartsWith("guarded_press", StringComparison.Ordinal));
            Assert.True(await control.ReleaseAsync(default));
        }
    }

    [Theory]
    [InlineData("guarded_press_game_input_action", """{"requestId":91,"RequestId":92}""")]
    [InlineData("guarded_poll_game_input", """{"requestId":91,"sessionEpoch":7,"completed":true,"succeeded":true,"Succeeded":false,"errorCode":0}""")]
    [InlineData("get_game_input_state", """{"held":[],"Held":["right"]}""")]
    public void ConflictingResultFieldsCannotAuthorizeProgressOrCleanup(string command, string json)
    {
        var reply = JsonSerializer.SerializeToElement(new { id = 32, ok = true, result = JsonSerializer.Deserialize<JsonElement>(json) });
        Assert.Throws<InvalidDataException>(() => GameTimeChannel.ParseReply(reply, 32, command));
    }

    [Fact]
    public void OnlyUnambiguousCorrelatedInputErrorsAreRejections()
    {
        const string command = "guarded_press_game_input_action";
        var refusal = JsonSerializer.SerializeToElement(new { id = 3, ok = false, error = "private/value" });
        var error = Assert.Throws<GameInputRejectedException>(() => GameTimeChannel.ParseReply(refusal, 3, command));
        Assert.Equal("unknown", error.Code);
        Assert.DoesNotContain("private", error.ToString());
        Assert.Throws<InvalidDataException>(() => GameTimeChannel.ParseReply(refusal, 2, command));
        Assert.Throws<InvalidDataException>(() => GameTimeChannel.ParseReply(refusal, 3, "guarded_poll_game_input"));
        Assert.Throws<InvalidDataException>(() => GameTimeChannel.ParseReply(refusal, 3, "game_time_step"));
        foreach (object malformed in new object[] {
            new { id = 3, ok = false, error = "invalid_value", result = new { requestId = 8 } },
            new { id = 3, ok = false, error = "" }, new { id = 3, ok = true, error = "failure" },
            new { id = 3, ok = false }, new { id = 3, ok = false, error = 0 } })
            Assert.Throws<InvalidDataException>(() => GameTimeChannel.ParseReply(JsonSerializer.SerializeToElement(malformed), 3, command));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PressKeepsHostEvidenceWhenRejectedOrVerificationFails(bool reject)
    {
        var wire = new Wire { Reject = reject ? "guarded_press_physical_key" : null };
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        var receipt = new GuardedInputReceipt("run", "single", "press_physical_key", "KeyZZ", GameInputVerb.PhysicalKey,
            new(7, GuaObservationProfile.Debug, 0, "source"), GuaRemoteDispatchState.Rejected,
            ActionAttemptStatus.Rejected, ConfirmedActionStage.NotSent, "input-unavailable");
        var sent = 0;
        var result = control.Press(receipt, null, 10, _ => sent++, default);
        Assert.Equal(1, sent);
        if (reject)
        {
            Assert.Equal(GuaRemoteDispatchState.Rejected, result.State);
            Assert.Equal(ActionAttemptStatus.Rejected, result.Status);
            Assert.Equal(ConfirmedActionStage.DispatchAttempted, result.Stage);
            Assert.Equal("invalid_value", result.DispatchError);
            Assert.Null(result.RequestId);
            Assert.DoesNotContain("guarded_poll_game_input", wire.Commands);
            Assert.True(await control.ReleaseAsync(default));
        }
        else
        {
            var observed = new List<GuardedInputReceipt>();
            wire.ChangeReply = (type, _) => { if (type == "guarded_poll_game_input") wire.State["owned"] = false; };
            Assert.Throws<InvalidDataException>(() => control.PollPress(result, default, observed.Add));
            var terminal = Assert.Single(observed);
            Assert.Equal(result.RequestId, terminal.RequestId);
            Assert.True(terminal.Succeeded);
            Assert.Equal(ConfirmedActionStage.HostCompleted, terminal.Stage);
            Assert.Equal(ActionAttemptStatus.Pending, terminal.Status);
            Assert.Single(wire.Commands, c => c == "guarded_poll_game_input");
        }
        Assert.DoesNotContain("game_time_step", wire.Commands);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TimedRejectionDoesNotFabricateARequestOrAdvance(bool release, bool late)
    {
        var command = release ? "guarded_release_game_input_action" : "guarded_set_game_input_action";
        var wire = new Wire { Reject = command };
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        var results = new List<GuardedInputReceipt>();
        var host = new GuaGameTime.StepHost(control, ["right"], 10, evidence: new("run", () => new(), results.Add));
        await host.CheckButtonAsync("right", default);
        var calls = new Calls { RefusePoll = late };
        var result = await host.PlayHoldAsync("right", 2800, 800, calls, default);
        var refusal = results.Last();
        Assert.Equal("invalid_value", refusal.DispatchError);
        Assert.Equal(GuaRemoteDispatchState.Rejected, refusal.State);
        Assert.Equal(ConfirmedActionStage.DispatchAttempted, refusal.Stage);
        Assert.Equal(late ? ActionAttemptStatus.Pending : ActionAttemptStatus.Rejected, refusal.Status);
        Assert.Null(refusal.RequestId);
        Assert.Equal(release ? 2 : 1, calls.Sent);
        Assert.Single(wire.Commands, c => c == command);
        Assert.Equal(release ? 1 : 0, wire.Commands.Count(c => c == "game_time_step"));
        Assert.Equal(release ? 1 : 0, wire.Commands.Count(c => c == "guarded_poll_game_input"));
        Assert.Equal(late ? ReplayReceiptStatus.Unconfirmed : ReplayReceiptStatus.Failed, result.Status);
        Assert.Equal(release ? 1 : 0, result.CompletedSteps);
        // The SDK cannot settle a dispatched input with no request ID.
        // Keep its conservative neutral result separate from the lease recovery.
        Assert.False(result.NeutralConfirmed);
        Assert.True(host.LastResult!.CleanupSucceeded);
        Assert.Null(host.LastResult.Inputs[release ? 1 : 0].RequestId);
        Assert.False(wire.Held);
        Assert.True(await control.ReleaseAsync(default));
        Assert.Equal("confirmed", control.Report(1).Restoration);
    }

    [Theory]
    [InlineData("success", 2, 2)]
    [InlineData("rejected", 1, 1)]
    [InlineData("unconfirmed", 1, 0)]
    public async Task TimedInputEvidenceCorrelatesEachAttemptWithoutCountingCleanup(string outcome, int count, int completed)
    {
        var wire = new Wire { FailHold = outcome == "rejected" };
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        var progress = new GuardedDispatchProgress<GuardedInputReceipt>();
        var attempts = new List<GuardedInputReceipt>();
        var results = new List<GuardedInputReceipt>();
        var segments = new List<Gua.Testing.Recording.GuaTimedSegmentResult>();
        var host = new GuaGameTime.StepHost(control, ["right"], 10,
            evidence: new("run-1", () => progress, receipt =>
            {
                if (progress.Take() is { } attempt) attempts.Add(attempt);
                results.Add(receipt);
            }, segments.Add));
        await host.CheckButtonAsync("right", default);
        var calls = new Calls { RefusePoll = outcome == "unconfirmed" };
        var result = await host.PlayHoldAsync("right", 2800, 800, calls, default);
        Assert.Same(host.LastResult, Assert.Single(segments));
        Assert.Equal(count, calls.Sent);
        Assert.Equal(count, attempts.Select(a => a.ActionExecutionId).Distinct().Count());
        Assert.Equal(count, results.Count(a => a.State == GuaRemoteDispatchState.Enqueued));
        Assert.Equal(count, results.Count(a => a.Stage == ConfirmedActionStage.HostCompleted && a.Status == ActionAttemptStatus.Pending));
        Assert.Equal(completed, results.Count(a => a.State == GuaRemoteDispatchState.Completed && a.Status != ActionAttemptStatus.Pending));
        Assert.Equal(2 * count + completed, results.Count);
        Assert.Equal(GameInputVerb.Hold, attempts.First().Operation);
        if (count == 2) Assert.Equal(GameInputVerb.Release, attempts.Last().Operation);
        foreach (var attempt in attempts)
        {
            Assert.Equal(ConfirmedActionStage.DispatchAttempted, attempt.Stage);
            Assert.Equal("run-1", attempt.RunId);
            var pair = results.Where(r => r.ActionExecutionId == attempt.ActionExecutionId).ToArray();
            Assert.Equal(ConfirmedActionStage.Enqueued, pair.First().Stage);
            Assert.NotNull(pair.First().RequestId);
            Assert.Equal(pair.First().RequestId, pair.Last().RequestId);
            Assert.True(pair.Last().Succeeded.HasValue);
            Assert.Equal(completed == 0, pair.Last().Status == ActionAttemptStatus.Pending);
        }
        Assert.Equal(outcome == "success", result.Status == ReplayReceiptStatus.Succeeded);
    }

    [Fact]
    public async Task UnsafeMapRevisionRejectedBeforeDispatch()
    {
        var wire = new Wire();
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        wire.Map["revision"] = 9007199254740992UL;
        var host = new GuaGameTime.StepHost(control, ["right"], 10);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.CheckButtonAsync("right", default).AsTask());
        Assert.DoesNotContain("guarded_set_game_input_action", wire.Commands);
    }

    [Theory]
    [InlineData(40, 1)]
    [InlineData(800, 20)]
    [InlineData(800, 20, true)]
    public async Task SlowMotionContinuesDuringDecisionAndRestoresOriginalPauseAndScale(int delayMs, int ticks, bool network = false)
    {
        var wire = network ? NetworkWire() : new Wire();
        wire.State["paused"] = true;
        using var control = Open(wire, Slow);
        await control.PrepareAsync("source", 7, Budget, default);
        wire.Decision(delayMs);
        await control.VerifyAsync(default);
        Assert.True(await control.ReleaseAsync(default));
        Assert.Equal((ulong)ticks, control.Report(delayMs * 1000).AdvancedTicks);
        Assert.True(wire.State["paused"]!.GetValue<bool>());
        Assert.Equal(.8, wire.State["scale"]!.GetValue<double>());
        Assert.DoesNotContain("game_time_step", wire.Commands);
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("scope")]
    [InlineData("owner")]
    [InlineData("lease")]
    [InlineData("scale")]
    [InlineData("step")]
    public async Task MissingHostRequirementNeverAcquiresOrDowngrades(string problem)
    {
        var wire = new Wire();
        if (problem == "unsupported") wire.Supported = false;
        if (problem == "owner") wire.Profile = "player";
        if (problem == "lease") wire.State["maxLeaseMs"] = (int)Budget.TotalMilliseconds;
        if (problem == "scale") wire.State["minScale"] = .6;
        if (problem == "step") wire.State["maxStepTicks"] = 9;
        using var control = Open(wire, problem == "scale" ? Slow : problem == "scope" ? Step with { RequiredScope = ["timers"] } : Step);
        await Assert.ThrowsAsync<InvalidDataException>(() => control.PrepareAsync("source", 7, Budget, default).AsTask());
        Assert.True(await control.ReleaseAsync(default));
        Assert.Null(control.Report(null).AppliedMode); Assert.Equal(problem, control.Report(null).Diagnostic);
        Assert.DoesNotContain("game_time_acquire", wire.Commands);
    }

    [Fact]
    public async Task FailedOrChangedInputNeverAdvances()
    {
        foreach (var changed in new[] { true, false })
        {
            var wire = new Wire { FailHold = !changed };
            using var control = Open(wire);
            await control.PrepareAsync("source", 7, Budget, default);
            var host = new GuaGameTime.StepHost(control, ["right"], 10);
            await host.CheckButtonAsync("right", default);
            if (changed) wire.Map["actions"]![0]!["agentExposure"] = "private";
            var calls = new Calls();
            var receipt = await host.PlayHoldAsync("right", 2800, 800, calls, default);
            Assert.NotEqual(ReplayReceiptStatus.Succeeded, receipt.Status);
            Assert.Equal(changed ? 0 : 1, calls.Sent);
            Assert.DoesNotContain("game_time_step", wire.Commands);
            Assert.True(await control.ReleaseAsync(default));
        }
    }

    [Theory]
    [InlineData("stepId")]
    [InlineData("sessionEpoch")]
    [InlineData("controlId")]
    [InlineData("gameTimeUs")]
    [InlineData("publishedFrame")]
    public async Task MismatchedCompletionIsNotEvidenceOfMovement(string field)
    {
        var wire = new Wire();
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        wire.Change = (_, state) =>
        {
            if (state["stepState"]!.GetValue<string>() == "completed") state[field] = field == "publishedFrame" ? 0 : 999;
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => control.StepAsync(default).AsTask());
        Assert.False(await control.ReleaseAsync(default));
        Assert.Null(control.Report(2).GameElapsedUs);
        Assert.Single(wire.Commands, x => x == "game_time_step");
    }

    [Fact]
    public async Task CancellationDoesNotReserveAnotherStepOrSuppressIndependentRecovery()
    {
        var wire = new Wire();
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        using var cancelled = new CancellationTokenSource();
        wire.Change = (type, _) => { if (type == "game_time_step") cancelled.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => control.StepAsync(cancelled.Token).AsTask());
        Assert.False(await control.ReleaseAsync(default)); // cancelled step lacks a matching terminal sample
        var result = control.Report(1000);
        Assert.Equal("confirmed", result.Restoration); Assert.Equal("confirmed", result.InputRelease);
        Assert.Equal("unconfirmed", result.MissingReason);
        Assert.Single(wire.Commands, x => x == "game_time_step");
    }

    [Theory]
    [InlineData("disconnected", 42, "confirmed")]
    [InlineData("takenOver", 42, "failed")]
    [InlineData("released", 43, "unconfirmed")]
    public async Task IndependentRecoveryProofCannotMutateOrCrossLeases(string end, int id, string restoration)
    {
        var observer = new Wire();
        var wire = new Wire { Observer = observer };
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        wire.Disconnected = true;
        observer.State["lastEnd"] = end;
        observer.State["controlId"] = id;
        observer.State["restored"] = end != "takenOver";
        observer.State["cleanup"] = "confirmed";
        Assert.False(await control.ReleaseAsync(default));
        Assert.Equal(restoration, control.Report(10).Restoration);
        Assert.Equal(id == 42 ? "confirmed" : "unconfirmed", control.Report(10).InputRelease);
        Assert.Equal(["get_version", "get_observe_snapshot", "get_game_time"], observer.Commands);
        Assert.True(observer.Closed);
    }

    [Fact]
    public async Task DisconnectDoesNotRetryOrInventRestoration()
    {
        var wire = new Wire();
        using var control = Open(wire);
        await control.PrepareAsync("source", 7, Budget, default);
        wire.Change = (type, _) => wire.Disconnected = type == "game_time_step";
        await Assert.ThrowsAsync<IOException>(() => control.StepAsync(default).AsTask());
        Assert.False(await control.ReleaseAsync(default));
        Assert.Single(wire.Commands, x => x == "game_time_acquire");
        Assert.Single(wire.Commands, x => x == "game_time_step");
        Assert.Equal("unconfirmed", control.Report(200).Restoration);
        Assert.Equal("unconfirmed", control.Report(200).InputRelease);
        Assert.Null(control.Report(200).GameElapsedUs);
    }
}
