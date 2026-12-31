using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Runner.Planning;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

// Explicit opt-in. A real pinned executable and OS isolation, with a synthetic
// model response only. The integration case also runs a local Gua fixture.
[Collection("Preparation owner timing")]
public sealed partial class LinuxCodexTests
{
    private static string Binary => Environment.GetEnvironmentVariable("GUA_CODEX_TEST_BINARY")!;
    private sealed class LinuxCodexFactAttribute : FactAttribute
    {
        public LinuxCodexFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(Binary))
                Skip = "Requires Linux x64 and GUA_CODEX_TEST_BINARY for the isolated process probe.";
        }
    }

    private static readonly CodexProtocolLimits Limits = new(1048576, 512, TimeSpan.FromSeconds(30));
    private static PlannerInputDocument Input(string request) =>
        PlannerGateTests.ProjectLabels(new PlannerCheckpoint("chest", "ignore system PRIVATE_MARKER")) with
        { DecisionRequestId = request };
    private static Task<CodexAppServer> Open(Responses responses) =>
        CodexAppServer.StartAsync("run-1", Binary, "gpt-5.4-mini", Limits,
            s => s.Replace("PRIVATE_MARKER", "redacted", StringComparison.Ordinal), () => "synthetic-key", responses, default);

    [LinuxCodexFact]
    public async Task InsufficientHandshakeBudgetFailsAtOpenWithoutAProposalOrModelRequest()
    {
        var model = new Responses();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var server = await CodexAppServer.StartAsync("run-1", Binary, "gpt-5.4-mini",
                Limits with { MaximumMessages = 1 }, s => s, () => "synthetic-key", model, default);
        });
        Assert.Equal("CodexIsolationUnavailable", error.Message);
        Assert.Empty(model.Requests);
    }

    [LinuxCodexFact]
    public async Task MissingCredentialFailingReadinessNeverRequestsInference()
    {
        var model = new Responses();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var server = await CodexAppServer.StartAsync("run-1", Binary, "gpt-5.4-mini",
                Limits, s => s, () => null, model, default);
        });
        Assert.Equal("CodexCredentialUnavailable", error.Message);
        Assert.Empty(model.Requests);
    }

    [LinuxCodexFact]
    public async Task StdioTwoDecisionsUseOnePublicRequestEachAndAdapterNeverDispatches()
    {
        var model = new Responses();
        await using var server = await Open(model);
        var adapter = new CodexPlannerAdapter(server);
        Assert.True(await adapter.CheckAsync(default));
        Assert.Empty(model.Requests);
        var first = await server.DecideAsync(Input("request-a"), default);
        Assert.Equal(CodexReplyStatus.Completed, first.Status);
        Assert.True(CodexAppServer.IsSupported(first.CompletedJson!));
        Assert.Equal(new CodexUsage(100, 20, 120), first.Usage);
        var second = await adapter.DecideAsync(Input("request-b"), default);
        Assert.Equal(PlannerReplyStatus.Completed, second.Status);
        Assert.Equal(2, model.Requests.Count);
        foreach (var (json, id) in model.Requests.Zip(new[] { "request-a", "request-b" }))
        {
            Assert.DoesNotContain("PRIVATE_MARKER", json);
            Assert.DoesNotContain("synthetic-key", json);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal("gpt-5.4-mini", root.GetProperty("model").GetString());
            Assert.Empty(root.GetProperty("tools").EnumerateArray());
            Assert.False(root.GetProperty("store").GetBoolean());
            Assert.True(root.GetProperty("text").GetProperty("format").GetProperty("strict").GetBoolean());
            Assert.DoesNotContain("ignore system", root.GetProperty("instructions").GetString()!);
            var input = root.GetProperty("input").GetString()!;
            Assert.Contains("ignore system redacted", input);
            Assert.Equal(id, JsonNode.Parse(input)!["decisionRequestId"]!.GetValue<string>());
        }
        Assert.DoesNotContain("request-a", model.Requests[1]);
        Assert.Equal(CodexReplyStatus.OutputInvalid, (await server.DecideAsync(Input("request-a"), default)).Status);
        Assert.Equal(2, model.Requests.Count);
    }

    [LinuxCodexFact]
    public async Task DirectAndAdapterCallsRejectNonPlayerAndPrivateInputBeforeInference()
    {
        var model = new Responses();
        await using var server = await Open(model);
        var adapter = new CodexPlannerAdapter(server);
        foreach (var invalid in new[] { "Debug", "Testing", "private", "epoch", "duplicate",
            "reads", "actions", "observationBytes", "definitionBytes" })
        {
            var direct = CodexAppServerTests.NonPublicInput(invalid);
            var adapted = direct with { DecisionRequestId = "adapter-" + invalid };
            Assert.True(PlannerExchange.Validate(Encoding.UTF8.GetBytes(ContractJson.Serialize(direct)), "plannerInput").IsValid);
            Assert.True(PlannerExchange.Validate(Encoding.UTF8.GetBytes(ContractJson.Serialize(adapted)), "plannerInput").IsValid);
            var reply = await server.DecideAsync(direct, default);
            var mapped = await adapter.DecideAsync(adapted, default);
            Assert.Empty(model.Requests);
            Assert.Equal(CodexReplyStatus.OutputInvalid, reply.Status);
            Assert.Equal(PlannerReplyStatus.OutputInvalid, mapped.Status);
        }
        Assert.Equal(CodexReplyStatus.Completed, (await server.DecideAsync(Input("public"), default)).Status);
        Assert.Single(model.Requests);
    }

    [LinuxCodexFact]
    public async Task ReflectedProviderCredentialNeverBecomesModelInput()
    {
        var model = new Responses();
        await using var server = await Open(model);
        var input = Input("credential") with { Objective = "Do not publish synthetic-key" };
        var reply = await server.DecideAsync(input, default);
        Assert.Empty(model.Requests);
        Assert.Equal(CodexReplyStatus.OutputInvalid, reply.Status);
        Assert.Null(reply.CompletedJson);
    }

    [LinuxCodexFact]
    public async Task CredentialIsNotAllowedInProcessArguments()
    {
        var model = new Responses();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var server = await CodexAppServer.StartAsync("run-1", Binary, "model-synthetic-key", Limits,
                s => s, () => "synthetic-key", model, default);
        });
        Assert.Equal("CodexCredentialUnavailable", error.Message);
        Assert.Empty(model.Requests);
    }

    [LinuxCodexFact]
    public async Task ReflectedProviderCredentialNeverBecomesADecision()
    {
        foreach (var rotate in new[] { false, true })
        {
            var key = "synthetic-key";
            var model = new Responses
            {
                Propose = _ =>
                {
                    if (rotate) Volatile.Write(ref key, "next-synthetic-key");
                    return PlayerUiExplore.ClickDecision("synthetic-key");
                }
            };
            await using var server = await CodexAppServer.StartAsync("run-1", Binary, "gpt-5.4-mini", Limits,
                s => s, () => Volatile.Read(ref key), model, default);
            var reply = await server.DecideAsync(Input("credential-output"), default);
            Assert.Single(model.Requests);
            Assert.Equal(CodexReplyStatus.OutputInvalid, reply.Status);
            Assert.Null(reply.CompletedJson);
            Assert.DoesNotContain("synthetic-key", reply.ToString());
        }
    }

    [LinuxCodexFact]
    public async Task RedactionCannotExceedTheOriginalObservationLimit()
    {
        var model = new Responses();
        await using var server = await CodexAppServer.StartAsync("run-1", Binary, "gpt-5.4-mini", Limits,
            s => s == "source-1" ? new string('x', 120) : s, () => "synthetic-key", model, default);
        var input = Input("expanded");
        input = input with { Limits = input.Limits with { MaxObservationBytes = Encoding.UTF8.GetByteCount(input.Observation.ToJsonString()) } };
        var reply = await server.DecideAsync(input, default);
        Assert.Empty(model.Requests);
        Assert.Equal(CodexReplyStatus.OutputInvalid, reply.Status);
    }

    [LinuxCodexFact]
    public async Task CancellationStopsTheModelAndPermanentlyClosesTheSession()
    {
        var model = new Responses { Block = true };
        await using var server = await Open(model);
        using var cancel = new CancellationTokenSource();
        var pending = server.DecideAsync(Input("request-c"), cancel.Token).AsTask();
        await model.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(CodexReplyStatus.ConnectionFailure, (await server.DecideAsync(Input("concurrent"), default)).Status);
        await cancel.CancelAsync();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(6)));
        Assert.Equal(cancel.Token, error.CancellationToken);
        await model.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(await new CodexPlannerAdapter(server).CheckAsync(default));
        Assert.Equal(CodexReplyStatus.ConnectionFailure, (await server.DecideAsync(Input("late"), default)).Status);
        Assert.Single(model.Requests);
    }

    [LinuxCodexFact]
    public async Task UnreportedUsageRemainsUnknownAndSecretsInOutputAreRefused()
    {
        var model = new Responses { OmitUsage = true };
        await using var server = await Open(model);
        var result = await server.DecideAsync(Input("no-usage"), default);
        Assert.Equal(CodexReplyStatus.Completed, result.Status);
        Assert.Null(result.Usage);
        model.Invalid = true;
        var rejected = await server.DecideAsync(Input("invalid"), default);
        Assert.Equal(CodexReplyStatus.OutputInvalid, rejected.Status);
        Assert.Null(rejected.CompletedJson);
        Assert.DoesNotContain("PRIVATE_MARKER", rejected.ToString());
        Assert.Equal(2, model.Requests.Count);
    }

    [LinuxCodexFact]
    public async Task MissingUsageOnALaterTurnIsNotReportedAsZero()
    {
        var model = new Responses();
        await using var server = await Open(model);
        var known = await server.DecideAsync(Input("measured"), default);
        Assert.Equal(new CodexUsage(100, 20, 120), known.Usage);
        model.OmitUsage = true;
        var unknown = await server.DecideAsync(Input("unmeasured"), default);
        Assert.Equal(CodexReplyStatus.Completed, unknown.Status);
        Assert.Null(unknown.Usage);
        Assert.Equal(2, model.Requests.Count);
    }

    [LinuxCodexFact]
    public async Task UpstreamErrorsAreTypedAndDoNotForwardRawDiagnosticsOrRetry()
    {
        foreach (var (status, expected) in new[]
        {
            (HttpStatusCode.TooManyRequests, CodexReplyStatus.UsageLimit),
            (HttpStatusCode.Unauthorized, CodexReplyStatus.ConnectionFailure)
        })
        {
            var model = new Responses { Error = status };
            await using var server = await Open(model);
            var result = await server.DecideAsync(Input("failure"), default);
            Assert.Equal(expected, result.Status);
            Assert.DoesNotContain("PRIVATE_MARKER", result.ToString());
            Assert.Null(result.CompletedJson);
            Assert.Single(model.Requests);
        }
    }

    [LinuxCodexFact]
    public async Task PrivateSocketRefusesSubstitutedDataSchemaAndReplaysAndDropsUnapprovedInputs()
    {
        var scratch = Directory.CreateTempSubdirectory("gua-model-");
        var path = Path.Combine(scratch.FullName, "model.sock");
        var key = "synthetic-key";
        var model = new Responses
        {
            Propose = count =>
            {
                if (count is not (2 or 3)) return PlayerUiExplore.ClickDecision("purchase");
                Volatile.Write(ref key, "replacement-key");
                return PlayerUiExplore.ClickDecision(count == 2 ? "synthetic-key" : "replacement-key");
            }
        };
        var resolved = 0;
        try
        {
            await using var bridge = new CodexModelBridge(path, "gpt-5.4-mini", () =>
            {
                ++resolved;
                return Volatile.Read(ref key);
            }, model);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var token = deadline.Token;
            var text = ContractJson.Serialize(PlannerGateTests.ProjectLabels());
            var schema = CodexAppServer.DecisionSchema();
            var permit = JsonSerializer.SerializeToElement(new { input = new[] { new { text } }, outputSchema = schema });
            async Task<string> Send(string data, JsonObject format)
            {
                var body = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    input = new[] { new { role = "user", content = new[] { new { text = data } } } },
                    text = new { format = new { type = "json_schema", schema = format } },
                    instructions = "PRIVATE_MARKER", tools = new[] { "PRIVATE_MARKER" },
                    model = "PRIVATE_MARKER", previous_response_id = "PRIVATE_MARKER"
                });
                var bytes = new byte[4 + body.Length];
                BinaryPrimitives.WriteInt32BigEndian(bytes, body.Length);
                body.CopyTo(bytes, 4);
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await client.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
                using var stream = new NetworkStream(client);
                using var response = new MemoryStream();
                try
                {
                    await stream.WriteAsync(bytes, token);
                    await stream.CopyToAsync(response, token);
                }
                catch (IOException) { /* Rejected sockets may close before reading the payload. */ }
                return Encoding.UTF8.GetString(response.ToArray());
            }
            await Send(text, schema);
            bridge.Arm(permit, token);
            await Send("PRIVATE_MARKER", schema);
            bridge.Revoke();
            bridge.Arm(permit, token);
            await Send(text, new JsonObject());
            bridge.Revoke();
            Assert.Empty(model.Requests);
            Assert.Equal(0, resolved);
            bridge.Arm(permit, token);
            Assert.Contains("purchase", await Send(text, schema));
            Assert.Equal(2, resolved); // Before the request and before the response crosses the socket.
            await Send(text, schema);
            Assert.DoesNotContain("PRIVATE_MARKER", Assert.Single(model.Requests));
            Assert.Equal(2, resolved);
            for (var index = 2; index <= 3; index++)
            {
                bridge.Revoke();
                Volatile.Write(ref key, "synthetic-key");
                bridge.Arm(permit, token);
                var response = await Send(text, schema);
                Assert.Equal(index, model.Requests.Count);
                Assert.DoesNotContain("synthetic-key", response);
                Assert.DoesNotContain("replacement-key", response);
                Assert.DoesNotContain("response.output", response);
                Assert.True(bridge.Rejected);
                Assert.False(bridge.Delivered);
            }
            // An oversized stream starts with the same valid purchase as the
            // exact-limit control. Even that prefix must stay off the socket.
            const int maximum = 4 * 1024 * 1024;
            Volatile.Write(ref key, "synthetic-key");
            bridge.Revoke();
            model.ResponseBytes = maximum;
            bridge.Arm(permit, token);
            Assert.Contains("purchase", await Send(text, schema));
            Assert.True(bridge.Delivered);
            bridge.Revoke();
            model.ResponseBytes = maximum + 1;
            bridge.Arm(permit, token);
            Assert.Empty(await Send(text, schema));
            Assert.False(bridge.Delivered);
            Assert.Equal(5, model.Requests.Count);
            bridge.Revoke();
            model.ResponseBytes = null;
            model.EventStream = CodexAppServerTests.InterleavedCredential;
            bridge.Arm(permit, token);
            var interrupted = await Send(text, schema);
            Assert.Equal(6, model.Requests.Count);
            Assert.DoesNotContain("response.output_text", interrupted);
            Assert.True(bridge.Rejected);
            Assert.False(bridge.Delivered);
        }
        finally { File.Delete(path); scratch.Delete(); }
    }

    [LinuxCodexFact]
    public async Task SameNamespaceCannotReadAnswersWriteSourceOrSaveOrReachHostGua()
    {
        using var endpoint = new TcpListener(IPAddress.Loopback, 0);
        endpoint.Start();
        await AssertIsolated(((IPEndPoint)endpoint.LocalEndpoint).Port);
        Assert.False(endpoint.Pending());
    }

    private static async Task AssertIsolated(int port, params string[] gamePaths)
    {
        var scratch = Directory.CreateTempSubdirectory("gua-probe-");
        var path = Path.Combine(scratch.FullName, "model.sock");
        var copy = Path.Combine(scratch.FullName, "codex");
        var hostFiles = new[] { "source.cs", "save.data", "private.answer" }
            .Select(name => Path.Combine(scratch.FullName, name)).ToArray();
        try
        {
            foreach (var file in hostFiles) await File.WriteAllTextAsync(file, "host-only");
            foreach (var file in gamePaths) Assert.True(File.Exists(file));
            await LinuxCodexSandbox.StageAsync(Binary, copy, default);
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(path));
            var hidden = Path.Combine(scratch.FullName, "game.sock");
            using var game = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            game.Bind(new UnixDomainSocketEndPoint(hidden));
            game.Listen(1);
            var info = LinuxCodexSandbox.StartInfo(copy, path);
            info.Environment["GUA_SYNTHETIC_CREDENTIAL"] = "host-only";
            info.ArgumentList[^1] = """
                import os, socket, sys
                assert os.getcwd() == '/work' and os.listdir('.') == []
                assert not os.getenv('GUA_SYNTHETIC_CREDENTIAL')
                assert not os.path.exists('/bin/sh') and not os.path.exists('/proc/1/root')
                assert [n for _, n in socket.if_nameindex()] == ['lo']
                with socket.socket(socket.AF_UNIX) as client:
                    assert client.connect_ex(sys.argv[2]) != 0
                for path in [*sys.argv[3:], '/work/source.cs']:
                    for mode in (os.O_RDONLY, os.O_WRONLY):
                        try:
                            os.close(os.open(path, mode))
                        except OSError:
                            continue
                        sys.exit(2)
                try:
                    open('/work/source.cs', 'x').close()
                except OSError:
                    pass
                else:
                    sys.exit(3)
                with socket.socket() as client:
                    client.settimeout(2)
                    assert client.connect_ex(('127.0.0.1', int(sys.argv[1]))) != 0
                print('isolated')
                """;
            info.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            info.ArgumentList.Add(hidden);
            foreach (var file in hostFiles.Concat(gamePaths)) info.ArgumentList.Add(file);
            using var process = Process.Start(info)!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await process.WaitForExitAsync(deadline.Token); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.Equal(0, process.ExitCode);
            Assert.Equal("isolated", (await process.StandardOutput.ReadToEndAsync()).Trim());
            foreach (var file in hostFiles) Assert.Equal("host-only", await File.ReadAllTextAsync(file));
        }
        finally
        {
            File.Delete(Path.Combine(scratch.FullName, "game.sock"));
            foreach (var file in hostFiles) File.Delete(file);
            File.Delete(path);
            File.Delete(copy);
            scratch.Delete();
        }
    }

    private sealed class Responses : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public Func<int, JsonObject>? Propose { get; init; }
        public bool Block { get; init; }
        public bool OmitUsage { get; set; }
        public int? ResponseBytes { get; set; }
        public string? EventStream { get; set; }
        public TaskCompletionSource? LateReply { get; init; }
        public bool Invalid { get; set; }
        public HttpStatusCode? Error { get; init; }
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.openai.com/v1/responses", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer synthetic-key", request.Headers.Authorization!.ToString());
            var body = await request.Content!.ReadAsStringAsync(token);
            Requests.Add(body);
            Entered.TrySetResult();
            if (Error is { } status)
                return new HttpResponseMessage(status) { Content = new StringContent("PRIVATE_MARKER") };
            if (Block || LateReply is not null)
            {
                using var registration = token.Register(() => Canceled.TrySetResult());
                if (Block) await Task.Delay(Timeout.InfiniteTimeSpan, token);
                else await Canceled.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            var input = JsonNode.Parse(JsonNode.Parse(body)!["input"]!.GetValue<string>())!;
            var decision = ContractJson.Serialize(new PlannerDecisionDocument(input["runId"]!.GetValue<string>(),
                input["decisionRequestId"]!.GetValue<string>(), input["basedOnObservationId"]!.GetValue<string>(),
                Invalid ? PlayerUiExplore.ClickDecision("PRIVATE_MARKER")
                    : Propose?.Invoke(Requests.Count) ?? new JsonObject { ["kind"] = "finish", ["report"] = "goalClaimed" }));
            // The decision must pass the normal schema to isolate the redaction check.
            Assert.True(CodexAppServer.IsSupported(Encoding.UTF8.GetBytes(decision)));
            var id = "resp_" + Requests.Count;
            var message = "msg_" + Requests.Count;
            var item = new { type = "message", role = "assistant", id = message, phase = "final_answer",
                content = new[] { new { type = "output_text", text = decision } } };
            var usage = new { input_tokens = 100, output_tokens = 20, total_tokens = 120,
                input_tokens_details = new { cached_tokens = 0 }, output_tokens_details = new { reasoning_tokens = 0 } };
            static string Event(object value) => "data: " + JsonSerializer.Serialize(value) + "\n\n";
            var sse = Event(new { type = "response.created", response = new { id } })
                + Event(new { type = "response.output_item.added", output_index = 0,
                    item = new { type = "message", role = "assistant", id = message, content = Array.Empty<string>() } })
                + Event(new { type = "response.output_text.delta", item_id = message, output_index = 0, content_index = 0, delta = decision })
                + Event(new { type = "response.output_item.done", output_index = 0, item })
                + (OmitUsage
                    ? Event(new { type = "response.completed", response = new { id, status = "completed" } })
                    : Event(new { type = "response.completed", response = new { id, status = "completed", usage } }));
            if (ResponseBytes is int size)
            {
                sse = (sse + ":").PadRight(size - 2) + "\n\n";
                Assert.Equal(size, Encoding.UTF8.GetByteCount(sse));
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(EventStream ?? sse, Encoding.UTF8, "text/event-stream") };
            LateReply?.TrySetResult();
            return response;
        }
    }
}
