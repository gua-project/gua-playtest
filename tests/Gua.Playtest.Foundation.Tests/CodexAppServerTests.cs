using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Codex;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CodexAppServerTests
{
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
