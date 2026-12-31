using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Planners.Codex;

/// <summary>Run-scoped, opt-in Linux provider. Only the trusted host can authorize model use.</summary>
public sealed class CodexAppServer : ICodexDecisionBackend, IAsyncDisposable
{
    public const string CredentialVariable = "CODEX_API_KEY";
    public const string Version = "0.150.1";
    private readonly CodexProtocolBackend backend;
    private readonly DirectoryInfo directory;
    private readonly Process server;
    private readonly CodexModelBridge bridge;
    private readonly Task discard;
    private readonly CancellationTokenSource closing = new();
    private readonly Lazy<Task> close;
    private int active;

    private CodexAppServer(string run, DirectoryInfo directory, Process server, CodexModelBridge bridge, CodexProtocolLimits limits,
        Func<string, string> redact)
    {
        this.directory = directory;
        this.server = server;
        this.bridge = bridge;
        close = new(StopAsync);
        discard = server.StandardError.BaseStream.CopyToAsync(Stream.Null, closing.Token);
        var transport = new CodexStdioTransport(server.StandardInput.BaseStream, server.StandardOutput.BaseStream,
            ArmTurn, bridge.Revoke);
        backend = new(run, transport, DecisionSchema(), limits, redact);
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ActivityHeadersPropagator = null
    };

