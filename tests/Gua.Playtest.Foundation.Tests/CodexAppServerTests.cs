using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Preparation;
using Gua.Playtest.Planners.Codex;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CodexAppServerTests
{
    // A truncated stream can end before the complete item repeats its text.
    internal const string InterleavedCredential =
        "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg\",\"output_index\":0,\"content_index\":0,\"delta\":\"synthetic-\"}\n\n" +
        "data: {\"type\":\"response.reasoning_summary_text.delta\",\"item_id\":\"reason\",\"output_index\":1,\"summary_index\":0,\"delta\":\"x\"}\n\n" +
        "data: {\"type\":\"response.output_text.delta\",\"item_id\":\"msg\",\"output_index\":0,\"content_index\":0,\"delta\":\"key\"}\n\n";

    [Theory]
    [InlineData(InterleavedCredential, true)]
    [InlineData("data: {\"text\":\"purchase\"}\n\ndata: [DONE]\n\n", false)]
    [InlineData("data: {\"delta\":\"synthetic-\"}\n\ndata: {\"delta\":\"other\"}\n\n", false)]
    [InlineData(": synthetic-key\n\ndata: {}\n\n", true)]
    [InlineData("data: {\"synthetic\\u002Dkey\":123}\n\n", true)]
    [InlineData("data: {\"text\":\"{\\\"id\\\":\\\"replacement\\\\u002Dkey\\\"}\"}\n\n", true)]
    [InlineData("data: {\"delta\":\"synthe\"}\r\n\r\ndata: {\"delta\":\"tic-key\"}\r\n\r\n", true)]
    [InlineData("data: {\"delta\":\"replacement\\\\u00\"}\n\ndata: {\"delta\":\"2dkey\"}\n\n", true)]
    public async Task ResponseFilterChecksTheEntireStreamBeforeTransfer(string events, bool expected)
    {
        Assert.Equal(expected, await CodexModelBridge.ReflectsCredentialAsync(Encoding.UTF8.GetBytes(events),
            "synthetic-key", "replacement-key", default));
    }

    [Theory]
    [InlineData("other", 0, 0)]
    [InlineData("msg", 1, 0)]
    [InlineData("msg", 0, 1)]
    public async Task InterleavedOutputPartsCannotHideCredentials(string item, int output, int content)
    {
        var events = InterleavedCredential.Replace("response.reasoning_summary_text.delta", "response.output_text.delta")
            .Replace("reason", item).Replace("\"output_index\":1", "\"output_index\":" + output)
            .Replace("\"summary_index\":0", "\"content_index\":" + content);
        Assert.True(await CodexModelBridge.ReflectsCredentialAsync(Encoding.UTF8.GetBytes(events),
            "synthetic-key", "replacement-key", default));
        Assert.False(await CodexModelBridge.ReflectsCredentialAsync(Encoding.UTF8.GetBytes(events.Replace("synthetic-", "normal-")),
            "synthetic-key", "replacement-key", default));
    }

    [Fact]
    public async Task ResponseFilterHonorsCancellationAndRejectsInvalidData()
    {
        var token = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CodexModelBridge.ReflectsCredentialAsync([], "key", "key", token));
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            CodexModelBridge.ReflectsCredentialAsync("data: not-json\n\n"u8.ToArray(), "key", "key", default));
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            CodexModelBridge.ReflectsCredentialAsync("data: {\"type\":\"response.output_text.delta\",\"delta\":\"x\"}\n\n"u8.ToArray(), "key", "key", default));
        await Assert.ThrowsAnyAsync<JsonException>(() =>
            CodexModelBridge.ReflectsCredentialAsync("data: {\"delta\":\"one\",\"delta\":\"two\"}\n\n"u8.ToArray(), "key", "key", default));
        await Assert.ThrowsAsync<DecoderFallbackException>(() =>
            CodexModelBridge.ReflectsCredentialAsync([0xFF], "key", "key", default));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task BothExternalTransferAndChargesRequireConsentBeforeResolvingOrLaunching(bool external, bool charges)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CodexAppServer.OpenAsync("r", "not-an-executable", "m", new(1024, 10, TimeSpan.FromSeconds(1)),
                s => s, external, charges));
        Assert.Equal("CodexConsentRequired", error.Message);
    }

    [Fact]
    public void CredentialReferenceIsExcludedFromGameChildrenAndReplayBindings()
    {
        var name = CodexAppServer.CredentialVariable;
        Assert.True(SystemProcessLauncher.IsPlannerCredential(name));
        var start = new System.Diagnostics.ProcessStartInfo();
        start.Environment[name] = "synthetic";
        SystemProcessLauncher.RemovePlannerCredentials(start);
        Assert.False(start.Environment.ContainsKey(name));
        foreach (var reference in new[] { name, name.ToLowerInvariant() })
        {
            var error = Assert.Throws<InvalidDataException>(() => PlanSecretBindings.Resolve(
                [new JsonObject { ["secretKey"] = "player" }], ["player=" + reference], [], forReplay: true));
            Assert.Equal("SecretBindingInvalid", error.Message);
        }
    }

    [Theory]
    [InlineData("Debug")]
    [InlineData("Testing")]
    [InlineData("private")]
    [InlineData("epoch")]
    [InlineData("duplicate")]
    [InlineData("reads")]
    [InlineData("actions")]
    [InlineData("observationBytes")]
    [InlineData("definitionBytes")]
    public void SchemaValidityAloneNeverAuthorizesPublishingAnObservation(string invalid)
    {
        var input = NonPublicInput(invalid);
        Assert.True(PlannerExchange.Validate(Encoding.UTF8.GetBytes(ContractJson.Serialize(input)), "plannerInput").IsValid);
        Assert.Null(PlannerExchange.PlayerSnapshot(input));
        var player = PlannerGateTests.ProjectLabels();
        var snapshot = Assert.IsType<PlannerInputDocument>(PlannerExchange.PlayerSnapshot(player));
        player.Observation["profile"] = "Debug";
        Assert.Equal("Player", snapshot.Observation["profile"]!.GetValue<string>());
    }

    internal static PlannerInputDocument NonPublicInput(string invalid)
    {
        var input = PlannerGateTests.ProjectLabels() with { DecisionRequestId = "direct-" + invalid };
        if (invalid == "reads")
        {
            var reads = input.Observation["reads"]!.AsArray();
            var second = reads[0]!.DeepClone();
            second["read"]!["field"] = "enabled";
            reads.Add(second);
            return input with { Limits = input.Limits with { MaxObservationNodes = 1 } };
        }
        if (invalid == "observationBytes")
            return input with { Limits = input.Limits with { MaxObservationBytes = Size(input.Observation) - 1 } };
        var action = JsonNode.Parse("""
            {"id":"jump","description":"Jump","valueType":"button","active":true,
             "holdable":false,"bindings":[],"risk":"safe","requiresConfirmation":false}
            """)!.AsObject();
        var actions = input.ActionDefinitions["actions"]!.AsArray();
        actions.Add(action);
        if (invalid == "actions")
        {
            var second = action.DeepClone();
            second["id"] = "run";
            actions.Add(second);
            return input with { Limits = input.Limits with { MaxObservationNodes = 1 } };
        }
        if (invalid == "definitionBytes")
        {
            action["description"] = new string('a', 1024);
            return input with { Limits = input.Limits with { MaxObservationBytes = Size(input.ActionDefinitions) - 1 } };
        }
        if (invalid == "private") action["agentExposure"] = "private";
        else if (invalid == "duplicate") actions.Add(action.DeepClone());
        else if (invalid == "epoch") input.ActionDefinitions["sessionEpoch"] = 2;
        else input.Observation["profile"] = invalid;
        return input;
    }

    private static int Size(JsonObject value) => Encoding.UTF8.GetByteCount(value.ToJsonString());

    [Theory]
    [InlineData("reads")]
    [InlineData("actions")]
    [InlineData("observationBytes")]
    [InlineData("definitionBytes")]
    public void PublicSnapshotAcceptsTheExactObservationAndDefinitionCeilings(string bound)
    {
        var input = NonPublicInput(bound);
        var limits = input.Limits with
        {
            MaxObservationNodes = Math.Max(input.Observation["reads"]!.AsArray().Count, input.ActionDefinitions["actions"]!.AsArray().Count),
            MaxObservationBytes = Math.Max(Size(input.Observation), Size(input.ActionDefinitions))
        };
        Assert.NotNull(PlannerExchange.PlayerSnapshot(input with { Limits = limits }));
    }

    [Fact]
    public void RawDefinitionBytesCountEvenWhenSchemaNormalizationShortensTheInput()
    {
        var input = NonPublicInput("definitionBytes");
        var max = Size(input.ActionDefinitions);
        input = input with { Limits = input.Limits with { MaxObservationBytes = max } };
        var canonical = Encoding.UTF8.GetBytes(ContractJson.Serialize(input));
        Assert.NotNull(PlannerExchange.ReadPlayerSnapshot(canonical));
        input.ActionDefinitions["revision"] = JsonNode.Parse("1.0000");
        var expanded = Encoding.UTF8.GetBytes(ContractJson.Serialize(input));
        Assert.Equal(max + 5, Size(input.ActionDefinitions));
        Assert.True(PlannerExchange.Validate(expanded, "plannerInput").IsValid);
        Assert.Null(PlannerExchange.ReadPlayerSnapshot(expanded));
        Assert.Null(PlannerExchange.PlayerSnapshot(input));
        Assert.Null(PlannerExchange.ReadPlayerSnapshot([.. Encoding.UTF8.Preamble, .. expanded]));
    }

    [Fact]
    public void HostDoesNotPropagatePrivateActivityBaggageOrAmbientCredentials()
    {
        using var handler = CodexAppServer.CreateHandler();
        Assert.Null(handler.ActivityHeadersPropagator);
        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Credentials);
    }

    [Fact]
    public async Task UnknownBinaryOrUnsupportedOSFailsClosedBeforeResolvingCredential()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "not the pinned executable");
            var resolved = false;
            using var handler = new HttpClientHandler();
            var error = await Record.ExceptionAsync(() => CodexAppServer.StartAsync("run", file, "model",
                new(1024, 10, TimeSpan.FromSeconds(1)), s => s, () => { resolved = true; return null; }, handler, default));
            Assert.True(error is PlatformNotSupportedException or InvalidOperationException);
            Assert.Equal("CodexIsolationUnavailable", error.Message);
            Assert.False(resolved);
            var publicError = await Record.ExceptionAsync(() => CodexAppServer.OpenAsync("run", file, "model",
                new(1024, 10, TimeSpan.FromSeconds(1)), s => s, true, true));
            Assert.Equal("CodexIsolationUnavailable", publicError?.Message);
            Assert.Equal("not the pinned executable", await File.ReadAllTextAsync(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task ByteFramingEnforcesExactLimitAndNeverReturnsPartialOrCanceledReplies()
    {
        static JsonLineReader Reader(string data) => new(new MemoryStream(Encoding.UTF8.GetBytes(data)));
        var frame = new string('a', 8193);
        var reader = Reader(frame + "\n{}\n");
        Assert.Equal(frame, Encoding.UTF8.GetString((await reader.ReadAsync(frame.Length, default))!));
        Assert.Equal("{}", Encoding.UTF8.GetString((await reader.ReadAsync(2, default))!));
        Assert.Null(await reader.ReadAsync(2, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => Reader(frame + "\n").ReadAsync(8192, default).AsTask());
        await Assert.ThrowsAsync<InvalidDataException>(() => Reader("あ\n").ReadAsync(2, default).AsTask());
        await Assert.ThrowsAsync<EndOfStreamException>(() => Reader("{}").ReadAsync(5, default).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reader("{}\n").ReadAsync(5, new(true)).AsTask());
    }

    [Fact]
    public async Task InterruptOnlyWritesTheOwnedTurnIdentifiersAndRevokesTheModelPermit()
    {
        using var input = new MemoryStream();
        var revoked = false;
        var stdio = new CodexStdioTransport(input, Stream.Null, (_, _) => throw new InvalidOperationException(), () => revoked = true);
        await stdio.InterruptAsync("thread-a", "turn-b");
        Assert.True(revoked);
        var line = Encoding.UTF8.GetString(input.ToArray());
        Assert.EndsWith("\n", line);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(line), JsonNode.Parse(
            """{"method":"turn/interrupt","id":0,"params":{"threadId":"thread-a","turnId":"turn-b"}}""")));
    }

    [Theory]
    [InlineData("commandExecution")]
    [InlineData("mcpToolCall")]
    [InlineData("fileChange")]
    [InlineData("webSearch")]
    [InlineData("dynamicToolCall")]
    [InlineData("unknown")]
    public void ToolItemsAndTerminalToolHistoryCloseStdio(string type)
    {
        var item = new { type };
        Assert.Throws<IOException>(() => CodexStdioTransport.CheckItems(JsonSerializer.SerializeToElement(new { item })));
        Assert.Throws<IOException>(() => CodexStdioTransport.CheckItems(JsonSerializer.SerializeToElement(
            new { turn = new { items = new[] { item } } })));
    }

    [Theory]
    [InlineData("""{"kind":"finish","report":"stuck"}""", true)]
    [InlineData("""{"kind":"wait","durationMilliseconds":10}""", true)]
    [InlineData("""{"kind":"execute","mode":"single","action":{"kind":"ui","operation":"click","selector":{"id":{"value":"public"}}}}""", true)]
    [InlineData("""{"kind":"execute","mode":"single","action":{"kind":"ui","operation":"focus","selector":{"id":{"value":"public"}}}}""", true)]
    [InlineData("""{"kind":"observe","reads":[{"target":{"source":"ui","selector":{"id":{"value":"public"}}},"region":"standard","field":"visible","valueType":{"type":"bool"}}]}""", false)]
    public void OnlyTheRequestedSubsetOfValidRunnerDecisionsCanLeaveTheProvider(string decision, bool supported)
    {
        var bytes = Encoding.UTF8.GetBytes(ContractJson.Serialize(new PlannerDecisionDocument("run-1", "request-1",
            "observation-1", JsonNode.Parse(decision)!.AsObject())));
        Assert.True(PlannerExchange.Validate(bytes, "plannerDecision").IsValid);
        Assert.Equal(supported, CodexAppServer.IsSupported(bytes));
    }
}
