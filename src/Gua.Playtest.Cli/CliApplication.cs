using System.Text;
using System.Text.Json;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

public static class CliApplication
{
    public const int MaxDocumentBytes = 1024 * 1024;
    /// <summary>Result boundary for a trusted execution composition. Does not execute or certify a Run.</summary>
    public static Task<int> WriteRunResultAsync(RunOutcome outcome, PersistenceResult persistence,
        TextWriter output, TextWriter diagnostics, bool json)
        => CommandOutput.WriteAsync(output, diagnostics, json, outcome.Primary.Status.ToString(), outcome.Primary.Cause.Reason.ToString(),
            persistence.ExitCode(outcome), new
            {
                phase = outcome.Primary.Cause.Phase.ToString(), origin = outcome.Primary.Cause.Origin.ToString(),
                postProcessingComplete = outcome.PostProcessingComplete && persistence.Saved && !persistence.PostProcessingIncomplete,
                postProcessing = outcome.PostProcessing.Select(x => x.Reason.ToString()).ToArray(),
                persistence = persistence.Failure.ToString()
            });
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
            var help = "gua-playtest validate --allow-root <existing-directory> <json-or-yaml-file>\ngua-playtest validate --gua-schema <packaged-schema-name> <json-file>\ngua-playtest doctor --native\ngua-playtest plan create|accept (see docs/cli.md)\ngua-playtest report --allow-root <root> --trace <saved-trace-directory> [--output <new-html>]\ngua-playtest explore --allow-root <root> --scenario <file> --environment <file>\ngua-playtest replay --allow-root <root> --plan <file> --environment <file>\ngua-playtest dashboard --registry <file> --artifact-root <root> --allow-root <root> --port <1024..65535>\nUse --json for one final JSON document. Execution requires an approved runtime composition.";
            help += "\ngua-playtest runtime-network store-key|observe --profile <local-json>";
            help += "\ngua-playtest device add|update <name> --ios (macOS interactive terminal)";
            help += "\ngua-playtest observe-run --device <name> --scenario <file>";
            help += "\ngua-playtest deploy-ios --device <CoreDevice-UUID|name> --app <absolute.app> --bundle <bundle-id> (macOS, install and launch only)";
            help += "\ngua-playtest pipeline --config <absolute-local-json> [--upload]";
            help += "\ngua-playtest cloud-flush --config <absolute-cloud-policy> [--watch]";
            help += "\ngua-playtest build --config <local-json>";
            help += "\ngua-playtest source-prepare --repository <github-https-url.git> --trusted-ref <full-ref> --sha <commit> --root <private-directory> --checkout <name>";
            help += "\ngua-playtest profile add <name> --pipeline <absolute-local-json> --origin <https-origin> --project <id> --device <id> [--github-source]";
            help += "\ngua-playtest headless [--connect --origin <https-origin> --project <id> --profiles <json> --state <private-directory>]";
            help += "\ngua-playtest cloud-auth forget --origin <https-origin> --project <id> (Windows)";
            help += "\ngua-playtest observe-run --scenario <file> --environment <file> --executable <game.exe> --executable-sha256 <hash> --working-directory <dir> --output-root <private-dir> --allow-root <root> (Windows, observation-only; see docs/observation-runtime.md)";
            help += "\ngua-playtest click-run (same launch options as observe-run) --target-id <explicit-ui-id> (one guarded UI click; see docs/single-ui-runtime.md)";
            help += "\ngua-playtest input-run (same launch options) --press-action <button-id> ... or --press-key <code> ... (see docs/gua-bridge.md)";
            help += "\nApproved fixture load on action commands requires --setup-click <fixture-id>=<ui-id> for launch or --attach-setup-click <fixture-id>=<ui-id> for authenticated attach.";
            help += "\ngua-playtest fixed-click-run (Windows Player launch options) --target-id <id> ... (ordered guarded clicks; see docs/guild-herb.md)";
            help += "\ngua-playtest scripted-explore-run (explicit Windows launch options) --target-id <ui-id> (Player-only scripted Planner/Explore; see docs/scripted-explore-runtime.md)";
            help += "\ngua-playtest plan create --managed-root <private-root> --allow-root <root> --scenario <file> (--from-run <directory> | --recording <file>) --timing <conditionSynchronized|recorded>";
            help += "\ngua-playtest plan accept --managed-root <private-root> --plan <managed-plan.json> --trial <id> --approve --approve-expectations";
            help += "\ngua-playtest replay-run --managed-root <private-root> --plan <managed-plan.json> --environment <file> (conditionSynchronized UI, explicit runtime, --allow-candidate before adoption, also replay with runtime options, see docs/replay-runtime.md)";
            help += "\nobserve-run, click-run, input-run and replay-run accept --network-profile <local-json> for authenticated Windows/macOS LAN attach in place of executable/working-directory options.";
            await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { status = "CommandSucceeded", code = "HelpShown", help }) : help);
            return 0;
        }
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
            await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { status = "CommandSucceeded", code = "VersionShown", version = "0.1.0-dev", guaVersion = PackageCompatibility.PackageVersion }) : $"0.1.0-dev (Gua packages {PackageCompatibility.PackageVersion})");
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
        if (args.FirstOrDefault() == "scripted-explore-run")
            return await ObservationRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, scriptedExplore: true, admission: admission, includeTimingDiagnostics: includeTimingDiagnostics, attemptRunId: attemptRunId);
        if (args.FirstOrDefault() == "replay-run")
            return await ReplayRunCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, admission, includeTimingDiagnostics, attemptRunId: attemptRunId);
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
        else if (args is ["validate", "--allow-root", var root, var contractFile])
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var authorized = StaticPathAuthority.File(contractFile, [root], "InvalidAllowedRoots");
                result = await new ValidationRunner(new ContractValidatorAdapter(StaticPathAuthority.Validator([root]))).ValidateAsync(authorized, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { result = new(ValidationStatus.Interrupted, "validation-interrupted"); }
            catch (Exception)
            { result = new(ValidationStatus.Invalid, "InvalidAllowedRoots"); }
        }
        else if (args is ["validate", "--gua-schema", var schema, var file])
        {
            try
            {
                // Read at most the limit + 1, including files that grow while being read.
                await using var stream = File.OpenRead(StaticPathAuthority.ExplicitLocalFile(file));
                var bytes = new byte[MaxDocumentBytes + 1];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
                    if (read == 0) break;
                    count += read;
                }
                result = count > MaxDocumentBytes
                    ? new(ValidationStatus.Invalid, "document-too-large")
                    : await new ValidationRunner(new PackagedSchemaValidator(schema)).ValidateAsync(
                        new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF'), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { result = new(ValidationStatus.Interrupted, "validation-interrupted"); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { result = new(ValidationStatus.Invalid, "document-unreadable"); }
        }
        else result = new(ValidationStatus.Unavailable, args.FirstOrDefault() == "validate" ? "explicit-validation-arguments-required" : "unsupported-command");
        if (result.Pointer is { } pointer)
        {
            var message = result.Code switch
            {
                "DisplayNameInvalid" => "Use 1 to 128 characters on one line, with non-whitespace text and no control characters.",
                "DescriptionInvalid" => "Use 1 to 4096 characters with non-whitespace text. Only LF line breaks are allowed.",
                "CheckpointArrayRequired" => "Provide an array of checkpoints or omit the field.",
                "CheckpointObjectRequired" => "Each checkpoint must be an object.",
                "CheckpointLimitExceeded" => "Specify at most 100 checkpoints.",
                "CheckpointIdInvalid" => "Use 1 to 128 ASCII letters, digits, dots, hyphens or underscores. Start with a letter or digit.",
                "DuplicateCheckpointId" => "Use a unique checkpoint ID within the Scenario.",
                "CheckpointBooleanRequired" => "Use true or false, without quotes.",
                "CheckpointFieldUnknown" => "Use only id, name, description, condition, exposeToPlanner and useForStagnation.",
                "UnicodeInvalid" => "Use valid Unicode text.",
                "TypeMismatch" => "Match the checkpoint operator and expected value to the declared read type.",
                "IntegerRange" => "Use an exact integer in the allowed range.",
                "SelectorDistanceInvalid" => "Use a finite, nonnegative maximum distance in the object selector.",
                "RegexInvalid" => "Use a valid regular expression.",
                _ => "Use a valid checkpoint condition with the same syntax as goal.success."
            };
            if (!json) await diagnostics.WriteLineAsync($"{pointer} {message}");
            return await CommandOutput.WriteAsync(output, diagnostics, json, result.Status.ToString(), result.Code,
                result.ExitCode, new { pointer, message });
        }
        return await CommandOutput.WriteAsync(output, diagnostics, json, result.Status.ToString(), result.Code,
            result.Status == ValidationStatus.Interrupted ? 4 : result.ExitCode);
    }
}