    public static Task<CodexAppServer> OpenAsync(string runId, string executable, string model,
        CodexProtocolLimits limits, Func<string, string> redact, bool allowExternalApi, bool acceptCharges,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!allowExternalApi || !acceptCharges) throw new InvalidOperationException("CodexConsentRequired");
        static string? Resolve() => Environment.GetEnvironmentVariable(CredentialVariable);
        return StartAsync(runId, executable, model, limits, redact, Resolve, null, token);
    }

    internal static async Task<CodexAppServer> StartAsync(string runId, string executable, string model,
        CodexProtocolLimits limits, Func<string, string> redact, Func<string?> resolve, HttpMessageHandler? handler,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(redact);
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("CodexIsolationUnavailable");
        if (!Regex.IsMatch(model, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}\z")) throw new ArgumentException("CodexModelInvalid");
        var directory = Directory.CreateTempSubdirectory("gua-codex-");
        var copy = Path.Combine(directory.FullName, "codex");
        var path = Path.Combine(directory.FullName, "model.sock");
        Process? process = null;
        CodexModelBridge? bridge = null;
        CodexAppServer? owner = null;
        bool missingCredential = false;
        try
        {
            await LinuxCodexSandbox.StageAsync(executable, copy, token).ConfigureAwait(false);
            handler ??= CreateHandler();
            bridge = new(path, model, resolve, handler);
            token.ThrowIfCancellationRequested();
            // Model is a child process argument. Reject secret-bearing values
            // before launch, then check readiness again after the handshake.
            missingCredential = !bridge.HasCredential;
            if (missingCredential || redact(model) != model) throw new InvalidOperationException();
            process = Process.Start(LinuxCodexSandbox.Launch(copy, path, model))
                ?? throw new InvalidOperationException();
            owner = new CodexAppServer(runId, directory, process, bridge, limits, redact);
            await owner.backend.PrepareAsync(token).ConfigureAwait(false);
            missingCredential = !bridge.HasCredential;
            if (missingCredential || process.HasExited || !bridge.IsListening) throw new InvalidOperationException();
            token.ThrowIfCancellationRequested();
            return owner;
        }
        catch
        {
            if (owner is not null)
            {
                await owner.CloseAfterFailureAsync().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException(missingCredential ? "CodexCredentialUnavailable" : "CodexIsolationUnavailable");
            }
            try
            {
                try { if (process is not null) Terminate(process); }
                finally
                {
                    process?.Dispose();
                    if (bridge is not null) await bridge.DisposeAsync().ConfigureAwait(false);
                    else handler?.Dispose();
                }
            }
            catch { /* Preserve the startup failure without exposing diagnostics. */ }
            try { Cleanup(directory); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException(missingCredential ? "CodexCredentialUnavailable" : "CodexIsolationUnavailable");
        }
    }

    /// <summary>Local readiness only. No network request or billing probe.</summary>
    public bool IsReady
    {
        get
        {
            try { return !closing.IsCancellationRequested && !server.HasExited && bridge.IsListening && bridge.HasCredential; }
            catch (InvalidOperationException) { return false; }
        }
    }

    // A host redactor can expand values or invalidate an otherwise valid
    // projection. Check the actual message before either stdio or model access.
    private void ArmTurn(JsonElement turn, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(turn.GetProperty("input")[0].GetProperty("text").GetString()!);
        if (PlannerExchange.ReadPlayerSnapshot(bytes) is null || bridge.ContainsCredential(bytes))
            throw new InvalidOperationException("CodexPrivateInput");
        token.ThrowIfCancellationRequested();
        bridge.Arm(turn, token);
    }

    public async ValueTask<CodexReply> DecideAsync(PlannerInputDocument input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (close.IsValueCreated || Interlocked.CompareExchange(ref active, 1, 0) != 0)
            return new(CodexReplyStatus.ConnectionFailure);
        try
        {
            if (closing.IsCancellationRequested || close.IsValueCreated) return new(CodexReplyStatus.ConnectionFailure);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, closing.Token);
            var snapshot = PlannerExchange.PlayerSnapshot(input);
            if (snapshot is null) return new(CodexReplyStatus.OutputInvalid);
            var reply = await backend.DecideAsync(snapshot, linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            if (bridge.Limited) reply = new(CodexReplyStatus.UsageLimit, Usage: reply.Usage);
            if (bridge.Rejected) reply = new(CodexReplyStatus.OutputInvalid, Usage: reply.Usage);
            if (reply.Status == CodexReplyStatus.Completed && !bridge.Delivered)
                reply = new(CodexReplyStatus.ConnectionFailure, Usage: reply.Usage);
            if (reply.Status == CodexReplyStatus.Completed &&
                (!IsSupported(reply.CompletedJson!) || bridge.ContainsCredential(reply.CompletedJson!)))
                reply = new(CodexReplyStatus.OutputInvalid, Usage: reply.Usage);
            if (reply.Status != CodexReplyStatus.Completed) await CloseAfterFailureAsync().ConfigureAwait(false);
            else linked.Token.ThrowIfCancellationRequested();
            cancellationToken.ThrowIfCancellationRequested();
            return reply;
        }
        catch
        {
            await CloseAfterFailureAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new(CodexReplyStatus.ConnectionFailure);
        }
        finally { bridge.Revoke(); Volatile.Write(ref active, 0); }
    }

    public ValueTask DisposeAsync() => new(close.Value);

    // Keep the original reply or caller cancellation. An explicit DisposeAsync
    // still reports a cleanup fault independently, with no raw host diagnostics.
    private async Task CloseAfterFailureAsync()
    {
        try { await DisposeAsync().ConfigureAwait(false); }
        catch (InvalidOperationException) { }
    }

    private static void Terminate(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (AggregateException) { if (!process.HasExited) process.Kill(); }
    }

    private static void Cleanup(DirectoryInfo directory)
    {
        File.Delete(Path.Combine(directory.FullName, "model.sock"));
        File.Delete(Path.Combine(directory.FullName, "codex"));
        directory.Delete();
    }

    private async Task StopAsync()
    {
        try
        {
            var cancellation = closing.CancelAsync();
            bridge.Revoke();
            try
            {
                Terminate(server);
                await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            finally
            {
                server.Dispose();
                await bridge.DisposeAsync().ConfigureAwait(false);
                try { await Task.WhenAll(discard, cancellation).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
                catch (OperationCanceledException) when (closing.IsCancellationRequested) { }
                catch (IOException) when (closing.IsCancellationRequested) { }
                catch (ObjectDisposedException) when (closing.IsCancellationRequested) { }
                Cleanup(directory);
            }
        }
        catch { throw new InvalidOperationException("CodexCleanupFailed"); }
    }

    internal static bool IsSupported(byte[] completed)
    {
        if (PlannerExchange.Validate(completed, "plannerDecision").Document is not PlannerDecisionDocument document)
            return false;
        var decision = document.Decision;
        if (decision["kind"]?.GetValue<string>() == "finish") return true;
        if (decision["kind"]?.GetValue<string>() == "wait") return decision["durationMilliseconds"] is not null;
        return decision["kind"]?.GetValue<string>() == "execute" && decision["mode"]?.GetValue<string>() == "single"
            && decision["action"] is JsonObject { Count: 3 } action && action["kind"]?.GetValue<string>() == "ui"
            && action["operation"]?.GetValue<string>() is "click" or "focus"
            && action["selector"] is JsonObject { Count: 1 } selector && selector["id"] is JsonObject { Count: 1 } id
            && id["value"] is not null;
    }

    // Strict Structured Outputs subset of planner-decision.schema.json. No external
    // references, optional fields, secrets, arbitrary tool calls or scoring rules.
    internal static JsonObject DecisionSchema()
    {
        static JsonObject Text(params string[] choices) => choices.Length == 0
            ? new() { ["type"] = "string" }
            : new() { ["type"] = "string", ["enum"] = new JsonArray(choices.Select(s => (JsonNode?)s).ToArray()) };
        static JsonObject Shape(params (string Name, JsonObject Value)[] fields) => new()
        {
            ["type"] = "object", ["additionalProperties"] = false,
            ["properties"] = new JsonObject(fields.Select(f => KeyValuePair.Create(f.Name, (JsonNode?)f.Value))),
            ["required"] = new JsonArray(fields.Select(f => (JsonNode?)f.Name).ToArray()),
        };
        var action = Shape(("kind", Text("ui")), ("selector", Shape(("id", Shape(("value", Text()))))),
            ("operation", Text("click", "focus")));
        var choices = new JsonArray(
            Shape(("kind", Text("execute")), ("mode", Text("single")), ("action", action)),
            Shape(("kind", Text("wait")), ("durationMilliseconds", new() { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 86400000 })),
            Shape(("kind", Text("finish")), ("report", Text("goalClaimed", "stuck", "cannotProceed"))));
        return Shape(("kind", Text("plannerDecision")), ("schemaVersion", new() { ["type"] = "integer", ["enum"] = new JsonArray(1) }),
            ("runId", Text()), ("decisionRequestId", Text()), ("basedOnObservationId", Text()),
            ("decision", new() { ["anyOf"] = choices }));
    }
}
