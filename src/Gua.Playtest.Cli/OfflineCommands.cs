using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Planning;
using Gua.Testing;

namespace Gua.Playtest.Cli;

/// <summary>Explicit offline composition; never creates a game, Planner, Run or adoption proof.</summary>
internal static class OfflineCommands
{
    internal delegate ValueTask<StaticValidationReport> InputValidator(string input, IEnumerable<string> roots, CancellationToken token);
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token, InputValidator? validateInput = null, Action<string>? reportBoundary = null)
    {
        var resolvedSecrets = new List<string>();
        try
        {
            token.ThrowIfCancellationRequested();
            validateInput ??= args[0] == "plan"
                ? static (input, roots, token) => ManagedValidator(roots).ValidateFileAsync(input, token)
                : static (input, roots, token) => StaticPathAuthority.Validator(roots).ValidateFileAsync(input, token);
            if (args[0] == "plan") return await PlanAsync(args, output, diagnostics, json, token, validateInput, resolvedSecrets);
            var options = Options.Parse(args[1..], args[0] == "report"
                ? ["--allow-root", "--trace", "--run", "--output", "--qa-checkpoint", "--approve-sharing", "--reviewed-for-secrets",
                    "--video-frames", "--qa-video", "--qa-output-root", "--time-summary"]
                : ["--allow-root", "--scenario", "--plan", "--environment", "--max-actions", "--max-duration-ms", "--deny-action", .. GameTimeOptions.Names]);
            var roots = options.All("--allow-root");
            if (options.Has("--time-summary"))
            {
                if (!json || roots.Length == 0 || !options.Has("--run") || options.Count != 3)
                    throw new InvalidDataException("CommandArgumentsRequired");
                var review = await DashboardIndex.ReadStoredReviewAsync(options.Required("--run"), roots, false, token, readVideo: false);
                if (review.TimeControl is null) throw new InvalidDataException("TimeEvidenceUnavailable");
                return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "RunTimeSummaryRead", 0,
                    new { review.TimeControl });
            }
            if (options.Has("--qa-video") || options.Has("--qa-output-root"))
            {
                if (!json || !options.Has("--run") || roots.Length == 0 || options.Has("--trace") ||
                    options.Has("--output") || options.Has("--video-frames") || !options.Has("--qa-video"))
                    throw new InvalidDataException("CommandArgumentsRequired");
                return await VideoSharing.ExecuteAsync(options.Required("--run"), roots, options.Required("--qa-video"),
                    options.Optional("--qa-output-root"), options.Optional("--approve-sharing"), options.Has("--reviewed-for-secrets"),
                    options.All("--qa-checkpoint"), output, diagnostics, token);
            }
            if (options.Optional("--video-frames") is { } range)
            {
                if (!json || !options.Has("--run") || roots.Length == 0 || options.Has("--trace") || options.Has("--output") ||
                    options.Has("--qa-checkpoint") || options.Has("--approve-sharing") || options.Has("--reviewed-for-secrets"))
                    throw new InvalidDataException("CommandArgumentsRequired");
                return await LocalReport.IntervalAsync(options.Required("--run"), roots, range, output, diagnostics, token);
            }
            if (options.Has("--qa-checkpoint") || options.Has("--approve-sharing") || options.Has("--reviewed-for-secrets"))
            {
                if (!json || options.Has("--trace") || options.Has("--output") || roots.Length == 0 ||
                    !options.Has("--qa-checkpoint") || !options.Has("--reviewed-for-secrets"))
                    throw new InvalidDataException("SharingApprovalRequired");
                return await CheckpointSharing.ExportAsync(options.Required("--run"), roots, options.All("--qa-checkpoint"),
                    options.Required("--approve-sharing"), output, diagnostics, token);
            }
            if (args[0] == "report" && options.Optional("--run") is { } run)
            {
                if (options.Has("--trace") || roots.Length == 0) throw new InvalidDataException("CommandArgumentsRequired");
                return await LocalReport.ExecuteAsync(run, roots, options.Optional("--output"), output, diagnostics, json, token);
            }
            _ = new AllowedPaths(roots);
            if (args[0] == "report")
            {
                var source = StaticPathAuthority.Directory(options.Required("--trace"), roots, "ReportTraceDirectoryRequired");
                if (!Directory.Exists(source)) throw new InvalidDataException("ReportTraceDirectoryRequired");
                var read = GuaOperation(() => GuaTraceReader.Read(source), "read", token, reportBoundary);
                if (read.Issues.Count != 0 || !read.Manifest.Finalized) throw new InvalidDataException("SavedTraceInvalidOrIncomplete");
                token.ThrowIfCancellationRequested();
                if (options.Optional("--output") is { } destination)
                {
                    var full = ArtifactPathAuthority.LocalPath(destination, "ReportWriteRejected");
                    var parent = StaticPathAuthority.Directory(Path.GetDirectoryName(full)!, roots, "ReportWriteRejected");
                    full = Path.Combine(parent, Path.GetFileName(full));
                    if (ArtifactPathAuthority.ContainsDirectory(source, parent))
                        throw new InvalidDataException("ReportOutputInsideSource");
                    if (File.Exists(full) || Directory.Exists(full)) throw new InvalidDataException("ReportOutputExists");
                    var written = GuaOperation(() => GuaTraceReport.WriteHtml(source, full), "write", token, reportBoundary);
                    if (!written.Succeeded) throw new InvalidDataException("ReportWriteRejected");
                }
                return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "SavedTraceRead", 0,
                    new { finalized = read.Manifest.Finalized, eventCount = read.Events.Count });
            }
            var replay = args[0] == "replay";
            if (options.Has(replay ? "--scenario" : "--plan")) throw new InvalidDataException("ExecutionArgumentsRequired");
            var inputPath = StaticPathAuthority.File(options.Required(replay ? "--plan" : "--scenario"), roots, "ExecutionInputInvalid");
            var environmentPath = StaticPathAuthority.File(options.Required("--environment"), roots, "ExecutionInputInvalid");
            var input = await StaticPathAuthority.Validator(roots).ValidateFileAsync(inputPath, token);
            var environment = await StaticPathAuthority.Validator(roots).ValidateFileAsync(environmentPath, token);
            token.ThrowIfCancellationRequested();
            if (!input.IsValid || !environment.IsValid) throw new InvalidDataException("ExecutionInputInvalid");
            if (environment.Document is not EnvironmentDocument env) throw new InvalidDataException("EnvironmentRequired");
            ScenarioDocument scenario;
            if (replay)
            {
                if (input.Document is not ReplayPlanDocument plan) throw new InvalidDataException("ReplayPlanRequired");
                scenario = JsonSerializer.Deserialize<ScenarioDocument>(input.Files.Values.Single(f => f.Sha256 == plan.Scenario.Sha256).CopyJson(), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            }
            else scenario = input.Document as ScenarioDocument ?? throw new InvalidDataException("ScenarioRequired");
            var effective = EffectiveExecution.Resolve(scenario, env,
                options.Positive("--max-actions"), options.Positive("--max-duration-ms"), options.All("--deny-action")) with
                { TimeControl = GameTimeOptions.Resolve(env, options.Optional) };
            // No guessed launch/attach, clock, authentication, fixture or local guard surrogate.
            // These hashes describe retained source bytes, not a host-certified effective Run identity.
            return await CommandOutput.WriteAsync(output, diagnostics, json, "Unavailable", "ProductionRuntimeUnavailable", 2,
                new { effective, inputHashes = input.Files.Values.Select(f => f.Sha256).ToArray(),
                    environmentSourceSha256 = environment.Files.Values.Single().Sha256,
                    runtimeVerified = false, blockers = new[] { "TrustedRuntimeInputRequired", "PublishedExternalGuardUnavailable", "HostIdentityAndCleanupUnverified" } });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteKnownFailureAsync(output, diagnostics, json, "Interrupted", "CommandInterrupted", 4, resolvedSecrets); }
        catch (Exception error)
        {
            // Only our finite diagnostic vocabulary may cross the process boundary.
            var code = error is InvalidDataException && Codes.Contains(error.Message) ? error.Message : "CommandInputRejected";
            return await CommandOutput.WriteKnownFailureAsync(output, diagnostics, json, "Invalid", code, 2, resolvedSecrets);
        }
    }

    private static readonly HashSet<string> Codes = new(StringComparer.Ordinal)
    {
        "CommandArgumentsRequired", "DuplicateOption", "ExecutionArgumentsRequired", "ExecutionInputInvalid",
        "EnvironmentRequired", "ScenarioRequired", "ReplayPlanRequired", "PositiveLimitRequired", "TimeControlInvalid", "TimeEvidenceUnavailable",
        "RunScenarioMismatch", "SavedRecordingRequired", "ManagedRootInsideRun",
        "ReportTraceDirectoryRequired", "SavedTraceInvalidOrIncomplete", "ReportOutputInsideSource", "ReportOutputExists",
        "ReportWriteRejected", "ReportRunDirectoryRequired", "ReportSizeExceeded",
        "SharingApprovalRequired", "CheckpointSharingRejected", "VideoUnavailable", "VideoRangeInvalid", "VideoSharingRejected",
        "SecretBindingInvalid", "SecretBindingNotReferenced", "SecretUnavailable", "PlanSecretCollision"
    };

    private static T GuaOperation<T>(Func<T> operation, string stage, CancellationToken token, Action<string>? boundary)
    {
        try { return operation(); }
        finally { boundary?.Invoke(stage); token.ThrowIfCancellationRequested(); }
    }
    private static StaticContractValidator ManagedValidator(IEnumerable<string> roots)
    {
        var explicitRoots = roots.ToArray();
        return new(explicitRoots,
            path => ArtifactPathAuthority.AuthorizeFile(path, explicitRoots, "ManagedPlanRequired"),
            path => ArtifactPathAuthority.AuthorizeDirectory(path, explicitRoots, "ManagedPlanRequired"));
    }

    private static async Task<int> PlanAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token, InputValidator validateInput, List<string> secrets)
    {
        if (args.Length < 2 || args[1] is not ("create" or "review" or "accept")) throw new InvalidDataException("CommandArgumentsRequired");
        var create = args[1] == "create";
        var review = args[1] == "review";
        var options = Options.Parse(args[2..], create
            ? ["--managed-root", "--allow-root", "--scenario", "--recording", "--from-run", "--timing", "--secret-env"]
            : review ? ["--managed-root", "--plan", "--trial", "--secret-env"]
            : ["--managed-root", "--plan", "--trial", "--approve", "--approve-expectations", "--secret-env"]);
        var managed = ArtifactPathAuthority.LocalStorageRoot(options.Required("--managed-root"));
        string[] command;
        string? reviewPath = null;
        PlanCommand.InputHashes inputHashes;
        IEnumerable<JsonNode> documents;
        if (create)
        {
            // PlanManager retains these bytes again and enforces its create-only publication policy.
            var roots = options.All("--allow-root");
            if (roots.Length != 1 || options.Has("--recording") == options.Has("--from-run"))
                throw new InvalidDataException("CommandArgumentsRequired");
            var scenario = ArtifactPathAuthority.AuthorizeFile(options.Required("--scenario"), roots, "ScenarioOutsideAllowedRoots");
            var source = await validateInput(scenario, roots, token);
            token.ThrowIfCancellationRequested();
            if (!source.IsValid || source.Document is not ScenarioDocument document) throw new InvalidDataException("ExecutionInputInvalid");
            ArtifactFileReference? receipt = null;
            string recording;
            if (options.Optional("--from-run") is { } input)
            {
                var run = ArtifactPathAuthority.AuthorizeDirectory(input, roots, "SavedRecordingRequired");
                var parent = managed;
                while (!Directory.Exists(parent)) parent = Path.GetDirectoryName(parent) ?? throw new InvalidDataException("ManagedPlanRequired");
                if (ArtifactPathAuthority.ContainsDirectory(run, parent)) throw new InvalidDataException("ManagedRootInsideRun");
                receipt = await DashboardIndex.ReadStoredRecordingAsync(run, document, source.Files.Values.Single().Sha256, token);
                recording = ArtifactPathAuthority.AuthorizeFile(Path.Combine(run, receipt.FileName), [run], "SavedRecordingRequired");
            }
            else recording = ArtifactPathAuthority.AuthorizeFile(options.Required("--recording"), roots, "RecordingOutsideAllowedRoots");
            var recorded = await ManagedValidator(roots).ValidateRecordingFileAsync(recording, token);
            token.ThrowIfCancellationRequested();
            if (!recorded.IsValid) throw new InvalidDataException("ExecutionInputInvalid");
            if (receipt is not null && receipt.Sha256 != recorded.Files.Values.Single().Sha256)
                throw new InvalidDataException("SavedRecordingRequired");
            documents = source.Files.Values.Concat(recorded.Files.Values).Select(f => (JsonNode)f.CopyJson());
            inputHashes = new("", source.Files.Values.Single().Sha256, recorded.Files.Values.Single().Sha256);
            command = ["plan", "create", "--managed-root", managed, "--allow-root", roots[0], "--scenario", scenario,
                "--recording", recording, "--timing", options.Required("--timing")];
        }
        else
        {
            if (!review && (!options.Has("--approve") || !options.Has("--approve-expectations"))) throw new InvalidDataException("CommandArgumentsRequired");
            var plan = ArtifactPathAuthority.AuthorizeFile(options.Required("--plan"), [managed], "ManagedPlanRequired");
            var source = await validateInput(plan, [managed], token);
            token.ThrowIfCancellationRequested();
            if (!source.IsValid || source.Document is not ReplayPlanDocument) throw new InvalidDataException("ExecutionInputInvalid");
            documents = source.Files.Values.Select(f => (JsonNode)f.CopyJson());
            inputHashes = new(source.Files.Values.Single(f => f.CopyJson()["kind"]?.GetValue<string>() == "replayPlan").Sha256, "", "");
            if (review) reviewPath = plan;
            command = review ? ["plan", "review", "--managed-root", managed, "--plan", plan]
                : ["plan", "accept", "--managed-root", managed, "--plan", plan, "--trial", options.Required("--trial"), "--approve", "--approve-expectations"];
        }
        PlanSecretBindings.Resolve(documents, options.All("--secret-env"), secrets);
        var redactor = new PersistenceRedactor(secrets, ["password", "token", "authorization", "secretValue"]);
        if (command.Append(Path.GetFullPath(managed)).Any(x => redactor.Redact(x) != x))
            return await SecretPolicyFailure(output, diagnostics, json, redactor);
        if (reviewPath is not null)
        {
            var summary = await PlanManager.OpenExisting(managed, redactor).ReviewAsync(reviewPath,
                options.Optional("--trial"), token, inputHashes.PlanSha256);
            var response = json ? CommandOutput.Serialize("CommandSucceeded", "PlanReviewed", summary) : Describe(summary);
            if (redactor.Redact(response + output.NewLine) != response + output.NewLine || json && !CommandOutput.SafeJson(response, redactor))
                return await SecretPolicyFailure(output, diagnostics, json, redactor);
            await output.WriteLineAsync(response);
            return 0;
        }
        bool ReplyAllowed(string reply)
        {
            if (redactor.Redact(reply) != reply) return false;
            using var parsed = JsonDocument.Parse(reply);
            var status = parsed.RootElement.GetProperty("status").GetString()!;
            var code = parsed.RootElement.TryGetProperty("code", out var value) ? value.GetString()! : create ? "PlanCandidateCreated" : "PlanAccepted";
            var document = CommandOutput.Serialize(status, code, parsed.RootElement);
            var text = (create && status == "Candidate" ? parsed.RootElement.GetProperty("plan").GetString() + output.NewLine : "") + $"{status}: {code}";
            var rendered = (json ? document : text) + output.NewLine;
            return redactor.Redact(rendered) == rendered && redactor.Redact(code + diagnostics.NewLine) == code + diagnostics.NewLine &&
                (!parsed.RootElement.TryGetProperty("plan", out var path) || redactor.Redact(path.GetString()!) == path.GetString());
        }
        using var buffer = new StringWriter(CultureInfo.InvariantCulture);
        var exit = await PlanCommand.ExecuteAsync(command, buffer, redactor, token, inputHashes, ReplyAllowed);
        if (string.IsNullOrWhiteSpace(buffer.ToString())) return await SecretPolicyFailure(output, diagnostics, json, redactor);
        using var result = JsonDocument.Parse(buffer.ToString());
        if (result.RootElement.ValueKind != JsonValueKind.Object || !result.RootElement.TryGetProperty("status", out _))
            return await SecretPolicyFailure(output, diagnostics, json, redactor);
        if (result.RootElement.TryGetProperty("code", out var rejected) && rejected.GetString() == "PlanSecretCollision")
            return await SecretPolicyFailure(output, diagnostics, json, redactor);
        if (!ReplyAllowed(buffer.ToString())) return await SecretPolicyFailure(output, diagnostics, json, redactor);
        var status = result.RootElement.GetProperty("status").GetString()!;
        var code = result.RootElement.TryGetProperty("code", out var c) ? c.GetString()! : create ? "PlanCandidateCreated" : "PlanAccepted";
        if (!json && exit == 0 && create) await output.WriteLineAsync(result.RootElement.GetProperty("plan").GetString());
        return await CommandOutput.WriteAsync(output, diagnostics, json, status, code, exit, result.RootElement.Clone());
    }

    private static string Describe(PlanReview summary)
    {
        var lines = new List<string>
        {
            $"Plan {summary.PlanSha256} ({(summary.Accepted ? "accepted" : "candidate")})",
            $"Scenario {summary.ScenarioSha256}",
            $"Recording {summary.RecordingSha256}",
            $"{summary.StepCount} steps, {summary.Timing}, {summary.Completion}",
            $"Setup {summary.HasSetup}, Goal success {summary.HasSuccess}, failure {summary.HasFailure}, Scenario checkpoints {summary.ScenarioCheckpointCount}",
            $"Plan initial {summary.HasInitial}, Plan checkpoints {summary.Checkpoints.Count}"
        };
        foreach (var point in summary.Checkpoints)
            lines.Add($"  Before step {point.BeforeStep}, timeout {point.TimeoutMilliseconds} ms");
        if (summary.Accepted) lines.Add($"Accepted trial {summary.AcceptedTrialId}, Run {summary.AcceptedRunId}");
        if (summary.Trial is { } trial)
        {
            lines.Add($"Verified trial {trial.TrialId}, Run {trial.RunId}, Environment {trial.EnvironmentSha256}");
            lines.Add($"Completed {trial.Progress.CompletedSteps} steps and {trial.Progress.CompletedCheckpoints} checkpoints, Goal verified {trial.Progress.GoalVerified}");
            if (summary.ReadyForApproval) lines.Add("Ready for explicit approval");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static async Task<int> SecretPolicyFailure(TextWriter output, TextWriter diagnostics, bool json, PersistenceRedactor redactor)
    {
        var code = redactor.Redact("PlanSecretCollision");
        var document = CommandOutput.PolicyFailureDocument(redactor);
        await output.WriteAsync(json ? document : code);
        if (code.Length != 0) await diagnostics.WriteAsync(code);
        return 2;
    }

    private sealed class Options
    {
        private readonly Dictionary<string, List<string>> values = new(StringComparer.Ordinal);
        internal int Count => values.Count;
        internal bool Has(string key) => values.ContainsKey(key);
        internal string[] All(string key) => values.TryGetValue(key, out var list) ? list.ToArray() : [];
        internal string? Optional(string key) => values.TryGetValue(key, out var list) ? list.Single() : null;
        internal string Required(string key) => Optional(key) ?? throw new InvalidDataException("CommandArgumentsRequired");
        internal long? Positive(string key)
        {
            if (Optional(key) is not { } value) return null;
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw new InvalidDataException("PositiveLimitRequired");
            return number;
        }
        internal static Options Parse(string[] args, string[] allowed)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                var key = args[i];
                if (!allowed.Contains(key, StringComparer.Ordinal)) throw new InvalidDataException("CommandArgumentsRequired");
                var flag = key is "--approve" or "--approve-expectations" or "--reviewed-for-secrets" or "--time-summary";
                var value = flag ? "true" : ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal)
                    ? args[i] : throw new InvalidDataException("CommandArgumentsRequired");
                if (!options.values.TryGetValue(key, out var list)) options.values[key] = list = [];
                if (list.Count != 0 && key is not ("--allow-root" or "--deny-action" or "--secret-env" or "--qa-checkpoint")) throw new InvalidDataException("DuplicateOption");
                list.Add(value);
            }
            return options;
        }
    }
}
