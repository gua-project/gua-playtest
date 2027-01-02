using System.Reflection;
using System.Text.Json;
using Gua.Playtest.Core;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

public static class CliApplication
{
    public const int MaxDocumentBytes = 1024 * 1024;
    internal static string Version => typeof(CliApplication).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
    /// <summary>Result boundary for a trusted execution composition. Does not execute or certify a Run.</summary>
    public static Task<int> WriteRunResultAsync(RunOutcome outcome, PersistenceResult persistence,
        TextWriter output, TextWriter diagnostics, bool json)
    {
        var post = RunPostProcessing.Describe(outcome, persistence);
        return CommandOutput.WriteAsync(output, diagnostics, json, outcome.Primary.Status.ToString(), outcome.Primary.Cause.Reason.ToString(),
            persistence.ExitCode(outcome), new
            {
                phase = outcome.Primary.Cause.Phase.ToString(), origin = outcome.Primary.Cause.Origin.ToString(),
                postProcessingComplete = post.Complete, postProcessing = post.Reasons, persistence = post.Persistence
            }, postProcessing: post);
    }
    public static async Task<int> ExecuteAsync(string[] args, TextWriter output, CancellationToken cancellationToken = default)
        => await ExecuteAsync(args, output, TextWriter.Null, cancellationToken);

