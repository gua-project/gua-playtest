using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Cli;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.TestFixtures;
using Gua.Runtime;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class FixtureIntegrationTests
{
    private sealed class FixtureClock : IClock
    {
        private readonly Stopwatch watch = Stopwatch.StartNew();
        public TimeSpan Elapsed => watch.Elapsed;
        public ValueTask DelayAsync(TimeSpan delay, CancellationToken token) => new(Task.Delay(delay, token));
    }

    private sealed class FixtureTrace : IPreparationTrace
    {
        public List<PreparationEvent> Events { get; } = [];
        public void Record(PreparationEvent evidence) => Events.Add(evidence);
    }

    private sealed class Controls : IDisposable
    {
        private readonly BridgeObservations context;
        private readonly GuardedGameInput session;
        internal readonly List<JsonElement> Receipts = [];
        public Controls(FixtureCase game, BridgeSessionIdentity identity)
        {
            context = Reader(game);
            session = context.CreateGuardedGameInput(game.RunId, 10, ["right", "forward", "guard", "attack"]);
            Assert.Equal(identity.SourceId, session.SourceId);
            Assert.Equal(identity.SessionEpoch, session.SessionEpoch);
        }
        public async Task Send(string action, string target, CancellationToken token, RunSession.ApprovedOperation? operation = null)
        {
            var verb = action switch
            {
                "set" => GameInputVerb.Hold, "release" => GameInputVerb.Release, "press" => GameInputVerb.Press,
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            var id = Guid.NewGuid().ToString("N");
            var attempt = session.Send(id, verb, target, () => operation?.BeginDispatch(0), token);
            Assert.True(attempt.State == GuaRemoteDispatchState.Enqueued, attempt.DispatchError ?? attempt.Reason);
            operation?.Actions!.ConfirmSent(0);
            while (attempt.State == GuaRemoteDispatchState.Enqueued)
            {
                await Task.Delay(10, token);
                attempt = session.Poll(id);
            }
            Assert.Equal(GuaRemoteDispatchState.Completed, attempt.State);
            Assert.True(attempt.Completion!.Value.GetProperty("succeeded").GetBoolean());
            if (operation is not null) Assert.True(operation.ConfirmResult());
            Assert.Equal(ActionAttemptStatus.Succeeded, attempt.Status);
            Assert.Equal(ConfirmedActionStage.HostCompleted, attempt.Stage);
            if (verb == GameInputVerb.Release) Assert.DoesNotContain(target, session.UnconfirmedReleases);
            Receipts.Add(JsonSerializer.SerializeToElement(new { action, target, attempt.Guard, attempt.RequestId, attempt.Completion,
                attempt.RunId, attempt.ActionId, attempt.ActionExecutionId, attempt.Stage, attempt.Status }));
        }
        public void Dispose() { session.Dispose(); context.Dispose(); }
    }

    private static BridgeObservations Reader(FixtureCase game) =>
        new(game.Endpoint, GuaObservationProfile.Player, TimeSpan.FromSeconds(3), 1000, 1048576);

    [Theory]
    [InlineData("ui", 0)]
    [InlineData("object", 1)]
    [InlineData("world", 2)]
    public async Task Changed_revision_before_sealing_a_mixed_unit_cannot_make_all_true(string changed, int index)
    {
        using var host = new GuaRuntime();
        host.EnableWorldObjectTreeAdapter();
        void Ui(bool ready)
        {
            host.BeginFrame("shop");
            host.RegisterNode(new("buy", "button", "Buy", new(0, 0, 10, 10), Checked: ready));
            host.EndFrame();
        }
        void Actors(bool present)
        {
            host.BeginWorldFrame("shop");
            if (present) host.RegisterWorldObject(new("item", "item", "Item", GuaWorldSpace.World2D, new(1, 1)));
            host.EndWorldFrame();
        }
        Ui(true); Actors(true);
        bool ready = true;
        using var owner = host.CreateObserveOwner(GuaObserveSource.World);
        using var property = owner.Property("ready", () => GuaValue.Bool(ready));
        property.Notify();
        using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        port.Start(); int number = ((System.Net.IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        var condition = PreparedCondition.Create(JsonNode.Parse("""
            {"kind":"all","conditions":[
              {"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"buy"}}},
               "region":"standard","field":"state.checked","valueType":{"type":"bool"}},
               "operator":"equals","quantifier":"one","expected":{"type":"bool","value":true}},
              {"kind":"targets","target":{"source":"object","selector":{"id":{"value":"item"}}},"operator":"exists"},
              {"kind":"assertion","read":{"target":{"source":"world"},"region":"property","name":"ready","valueType":{"type":"bool"}},
               "operator":"equals","quantifier":"one","expected":{"type":"bool","value":true}}]}
            """)!.AsObject(), new(100, 1024));
        var clock = new FixtureClock();
        int checks = 0;
        void Verify()
        {
            // Owner verification brackets each Identify. Change the host after
            // the batch but before the identity sealing the sample is read.
            if (++checks != 3) return;
            if (changed == "ui") Ui(false);
            else if (changed == "object") Actors(false);
            else { ready = false; property.Notify(); }
        }
        var feed = new GuaObservationConnection(new Uri(host.InspectorBridgeUrl), "probe", "Debug", clock,
            condition, null, 100, 65536, TimeSpan.FromSeconds(3), Verify, (_, _) => { });
        try
        {
            var session = condition.Start(clock);
            var unit = (await feed.CaptureAsync(default)).Success;
            Assert.Equal(EvaluationCode.Stale, unit.Leaves["$/conditions/" + index].Unavailable);
            Assert.Equal(TruthValue.Unknown, session.Evaluate(unit).Evaluation.Truth);
            Assert.Equal(TruthValue.False, session.Evaluate((await feed.CaptureAsync(default)).Success).Evaluation.Truth);
        }
        finally { Assert.True(await feed.ReleaseAsync(default)); }
    }

    [Fact]
    public void Lost_real_property_resets_hold_even_when_the_final_value_matches()
    {
        var faults = new FaultHarness([new("getter-failure", FaultBoundary.BeforeObservation, 2)]);
        using var host = new GuaRuntime();
        using var owner = host.CreateObserveOwner(GuaObserveSource.World);
        bool broken = false;
        using var item = owner.Property("ready", () => broken ? throw new IOException("hidden-getter-marker") : GuaValue.Bool(true));
        item.Notify();
        using var port = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        port.Start(); int number = ((System.Net.IPEndPoint)port.LocalEndpoint).Port; port.Stop();
        Assert.True(host.StartInspectorBridge(number));
        using var feed = new BridgeObservations(host.InspectorBridgeUrl, GuaObservationProfile.Debug, TimeSpan.FromSeconds(3), 100, 65536);
        var definition = JsonNode.Parse("""
            {"kind":"time","withinMilliseconds":0,"forMilliseconds":100,"condition":{
             "kind":"assertion","read":{"target":{"source":"world"},"region":"property","name":"ready","valueType":{"type":"bool"}},
             "quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}}
            """)!.AsObject();
        var clock = new SampleClock();
        var session = PreparedCondition.Create(definition, new(100, 1024)).Start(clock);
        ConditionEvaluation Sample(int milliseconds)
        {
            clock.Elapsed = TimeSpan.FromMilliseconds(milliseconds);
            broken = false;
            faults.ApplyAt(FaultBoundary.BeforeObservation, () => { broken = true; return true; });
            item.Notify();
            var read = feed.Read(definition["condition"]!["read"]!.AsObject());
            Assert.DoesNotContain("hidden-getter-marker", JsonSerializer.Serialize(read));
            if (broken) Assert.StartsWith("gua-observe-error-", Assert.Single(read.Reads).Reason);
            var projected = GuaObservationConnection.Project(read, "world", feed.Identify().ObserveRevision);
            return session.Evaluate(new([new("$/condition", projected)]));
        }
        Assert.Equal(ConditionCompletion.Pending, Sample(0).Completion);
        var loss = Sample(50);
        Assert.Equal(ConditionCompletion.Expired, loss.Completion);
        Assert.Equal(EvaluationCode.GetterError, loss.Evaluation.Code);
        Assert.Equal(ConditionCompletion.Expired, Sample(100).Completion);
        faults.RequireAllFired();
    }

    private sealed class SampleClock : IClock
    {
        public TimeSpan Elapsed { get; set; }
        public ValueTask DelayAsync(TimeSpan duration, CancellationToken token) => throw new NotSupportedException();
    }

    // Attach to a process owned by the outer driver. Keep a second real owner
    // holding guard across Runner cleanup, then inspect the game's held keys.
    private static async Task<FixtureCase> AttachedOwner(string suite, CancellationToken token)
    {
        var game = new FixtureCase(suite, "owner-isolation");
        using var process = await game.StartExternalAsync(token);
        try
        {
            var clock = new FixtureClock();
            var trace = new FixtureTrace();
            var connector = new RuntimeRunConnector(uri => new GuaObservationConnection(uri, "sha256-" + game.ImageHash, "Player",
                clock, null, null, 1000, 1048576, TimeSpan.FromSeconds(3), () => Assert.False(process.HasExited), (_, _) => { }));
            var launcher = new SystemProcessLauncher();
            var limit = TimeSpan.FromSeconds(5);
            var preparation = new HostPreparation(new(HostMode.Attach, PlayMode.Replay, new Uri(game.Endpoint),
                "sha256-" + game.ImageHash, "2", "Player", "real", ["observe_v1"], true, true, null,
                limit, TimeSpan.FromMilliseconds(25), 10, limit), clock, launcher, connector, trace);
            var run = new RunSession(new(limit, limit, limit, limit, limit, limit, 5, 5, 1, 100), clock, clock);
            var cleanup = new OwnedCleanup();
            cleanup.Register(CleanupStage.InputRelease, connector.Pending.ReleaseAsync);
            using var reader = Reader(game);
            var identity = reader.Identify();
            using var guard = new Controls(game, identity);
            using var driving = new Controls(game, identity);
            var result = await RunExecutor.ExecuteAsync(run, clock, cleanup, async (session, owned, ct) =>
                (await preparation.PrepareAsync(session, owned, null, null, ct)).Boundary,
                async (_, ct) =>
                {
                    await guard.Send("set", "guard", ct);
                    await driving.Send("set", "right", ct);
                    cleanup.Register(CleanupStage.InputRelease, async release =>
                    {
                        await driving.Send("release", "right", release);
                        return true;
                    });
                    return true;
                }, token);
            Assert.Equal(ResultStatus.Unverified, result.Primary.Status);
            Assert.True(result.PostProcessingComplete);
            Assert.False(process.HasExited, game.DirectoryPath);
            Assert.Null(launcher.Process);
            Assert.Equal(identity.SourceId, reader.Identify().SourceId);
            await guard.Send("press", "attack", token);
            await guard.Send("release", "guard", token);
            var inputs = game.Facts().Where(f => f["kind"]!.GetValue<string>() == "input").Select(f => f["data"]!).ToArray();
            Assert.Equal(5, inputs.Length);
            Assert.NotEqual(inputs[0]["OwnerId"]!.GetValue<ulong>(), inputs[1]["OwnerId"]!.GetValue<ulong>());
            var held = Assert.Single(inputs[3]["held"]!.AsArray())!;
            Assert.Equal("guard", held["Target"]!.GetValue<string>());
            Assert.Equal(inputs[0]["OwnerId"]!.GetValue<ulong>(), held["Owner"]!.GetValue<ulong>());
            Assert.Empty(inputs[4]["held"]!.AsArray());
            game.Write("ownership.json", new { runId = game.RunId, pid = process.Id, process.HasExited, identity,
                guard = guard.Receipts, driving = driving.Receipts, trace.Events, result.PostProcessingComplete });
            game.VerifySeals();
            return game;
        }
        finally { FixtureCase.Stop(process); }
    }

    private static void AssertPosition(double expected, double game, double observed, double tolerance)
    {
        Assert.InRange(Math.Abs(expected - game), 0, tolerance);
        Assert.InRange(Math.Abs(expected - observed), 0, tolerance);
        Assert.InRange(Math.Abs(game - observed), 0, tolerance);
    }

    [Fact]
    public void PositionToleranceCannotAccumulateAcrossTheGameAndObservation()
    {
        AssertPosition(2, 2.04, 2.03, 0.05);
        Assert.Throws<Xunit.Sdk.InRangeException>(() => AssertPosition(2, 2.04, 2.08, 0.05));
        Assert.Throws<Xunit.Sdk.InRangeException>(() => AssertPosition(4, 3.96, 3.92, 0.05));
        Assert.Throws<Xunit.Sdk.InRangeException>(() => AssertPosition(2, 2.04, 1.96, 0.05));
    }

    [WindowsFixture]
    public async Task Guarded_input_command_distinguishes_two_presses_from_an_attack_that_misses()
    {
        var suite = FixtureCase.NewSuite();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        foreach (var mode in new[] { "repeat", "miss", "physical" })
        {
            var game = new FixtureCase(suite, "enemies-phase-replacement", mode);
            bool repeated = mode == "repeat", raw = mode == "physical";
            string action = raw ? GuardedGameInput.PhysicalKeyAction : "attack";
            string target = raw ? "KeyJ" : action;
            var scenario = Contract("scenario");
            scenario["scenarioId"] = "training." + mode;
            scenario["goal"]!["objective"] = repeated ? "Alert a second enemy." : "Damage the enemy.";
            var read = JsonNode.Parse(repeated
                ? """{"target":{"source":"object","selector":{"id":{"value":"enemy-b"}}},"region":"standard","field":"id","valueType":{"type":"string"}}"""
                : """{"target":{"source":"object","selector":{"id":{"value":"enemy-a"}}},"region":"observe","name":"hp","valueType":{"type":"integer"}}""")!;
            scenario["goal"]!["success"] = repeated
                ? new JsonObject { ["kind"] = "targets", ["target"] = read["target"]!.DeepClone(), ["operator"] = "exists" }
                : new JsonObject { ["kind"] = "assertion", ["read"] = read.DeepClone(), ["quantifier"] = "one",
                    ["operator"] = "lessThan", ["expected"] = JsonNode.Parse("""{"type":"integer","value":100}""") };
            scenario["constraints"]!["allowedActionIds"] = new JsonArray(action);
            var environment = PlayEnvironment(read, game, action);
            environment["permissions"]!["rawInput"] = raw;
            game.Write("environment.json", environment);
            game.Write("scenario.json", scenario);
            var args = Launch(game, "input-run", game.FilePath("scenario.json"));
            args.AddRange([raw ? "--press-key" : "--press-action", target]);
            if (repeated) args.AddRange(["--press-action", target]);
            using var output = new StringWriter();
            int exit = await CliApplication.ExecuteAsync([.. args, "--json"], output, deadline.Token);
            File.WriteAllText(game.FilePath("command.json"), output.ToString());
            Assert.True(exit == (repeated ? 0 : 1), output.ToString());
            var result = JsonNode.Parse(output.ToString())!;
            var details = result["details"]!;
            Assert.Equal(repeated ? "GoalSatisfied" : "WaitExpired", result["code"]!.GetValue<string>());
            Assert.True(details["postProcessingComplete"]!.GetValue<bool>());
            Assert.Equal("game-input", details["driver"]!.GetValue<string>());
            Assert.Equal(0, details["plannerRequests"]!.GetValue<int>());
            Assert.Equal(0, details["recordedActions"]!.GetValue<int>());
            var receipts = details["inputs"]!.AsArray();
            var facts = game.Facts();
            Assert.All(facts, row => Assert.Equal(game.RunId, row["runId"]!.GetValue<string>()));
            var started = Assert.Single(facts, f => f["kind"]!.GetValue<string>() == "started");
            Assert.Equal(details["ownedProcessId"]!.GetValue<int>(), started["data"]!["pid"]!.GetValue<int>());
            var attacks = facts.Where(f => f["kind"]!.GetValue<string>() == "attack").Select(f => f["data"]!).ToArray();
            Assert.Equal(repeated ? 2 : 1, attacks.Length);
            Assert.Equal(attacks.Length, details["actions"]!.GetValue<int>());
            Assert.Equal(attacks.Length, receipts.Count);
            var artifact = details["artifactDirectory"]!.GetValue<string>();
            var trace = GuaTraceReader.Read(Path.GetDirectoryName(Assert.Single(Directory.GetFiles(artifact, "manifest.json", SearchOption.AllDirectories)))!);
            Assert.Empty(trace.Issues);
            var events = trace.Events.Where(e => e.Type == "runner.game-input").Select(e => e.Data).ToArray();
            Assert.Equal(attacks.Length * 2, events.Length);
            var ids = new HashSet<string>();
            var requests = new HashSet<ulong>();
            for (int index = 0; index < attacks.Length; index++)
            {
                var receipt = receipts[index]!;
                Assert.Equal(details["runId"]!.GetValue<string>(), receipt["runId"]!.GetValue<string>());
                Assert.Equal("HostCompleted", receipt["stage"]!.GetValue<string>());
                Assert.Equal("Succeeded", receipt["status"]!.GetValue<string>());
                Assert.Equal(action, receipt["actionId"]!.GetValue<string>());
                Assert.Equal(target, receipt["target"]!.GetValue<string>());
                var id = receipt["actionExecutionId"]!.GetValue<string>();
                Assert.True(ids.Add(id));
                Assert.True(requests.Add(receipt["requestId"]!.GetValue<ulong>()));
                Assert.Equal(attacks[index]["RequestId"]!.GetValue<ulong>(), receipt["requestId"]!.GetValue<ulong>());
                Assert.False(attacks[index]["hit"]!.GetValue<bool>());
                Assert.Equal(100, attacks[index]["hp"]!.GetValue<int>());
                Assert.Equal(["Enqueued", "HostCompleted"], events.Where(e => e.GetProperty("ActionExecutionId").GetString() == id)
                    .Select(e => e.GetProperty("Stage").GetString()));
            }
            game.Write("inputs.json", new { runId = details["runId"], fixtureRunId = game.RunId,
                pid = details["ownedProcessId"], receipts, attacks, exit, reason = result["code"] });
            game.AssertPrivateDataAbsent(artifact);
            game.VerifySeals();
        }
    }

    [WindowsFixture]
    public async Task Combined_input_meets_the_fixed_wall_and_tick_expectation_in_both_spaces()
    {
        var suite = FixtureCase.NewSuite();
        foreach (string id in new[] { "move-wall-2d", "move-wall-3d" })
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var token = deadline.Token;
            var game = new FixtureCase(suite, id);
            using var process = await game.StartExternalAsync(token);
            try
            {
                using var reads = Reader(game);
                var identity = reads.Identify();
                using var input = new Controls(game, identity);
                var definition = Definition(game);
                int steps = definition["expected"]!["steps"]!.GetValue<int>();
                double tolerance = definition["positionTolerance"]!.GetValue<double>();
                await input.Send("set", "right", token);
                await input.Send("set", "forward", token);
                JsonObject[] motions;
                while ((motions = game.Facts().Where(f => f["kind"]!.GetValue<string>() == "motion").ToArray()).Length < steps)
                    await Task.Delay(20, token);
                await input.Send("release", "forward", token);
                await input.Send("release", "right", token);
                Assert.Equal(steps, motions.Length);
                var tick = motions[0]["tick"]!.GetValue<long>();
                for (int i = 0; i < steps; i++)
                {
                    Assert.Equal(tick + i, motions[i]["tick"]!.GetValue<long>());
                    Assert.Equal(i + 1, motions[i]["data"]!["step"]!.GetValue<int>());
                }
                var last = motions[^1]["data"]!;
                Assert.True(last["HitWall"]!.GetValue<bool>(), game.DirectoryPath);
                var observed = reads.ReadBatch([Position("x"), Position(id == "move-wall-2d" ? "y" : "z")]);
                game.Write("observations.json", new { identity, input.Receipts, observed });
                foreach (var (key, index) in new[] { ("X", 0), ("Forward", 1) })
                {
                    var actual = last[key]!.GetValue<double>();
                    var value = Assert.Single(observed[index].Reads);
                    Assert.Equal(ReadAvailability.Available, value.Availability);
                    double expected = definition["expected"]![key.ToLowerInvariant()]!.GetValue<double>();
                    AssertPosition(expected, actual, value.Value!.Value.GetProperty("value").GetDouble(), tolerance);
                }
                var controls = game.Facts().Where(f => f["kind"]!.GetValue<string>() == "input").ToArray();
                Assert.Equal(4, controls.Length);
                Assert.Equal(2, controls[1]["data"]!["held"]!.AsArray().Count);
                Assert.Empty(controls[^1]["data"]!["held"]!.AsArray());
                game.VerifySeals();
            }
            finally { FixtureCase.Stop(process); }
        }

        static JsonObject Position(string axis) => new()
        {
            ["target"] = JsonNode.Parse("""{"source":"object","selector":{"id":{"value":"runner"}}}"""),
            ["region"] = "standard", ["field"] = "position." + axis, ["valueType"] = new JsonObject { ["type"] = "number" }
        };
    }

    private static JsonNode Definition(FixtureCase game) => JsonNode.Parse(File.ReadAllBytes(game.FilePath("cases.json")))!
        ["cases"]!.AsArray().Single(d => d!["id"]!.GetValue<string>() == game.Id)!;

    private static async Task CheckMiss(FixtureCase game, BridgeObservations reads, Controls input, CancellationToken token)
    {
        var expected = Definition(game)["expected"]!["miss"]!;
        var health = JsonNode.Parse("""
            {"target":{"source":"object","selector":{"id":{"value":"enemy-a"}}},"region":"observe","name":"hp","valueType":{"type":"integer"}}
            """)!.AsObject();
        var damage = PreparedCondition.Create(new JsonObject { ["kind"] = "assertion", ["read"] = health.DeepClone(),
            ["quantifier"] = "one", ["operator"] = "lessThan", ["expected"] = JsonNode.Parse("""{"type":"integer","value":100}""") }, new(100, 1024));
        var clock = new FixtureClock();
        var limit = TimeSpan.FromSeconds(5);
        var run = new RunSession(new(limit, limit, limit, limit, limit, limit, 3, 3, 1, 100), clock, clock, damage);
        run.BeginPreparation();
        run.BeginRunning();
        var before = reads.Read(health);
        var operation = Assert.IsType<RunSession.ApprovedOperation>(run.ApproveOperation(1, limit));
        await input.Send("press", "attack", token, operation);
        operation.Complete();
        var after = reads.Read(health);
        var attack = Assert.Single(game.Facts(), f => f["kind"]!.GetValue<string>() == "attack")["data"]!;
        Assert.Equal(input.Receipts.Single().GetProperty("RequestId").GetUInt64(), attack["RequestId"]!.GetValue<ulong>());
        Assert.False(attack["hit"]!.GetValue<bool>());
        Assert.Equal(expected["hp"]!.GetValue<int>(), attack["hp"]!.GetValue<int>());
        Assert.All(new[] { before, after }, snapshot =>
            Assert.Equal(expected["hp"]!.GetValue<int>(), Assert.Single(snapshot.Reads).Value!.Value.GetProperty("value").GetInt32()));
        var unit = new ConditionObservationUnit([new("$", GuaObservationConnection.Project(after, "enemy-hp", null))]);
        var primary = run.Evaluate(unit, clock.Elapsed, executionComplete: true)!;
        var result = await new OwnedCleanup().CompleteAsync(run, clock);
        game.Write("miss.json", new { before, after, primary, result.ExitCode, run.GoalVerified, input.Receipts });
        Assert.Equal(expected["status"]!.GetValue<string>(), primary.Status.ToString());
        Assert.Equal(expected["reason"]!.GetValue<string>(), primary.Cause.Reason.ToString());
        Assert.False(run.GoalVerified);
        Assert.Equal(1, result.ExitCode);
    }

    [WindowsFixture]
    public async Task Enemy_replacement_changes_registration_and_multiple_matches_cannot_satisfy_one()
    {
        var game = new FixtureCase(FixtureCase.NewSuite(), "enemies-phase-replacement");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var token = deadline.Token;
        using var process = await game.StartExternalAsync(token);
        try
        {
            using var reads = Reader(game);
            using var input = new Controls(game, reads.Identify());
            var phase = JsonNode.Parse("""{"target":{"source":"object","selector":{"id":{"value":"enemy-a"}}},"region":"observe","name":"phase","valueType":{"type":"string"}}""")!.AsObject();
            var enemies = JsonNode.Parse("""{"target":{"source":"object","selector":{"kind":{"value":"enemy"}}},"region":"standard","field":"kind","valueType":{"type":"string"}}""")!.AsObject();
            var goal = PreparedCondition.Create(new JsonObject { ["kind"] = "assertion", ["read"] = phase.DeepClone(),
                ["quantifier"] = "one", ["operator"] = "equals", ["expected"] = new JsonObject { ["type"] = "string", ["value"] = "calm" } }, new(100, 1024));
            var connection = new GuaObservationConnection(new Uri(game.Endpoint), "sha256-" + game.ImageHash, "Player", new FixtureClock(), goal, null,
                1000, 1048576, TimeSpan.FromSeconds(3), () => Assert.False(process.HasExited), (_, _) => { });
            try
            {
                var first = (await connection.CaptureAsync(token)).Success.Leaves["$"];
                var initial = Assert.Single(reads.Read(phase).Reads);
                await CheckMiss(game, reads, input, token);
                var angry = Assert.Single(reads.Read(phase).Reads);
                await input.Send("press", "attack", token);
                // Replacing the registered actor invalidates the old Observe cursor.
                // Demand an explicit gap followed by an independent full boundary.
                var gap = reads.Read(phase);
                Assert.Equal(ReadAvailability.Gap, gap.Availability);
                Assert.Null(Assert.Single(gap.Reads).Value);
                Assert.Equal(EvaluationCode.Gap, (await connection.CaptureAsync(token)).Success.Leaves["$"].Unavailable);
                var current = (await connection.CaptureAsync(token)).Success.Leaves["$"];
                Assert.NotEqual(first.ScopeIdentity, current.ScopeIdentity);
                Assert.NotNull(Assert.Single(current.Targets).ValueJson);
                Assert.False(current.ContinuousFromPrevious);
                reads.Resubscribe();
                var replaced = Assert.Single(reads.Read(phase).Reads);
                var group = reads.Read(enemies);
                game.Write("observations.json", new { initial, angry, gap, replaced, group, input.Receipts });
                var expected = Definition(game)["expected"]!;
                Assert.All(new[] { initial, angry, replaced }, r => Assert.Equal(ReadAvailability.Available, r.Availability));
                var phases = new[] { initial, angry, replaced }.Select(r => r.Value!.Value.GetProperty("value").GetString());
                Assert.Equal(expected["phases"]!.AsArray().Select(p => p!.GetValue<string>()), phases);
                Assert.Equal(initial.Identity!.RegistrationId, angry.Identity!.RegistrationId);
                Assert.NotNull(replaced.Identity!.OwnerId);
                Assert.NotEqual(angry.Identity.OwnerId, replaced.Identity.OwnerId);
                Assert.NotEqual(angry.Identity.RegistrationId, replaced.Identity.RegistrationId);
                Assert.Equal(angry.Identity.RuntimeId, replaced.Identity.RuntimeId);
                Assert.Equal(expected["enemies"]!.GetValue<int>(), group.Reads.Count);
                var condition = new JsonObject { ["kind"] = "assertion", ["read"] = enemies, ["operator"] = "equals",
                    ["quantifier"] = "one", ["expected"] = new JsonObject { ["type"] = "string", ["value"] = "enemy" } };
                var monitor = PreparedCondition.Create(condition, new(100, 1024)).Start(new FixtureClock());
                var result = monitor.Evaluate(new([new("$", GuaObservationConnection.Project(group, "enemies", null))]));
                Assert.Equal(EvaluationError.ObservationContractViolation, result.Evaluation.Error);
                Assert.Equal(expected["one"]!.GetValue<string>(), result.Evaluation.Code.ToString());
                Assert.Equal(2, game.Facts().Count(f => f["kind"]!.GetValue<string>() == "input"));
                game.VerifySeals();
            }
            finally { Assert.True(await connection.ReleaseAsync(token)); }
        }
        finally { FixtureCase.Stop(process); }
    }
}
