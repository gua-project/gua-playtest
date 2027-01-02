using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Runner;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed partial class LinuxCodexTests
{
    [LinuxCodexFact]
    public Task OnlyRunnerCanDispatchToPlayerAndTheTraceMatchesTheGame() => ExerciseGame(cancel: false);

    [LinuxCodexFact]
    public Task LatePurchaseAfterCancellationNeverReachesPlayer() => ExerciseGame(cancel: true);

    private static async Task ExerciseGame(bool cancel)
    {
        var fixture = new FixtureCase(FixtureCase.NewSuite(), "shop-normal");
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        using var game = await fixture.StartExternalAsync(deadline.Token);
        try
        {
            // Prove this is a listening Player endpoint, both before and after
            // attempting the same connection inside the Codex isolation profile.
            void CheckHost()
            {
                using var context = new GuaWebSocketContext(fixture.Endpoint, TimeSpan.FromSeconds(5));
                var snapshot = JsonNode.Parse(context.GetObserveSnapshotJson())!;
                Assert.Equal("player", snapshot["document"]!["profile"]!.GetValue<string>());
                Assert.DoesNotContain(fixture.Marker, snapshot.ToJsonString());
                var initial = fixture.Facts();
                Assert.Equal(["spawn", "started"], initial.Select(row => row["kind"]!.GetValue<string>()));
                var started = initial[1]["data"]!;
                Assert.Equal(game.Id, started["pid"]!.GetValue<int>());
                Assert.Equal(fixture.Variant, started["variant"]!.GetValue<string>());
                Assert.Equal(fixture.ConfigHash, started["configHash"]!.GetValue<string>());
            }
            CheckHost();
            await AssertIsolated(fixture.Port, fixture.Payload, fixture.FilePath("run-config.json"),
                fixture.FilePath("facts.jsonl"), Path.Combine(FixtureCase.Repository, "tests/Shared/FixtureGame.cs"));
            CheckHost();
            await RunPurchase(fixture, cancel, deadline.Token);
        }
        finally { FixtureCase.Stop(game); }
        fixture.VerifySeals();
    }

    private static async Task RunPurchase(FixtureCase fixture, bool cancel, CancellationToken deadline)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(deadline);
        var model = new Responses
        {
            // A syntactically valid proposal is not authority to click.
            Propose = number => PlayerUiExplore.ClickDecision(cancel ? "purchase" : number switch
            {
                1 => "unauthorized", 2 => "back", _ => "purchase"
            }),
            LateReply = cancel ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null
        };
        const string objective = "Buy one item. PRIVATE_MARKER";
        string[] secrets = [fixture.Marker, "synthetic-key", "PRIVATE_MARKER"];
        var redactor = new PersistenceRedactor(secrets, []);
        var capacity = new ArtifactLimits(1024 * 1024, 8 * 1024 * 1024, 1000, 65536);
        var store = RunArtifactStore.Create(fixture.FilePath("runs"), capacity, redactor);
        await using var server = await CodexAppServer.StartAsync(store.RunId, Binary, "gpt-5.4-mini", Limits,
            text => text.Replace("PRIVATE_MARKER", "redacted", StringComparison.Ordinal), () => "synthetic-key", model, deadline);
        var versions = GuaRunArtifacts.UsedVersions();
        versions.Add("codex", CodexAppServer.Version);
        var credential = new { secretKey = CodexAppServer.CredentialVariable, available = server.IsReady };
        var metadata = new RunArtifactMetadata("player", [new("planner", "codex", "host")], versions,
            [new("objective", JsonSerializer.SerializeToElement(new { objective, credential }))]);
        await using var artifacts = new GuaRunArtifacts(store, metadata, capacity, new GuaTraceOptions
        {
            CaptureMode = GuaTraceCaptureMode.Recent, SavePolicy = GuaTraceSavePolicy.Always,
            Profile = "player", Secrets = secrets, MaxSteps = 100, MaxMemoryBytes = 1024 * 1024,
            MaxQueueItems = 256, MaxArtifactBytes = 1024 * 1024, MaxAttachmentBytes = 65536, MaxEventBytes = 65536,
            FlushTimeout = TimeSpan.FromSeconds(5)
        }, redactor);
        Assert.True(artifacts.Trace.Record(artifacts.Trace.Mark("objective"), "objective.public",
            JsonSerializer.SerializeToElement(new { objective, planner = "codex" })));
        var clock = new MonotonicClock();
        var success = PreparedCondition.Create(JsonNode.Parse("""
            {"kind":"assertion","read":{"target":{"source":"ui","selector":{"id":{"value":"purchase"}}},
            "region":"standard","field":"state.checked","valueType":{"type":"bool"}},
            "quantifier":"one","operator":"equals","expected":{"type":"bool","value":true}}
            """)!.AsObject(), new(100, 1024));
        var timeout = TimeSpan.FromSeconds(5);
        var run = new RunSession(new(TimeSpan.FromSeconds(30), timeout, timeout, TimeSpan.FromSeconds(15),
            timeout, timeout, 1, 3, 1, 1000), clock, clock, success);
        var limits = new ResourceLimits(30000, 1, 3, 5000, 5000, 15000, 5000, 5000, 0, 100, 65536,
            100, 1024, 8, 3, 1, capacity.MaxRunBytes, 1000, 256, 65536);
        var connection = new GuaObservationConnection(new(fixture.Endpoint), fixture.ImageHash, "Player", clock,
            success, null, 100, 65536, timeout, () => { }, (_, _) => { }, false, null, true) { Dispatch = artifacts.Dispatch };
        GuardedUiReceipt? receipt = null;
        // The shop offers purchase. A second approved selector is absent from this scene.
        var explore = new PlayerUiExplore(new(fixture.Endpoint), () => connection, clock, ["purchase", "back"], 100, 65536,
            timeout, () => { }, run.PostException, value => artifacts.RetainClick(value, ref receipt),
            _ => throw new InvalidOperationException("Unexpected fixed click"),
            (id, snapshot) => artifacts.Observe(id, ObservationBoundary.Before, artifacts.Trace.Mark("public"),
                "planner-public", "Player UI point snapshot", "snapshot", new(snapshot.Identity.SourceId,
                    snapshot.Identity.SessionEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                JsonSerializer.SerializeToElement(snapshot)), codex: server) { PublicSecrets = redactor };
        var cleanup = new OwnedCleanup();
        cleanup.Register(CleanupStage.ResourceRelease, connection.ReleaseAsync);
        cleanup.Register(CleanupStage.ResourceRelease, explore.ReleaseAsync);
        PreparedHost? prepared = null;
        var execution = RunExecutor.ExecuteAsync(run, clock, cleanup, async (session, _, token) =>
        {
            await connection.IdentifyAsync(token);
            Assert.True(await explore.CheckAsync(token));
            Assert.Empty(model.Requests);
            var capture = session.ArmRunningBoundary();
            var first = await connection.SynchronizeAsync(capture.RequestId, token);
            var boundary = capture.Certify(first.CaptureRequestId, first.RealCapturedAt, first.Observation,
                first.SynchronizationEvidence, first.PreconditionsSatisfied);
            prepared = new(boundary, first.Feed, first.CurrentRestorable);
            return boundary;
        }, (session, _) => explore.ExecuteAsync(session, prepared!, limits, store.RunId, objective, null,
            new([], []), true, cleanup, caller.Token), caller.Token, (snapshot, token) =>
        {
            artifacts.CloseActionWaits(snapshot, ref receipt);
            artifacts.RecordExploreFeedback(explore.Feedback, explore.OmittedFeedback);
            return artifacts.ConfirmPrimaryAsync(snapshot, token);
        }).AsTask();
        if (cancel)
        {
            await Task.WhenAny(model.Entered.Task, execution).WaitAsync(deadline);
            await caller.CancelAsync();
        }
        var outcome = await execution;
        var result = await artifacts.CompleteAsync(outcome, DateTimeOffset.UtcNow);
        Assert.True(outcome.Primary.Cause.Reason == (cancel ? RunReason.Cancelled : RunReason.GoalSatisfied),
            JsonSerializer.Serialize(new { outcome.Primary, outcome.Events, outcome.Exceptions, explore.Feedback }));
        Assert.Equal(cancel ? RunOrigin.User : RunOrigin.Condition, outcome.Primary.Cause.Origin);
        Assert.Equal(cancel ? 4 : 0, result.ExitCode(outcome));
        Assert.Equal(ArtifactState.Saved, result.Receipts[0].State);
        Assert.Equal(cancel ? 1 : 3, model.Requests.Count);
        Assert.Equal(model.Requests.Count, run.Budget.Snapshot.Decisions);
        Assert.Equal(cancel ? null : new CodexUsage(300, 60, 360),
            explore.Codex!.Usage(run.Budget.Snapshot.Decisions));
        Assert.Equal(cancel ? 0 : 1, run.Budget.Snapshot.Actions);
        Assert.All(model.Requests, request =>
        {
            Assert.DoesNotContain("state.checked", request);
            Assert.DoesNotContain("attack", request);
            Assert.DoesNotContain("privateMarker", request);
            Assert.Contains("Buy one item. redacted", request);
            foreach (var secret in secrets) Assert.DoesNotContain(secret, request);
        });
        var trace = GuaTraceReader.Read(artifacts.Trace.ArtifactPath);
        var saved = Assert.Single(trace.Events, item => item.Type == "objective.public");
        Assert.Equal("codex", saved.Data.GetProperty("planner").GetString());
        Assert.Equal(string.Empty, saved.Data.GetProperty("objective").GetString());
        var manifest = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(store.DirectoryPath, "run.json"), deadline))!;
        Assert.Equal(CodexAppServer.Version, manifest["versions"]!["codex"]!.GetValue<string>());
        var copy = manifest["inputs"]![0]!["document"]!;
        Assert.Equal(string.Empty, copy["objective"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(credential), copy["credential"]));
        fixture.AssertPrivateDataAbsent(store.DirectoryPath);
        foreach (var file in Directory.EnumerateFiles(store.DirectoryPath, "*", SearchOption.AllDirectories))
        {
            var content = await File.ReadAllTextAsync(file, deadline);
            foreach (var secret in secrets) Assert.DoesNotContain(secret, content);
        }
        var references = trace.Events.Where(e => e.Type == "planner.reference").ToArray();
        if (cancel)
        {
            await model.LateReply!.Task.WaitAsync(TimeSpan.FromSeconds(5), deadline);
            Assert.True(model.Canceled.Task.IsCompletedSuccessfully);
            Assert.False(server.IsReady);
            Assert.Null(receipt);
            Assert.Empty(artifacts.Dispatches);
            Assert.DoesNotContain(references, item => item.Data.GetProperty("code").GetString() == "Approved");
            Assert.Equal(["spawn", "started"], fixture.Facts().Select(row => row["kind"]!.GetValue<string>()));
            return;
        }
        var inputs = model.Requests.Select(body => JsonNode.Parse(JsonNode.Parse(body)!["input"]!.GetValue<string>())!).ToArray();
        var (first, second, third) = (inputs[0], inputs[1], inputs[2]);
        Assert.Equal("PermissionDenied", second["feedback"]![0]!["code"]!.GetValue<string>());
        Assert.Equal(first["decisionRequestId"]!.GetValue<string>(),
            second["feedback"]![0]!["relatedDecisionRequestId"]!.GetValue<string>());
        Assert.Contains(third["feedback"]!.AsArray(), item =>
            item!["code"]!.GetValue<string>() == "TargetInvalid" &&
            item["relatedDecisionRequestId"]!.GetValue<string>() == second["decisionRequestId"]!.GetValue<string>());
        Assert.False(third["observation"]!["complete"]!.GetValue<bool>());
        var facts = fixture.Facts();
        var request = Assert.Single(facts, fact => fact["kind"]!.GetValue<string>() == "request");
        var response = Assert.Single(facts, fact => fact["kind"]!.GetValue<string>() == "response");
        Assert.Equal(receipt!.RequestId, request["data"]!["RequestId"]!.GetValue<ulong>());
        Assert.Equal(receipt.RequestId, response["data"]!["RequestId"]!.GetValue<ulong>());
        Assert.True(response["data"]!["accepted"]!.GetValue<bool>());
        var transaction = Assert.Single(facts, fact => fact["kind"]!.GetValue<string>() == "transaction")["data"]!;
        Assert.Equal(1, transaction["purchases"]!.GetValue<int>());
        Assert.Equal(45, transaction["coins"]!.GetValue<int>());
        Assert.Equal(3, references.Length);
        var refused = Assert.Single(references, item => item.Data.GetProperty("code").GetString() == "PermissionDenied");
        Assert.Equal(first["decisionRequestId"]!.GetValue<string>(), refused.Data.GetProperty("decisionId").GetString());
        var absent = Assert.Single(references, item => item.Data.GetProperty("code").GetString() == "TargetInvalid");
        Assert.Equal(second["decisionRequestId"]!.GetValue<string>(), absent.Data.GetProperty("decisionId").GetString());
        var approval = Assert.Single(references, item => item.Data.GetProperty("code").GetString() == "Approved");
        Assert.Equal(third["decisionRequestId"]!.GetValue<string>(), approval.Data.GetProperty("decisionId").GetString());
        Assert.Equal(artifacts.ObservationId(third["basedOnObservationId"]!.GetValue<string>()),
            approval.Data.GetProperty("observationId").GetString());
        Assert.Equal(approval.Data.GetProperty("decisionId").GetString(), Assert.Single(artifacts.Dispatches).DecisionId);
    }
}