    public static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, CancellationToken cancellationToken = default)
        => await ExecuteCoreAsync(args, output, diagnostics, null, cancellationToken);

    /// <summary>Runtime-only composition entrypoint. Admission is synchronous trusted local
    /// bookkeeping after fixed input/Run identity, before Gua artifact acquisition or launch.
    /// No CLI switch or remote authorization is introduced.</summary>
    public static Task<int> ExecuteWithRunAdmissionAsync(string[] args, TextWriter output, TextWriter diagnostics,
        Func<RunStartIdentity, CancellationToken, bool> admission, CancellationToken cancellationToken = default,
        bool includeTimingDiagnostics = true)
    {
        ArgumentNullException.ThrowIfNull(admission);
        return ExecuteCoreAsync(args, output, diagnostics, admission, cancellationToken, includeTimingDiagnostics);
    }

    internal static Task<int> ExecuteForAttemptAsync(string[] args, string runId, CancellationToken token)
        => ExecuteCoreAsync(args, TextWriter.Null, TextWriter.Null, null, token, attemptRunId: runId);

    private static async Task<int> DeployIosAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token)
    {
        string code;
        var exit = 2;
        if (args is not ["deploy-ios", "--device", var id, "--app", var app, "--bundle", var bundle] ||
            (!Guid.TryParseExact(id, "D", out var device) && !IosDeviceRegistry.ValidName(id)))
            code = "InvalidIosDeployment";
        else if (!OperatingSystem.IsMacOS()) code = "MacXcodeRequired";
        else
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                var deployment = Guid.TryParseExact(id, "D", out device)
                    ? new Runner.Preparation.IosDeviceDeployment(device, app, bundle)
                    : IosProductInstaller.Create(IosDeviceRegistry.Local.Load(id).Profile.Runtime, app, bundle);
                await deployment.DeployAsync(timeout.Token);
                return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "DeviceAppLaunched", 0);
            }
            catch (OperationCanceledException) { code = token.IsCancellationRequested ? "Cancelled" : "DeploymentTimeout"; exit = token.IsCancellationRequested ? 4 : 2; }
            catch (Runner.Preparation.PreparationException exception) { code = exception.Code.ToString(); }
            catch (ArgumentException) { code = "InvalidIosDeployment"; }
            catch (InvalidDataException e) when (e.Message == "DeviceNotRegistered") { code = e.Message; }
            catch (Exception e) when (e is InvalidDataException or JsonException) { code = "InvalidDeviceSettings"; }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { code = "DeviceDeploymentFailed"; }
        }
        return await CommandOutput.WriteAsync(output, diagnostics, json, exit == 4 ? "Cancelled" : "Invalid", code, exit);
    }

    static async Task<int> ExecuteCoreAsync(string[] args, TextWriter output, TextWriter diagnostics,
        Func<RunStartIdentity, CancellationToken, bool>? admission, CancellationToken cancellationToken, bool includeTimingDiagnostics = true,
        string? attemptRunId = null)
    {
        var json = args.Contains("--json", StringComparer.Ordinal);
        if (args.Count(x => x == "--json") > 1) return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "DuplicateJsonOption", 2);
        args = args.Where(x => x != "--json").ToArray();
        // Preserve the offline validation path when no explicit runtime was supplied.
        if (args.FirstOrDefault() == "replay" && args.Any(arg => arg is "--executable" or "--network-profile"))
            args[0] = "replay-run";
        if (admission is not null && args.FirstOrDefault() is not ("observe-run" or "input-run" or "click-run" or "fixed-click-run" or "scripted-explore-run" or "replay-run"))
            return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "RuntimeCommandRequired", 2);
        if (args is ["--help"] or [])
        {
            var help = "gua-playtest validate [--diagnostics] --allow-root <existing-directory> <json-or-yaml-file>\ngua-playtest validate --gua-schema <packaged-schema-name> <json-file>\ngua-playtest doctor --native\ngua-playtest plan create|review|accept (see docs/cli.md)\ngua-playtest report --allow-root <root> (--trace <saved-trace-directory> | --run <saved-run-directory>) [--output <new-html>]\ngua-playtest explore --allow-root <root> --scenario <file> --environment <file>\ngua-playtest replay --allow-root <root> --plan <file> --environment <file>\ngua-playtest dashboard --registry <file> --artifact-root <root> --allow-root <root> --port <1024..65535> [--max-file-bytes <256..16777216>]\nUse --json for one final JSON document. Execution requires an approved runtime composition.";
            help += "\ngua-playtest report --run <saved-run-directory> --allow-root <root> --json --qa-checkpoint <id> --approve-sharing <run-id> --reviewed-for-secrets";
            help += "\ngua-playtest report --run <saved-run-directory> --allow-root <root> --json --video-frames <first..last|all>";
            help += "\ngua-playtest report --run <saved-run-directory> --allow-root <root> --json --time-summary";
            help += "\ngua-playtest report --run <saved-run-directory> --allow-root <root> --json --qa-video preview|<approved-sha256> [--qa-output-root <private-dir> --approve-sharing <run-id> --reviewed-for-secrets]";
            help += "\ngua-playtest explain <diagnostic-code>";
            help += "\ngua-playtest format (--check | --write) --allow-root <root> <scenario-or-environment>";
            help += "\ngua-playtest validate --watch [--jsonl] --allow-root <root> (<file> | --project <playtest.json>) (offline; replace all diagnostics per snapshot; --json is single-shot only)";
            help += "\ngua-playtest schema export --output <local-directory>";
            help += "\ngua-playtest init [--output <local-directory>] [--editor] [--ai] [--agent codex]";
            help += "\ngua-playtest validate [--diagnostics] --allow-root <existing-directory> --project <playtest.json>";
            help += "\ngua-playtest validate --allow-root <root> --catalog <catalog.json> (--build-id <id> | --environment <file>) (<file> | --project <playtest.json>)";
            help += "\ngua-playtest lint --allow-root <root> [--environment <file>] [--suppress <rule>]... [--fail-on-warning] [--fix] <scenario> (read-only preview by default)";
            help += "\ngua-playtest inspect --network-profile <local-json> --export <new-catalog.json> (Player, read-only)";
            help += "\ngua-playtest inspect --catalog <catalog.json> (offline)";
            help += "\ngua-playtest runtime-network store-key|observe --profile <local-json>";
            help += "\ngua-playtest device add|update <name> --ios (macOS interactive terminal)";
            help += "\ngua-playtest observe-run --device <name> --scenario <file>";
            help += "\ngua-playtest deploy-ios --device <CoreDevice-UUID|name> --app <absolute.app> --bundle <bundle-id> (macOS, install and launch only)";
            help += "\ngua-playtest pipeline --config <absolute-local-json> [--upload]";
            help += "\ngua-playtest cloud-flush --config <absolute-cloud-policy> [--watch]";
            help += "\ngua-playtest build --config <local-json>";
            help += "\ngua-playtest source-prepare --repository <github-https-url.git> --trusted-ref <full-ref> --sha <commit> --root <private-directory> --checkout <name>";
            help += "\ngua-playtest profile add <name> --pipeline <absolute-local-json> --origin <https-origin> --project <id> --device <id> [--organization-id <id>] [--github-source]";
            help += "\ngua-playtest headless [--connect --origin <https-origin> --project <id> --profiles <json> --state <private-directory>]";
            help += "\ngua-playtest cloud-auth forget --origin <https-origin> --project <id> (Windows)";
            help += "\ngua-playtest observe-run --scenario <file> --environment <file> --executable <game.exe> --executable-sha256 <hash> --working-directory <dir> --output-root <private-dir> --allow-root <root> (Windows, observation-only; see docs/observation-runtime.md)";
            help += "\ngua-playtest click-run (same launch options as observe-run) --target-id <explicit-ui-id> (one guarded UI click; see docs/single-ui-runtime.md)";
            help += "\ngua-playtest input-run (same launch options) --press-action <button-id> ... or --press-key <code> ... or --hold-action <button-id> (Step-based only)";
            help += "\nLocal Run time policy (or Environment.timeControl) --time-mode real-time | step-based --step-ticks <N> | slow-motion --time-scale <ratio>";
            help += "\nControlled modes require --time-scope gameLogic[,timers,physics]. Windows Player auto-pairs a local_playtest_v1 development/QA host. Optional --time-control-port <port> selects an explicit listener (see docs/game-time.md).";
            help += "\nApproved fixture load on action commands requires --setup-click <fixture-id>=<ui-id> for launch or --attach-setup-click <fixture-id>=<ui-id> for authenticated attach.";
            help += "\ngua-playtest fixed-click-run (Windows Player launch options) --target-id <id> ... (ordered guarded clicks; see docs/guild-herb.md)";
            help += "\ngua-playtest scripted-explore-run (explicit Windows launch options) --target-id <ui-id> (Player-only scripted Planner/Explore; see docs/scripted-explore-runtime.md)";
            help += "\nOptional local Player capture on Windows launch: --record-video <absolute-ffmpeg.exe> --allow-root <ffmpeg-directory> (requires adjacent ffprobe.exe; no upload)";
            help += "\ngua-playtest explore --planner-script <json> [--explore-policy <json>] [--target-id <id>] [--allow-button <id>] [--allow-key <key>] (explicit Windows launch options, see docs/planner-exploration.md)";
            help += "\ngua-playtest explore-run --provider scripted|gpt-live-1.2 (explicit Windows launch options) --target-id <ui-id> (Live requires --share-video player --live-key-source stdin; see docs/live-planner.md)";
            help += "\ngua-playtest explore-run --provider codex (Linux x64 Player launch) --target-id <ui-id> --codex-executable <absolute-path> --codex-model <model> --allow-external-api yes --accept-charges yes (see docs/codex-protocol.md)";
            help += "\ngua-playtest plan create --managed-root <private-root> --allow-root <root> --scenario <file> (--from-run <directory> | --recording <file>) --timing <conditionSynchronized|recorded>";
            help += "\ngua-playtest plan review --managed-root <private-root> --plan <managed-plan.json> [--trial <id>] (read-only)";
            help += "\ngua-playtest plan accept --managed-root <private-root> --plan <managed-plan.json> --trial <id> --approve --approve-expectations";
            help += "\nFor sensitive set_value, repeat --secret-env <secret-key>=<variable-name> on plan commands and direct Windows Replay launch.";
            help += "\ngua-playtest replay-run --managed-root <private-root> --plan <managed-plan.json> --environment <file> (conditionSynchronized UI, explicit runtime, --allow-candidate before adoption, also replay with runtime options, see docs/replay-runtime.md)";
            help += "\nControlled LAN observe-run, input-run and explore --planner-script require --network-profile <player.json> --network-control-profile <control.json> on a network_playtest_v1 host. See docs/game-time.en.md.";
            help += "\nDirect explore and replay restrictions: [--max-actions <positive>] [--max-duration-ms <positive>] [--deny-action <id>]...";
            help += "\nobserve-run, click-run, input-run and replay-run accept --network-profile <local-json> for authenticated Windows/macOS LAN attach in place of executable/working-directory options.";
            await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { status = "CommandSucceeded", code = "HelpShown", help }) : help);
            return 0;
        }
        if (args.FirstOrDefault() == "format")
            return await FormatCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "validate" && args.Any(a => a is "--watch" or "--jsonl"))
            return await WatchCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() is "validate" or "explain" or "lint")
            return await ValidationCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "inspect")
            return await InspectCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() is "schema" or "init")
            return await SchemaCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "runtime-network")
            return await RuntimeNetworkCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "device")
            return await IosDeviceCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "deploy-ios")
            return await DeployIosAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "cloud-flush")
            return await CloudOutbox.CommandAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "pipeline")
            return await PipelineCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "build")
            return await BuildCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "source-prepare")
            return await GitSourceCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "profile")
            return await ProfileCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "headless")
            return await HeadlessRunner.CommandAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() == "cloud-auth")
            return await CloudCredentialCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args is ["--version"])
        {
            await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { status = "CommandSucceeded", code = "VersionShown", version = Version, guaVersion = PackageCompatibility.PackageVersion }) : $"{Version} (Gua packages {PackageCompatibility.PackageVersion})");
            return 0;
        }
        if (args.FirstOrDefault() == "dashboard")
            return await DashboardCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        if (args.FirstOrDefault() is "observe-run" or "input-run")
            return await ObservationRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, admission: admission, includeTimingDiagnostics: includeTimingDiagnostics, attemptRunId: attemptRunId);
        if (args.FirstOrDefault() == "fixed-click-run")
            return await ObservationRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, admission: admission, includeTimingDiagnostics: includeTimingDiagnostics, sequence: true, attemptRunId: attemptRunId);
        if (args.FirstOrDefault() == "click-run")
            return await ObservationRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, singleClick: true, admission: admission, includeTimingDiagnostics: includeTimingDiagnostics, attemptRunId: attemptRunId);
        if (args.FirstOrDefault() == "scripted-explore-run" ||
            args.FirstOrDefault() == "explore" && args.Where((_, i) => i % 2 == 1).Contains(ScriptedExploreOptions.ScriptOption, StringComparer.Ordinal))
            return await ObservationRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, scriptedExplore: true, admission: admission, includeTimingDiagnostics: includeTimingDiagnostics, attemptRunId: attemptRunId);
        if (args.FirstOrDefault() == "explore-run" && admission is null && attemptRunId is null)
            return await ObservationRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, scriptedExplore: true);
        if (args.FirstOrDefault() == "replay-run")
            return await ReplayRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, admission, includeTimingDiagnostics,
                attemptRunId: attemptRunId, directCommand: attemptRunId is null && admission is null);
        if (args.FirstOrDefault() is "plan" or "report" or "explore" or "replay")
            return await OfflineCommands.ExecuteAsync(args, output, diagnostics, json, cancellationToken);
        ValidationResult result;
        if (args is ["doctor", "--native"])
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                PackageCompatibility.CheckNative();
                result = new(ValidationStatus.Valid, "native-package-compatible");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { result = new(ValidationStatus.Interrupted, "doctor-interrupted"); }
            catch (Exception) { result = new(ValidationStatus.Unavailable, "native-package-unavailable-or-incompatible"); }
        }
        else result = new(ValidationStatus.Unavailable, "unsupported-command");
        return await CommandOutput.WriteAsync(output, diagnostics, json, result.Status.ToString(), result.Code,
            result.Status == ValidationStatus.Interrupted ? 4 : result.ExitCode);
    }
}
