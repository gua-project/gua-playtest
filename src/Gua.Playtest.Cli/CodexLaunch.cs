using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Gua.Playtest.Planners.Codex;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

// Host options only. A scenario, profile or child environment cannot grant consent.
internal sealed class CodexLaunch
{
    internal static readonly string[] Options = ["--codex-executable", "--codex-model", "--allow-external-api", "--accept-charges"];
    private readonly object gate = new();
    private Task<CodexAppServer>? opening;
    private bool closed;
    private readonly string executable;
    internal string Model { get; }
    private CodexLaunch(string executable, string model) => (this.executable, Model) = (executable, model);

    internal static CodexLaunch? Parse(Dictionary<string, List<string>> options)
    {
        if (options.GetValueOrDefault("--provider") is not ["codex"])
        {
            if (Options.Any(options.ContainsKey)) throw new InvalidDataException("RuntimeArgumentsInvalid");
            return null;
        }
        if (new[] { "--network-profile", "--share-video", "--live-key-source", PlayerVideoRecorder.Option,
            ApprovedUiSetup.AttachOption, ApprovedUiSetup.LaunchOption }.Any(options.ContainsKey))
            throw new InvalidDataException("RuntimeArgumentsInvalid");
        if (options.GetValueOrDefault("--codex-executable") is not [var binary])
            throw new InvalidDataException("CodexRuntimeUnavailable");
        if (options.GetValueOrDefault("--allow-external-api") is not ["yes"] ||
            options.GetValueOrDefault("--accept-charges") is not ["yes"])
            throw new InvalidDataException("CodexConsentRequired");
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new InvalidDataException("CodexRuntimeUnavailable");
        if (!Path.IsPathFullyQualified(binary) || !File.Exists(binary))
            throw new InvalidDataException("CodexRuntimeUnavailable");
        if (options.GetValueOrDefault("--codex-model") is not [var name] ||
            !Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,99}\z"))
            throw new InvalidDataException("CodexModelInvalid");
        return new(binary, name);
    }

    internal static string Credential(string[] args, string scenario, string environment)
    {
        var key = Environment.GetEnvironmentVariable(CodexAppServer.CredentialVariable);
        if (key is null || key.Length is < 19 or > 4096 || !key.StartsWith("sk-", StringComparison.Ordinal) ||
            !key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new InvalidDataException("CodexCredentialUnavailable");
        if (args.Append(scenario).Append(environment).Any(value => value.Contains(key, StringComparison.Ordinal)))
            throw new InvalidDataException("CodexPrivateInput");
        return key;
    }

    internal async Task<CodexAppServer> PrepareAsync(string runId, PersistenceRedactor redactor,
        TimeSpan turn, GuaRunArtifacts trace, CancellationToken token)
    {
        trace.Record(new(PreparationStage.Planner, PreparationCode.Started));
        try
        {
            Task<CodexAppServer> pending;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (closed || opening is not null) throw new InvalidOperationException();
                pending = opening = Task.Run(async () =>
                {
                    // Retain the nonblocking, regular-file-only descriptor through staging.
                    using var image = FileIdentity.OpenRegular(executable).Stream;
                    var path = $"/proc/self/fd/{image.SafeFileHandle.DangerousGetHandle()}";
                    return await CodexAppServer.OpenAsync(runId, path, Model, new(1048576, 512, turn),
                        redactor.Redact, allowExternalApi: true, acceptCharges: true, token);
                }, token);
            }
            var server = await pending;
            token.ThrowIfCancellationRequested();
            trace.RecordCodexReady(CodexAppServer.Version);
            return server;
        }
        catch (Exception)
        {
            token.ThrowIfCancellationRequested();
            trace.Record(new(PreparationStage.Planner, PreparationCode.PlannerUnavailable));
            throw new PreparationException(PreparationStage.Planner, PreparationCode.PlannerUnavailable);
        }
    }

    internal ValueTask<bool> ReleaseAsync(CancellationToken token)
    {
        Task<CodexAppServer>? pending;
        lock (gate)
        {
            closed = true;
            pending = opening;
        }
        // A late acquisition must still release its process after the cleanup deadline.
        return pending is null ? ValueTask.FromResult(true) : new(CloseAsync(pending).WaitAsync(token));
    }

    private static async Task<bool> CloseAsync(Task<CodexAppServer> pending)
    {
        CodexAppServer server;
        try { server = await pending; }
        catch { return true; } // OpenAsync owns rollback until it returns a server.
        await server.DisposeAsync();
        return true;
    }
}
