using System.Text;
using Gua.Playtest.Analysis;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner;

namespace Gua.Playtest.Cli;

internal static class ValidationCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken cancellationToken, ValidationInputs? inputs = null)
    {
        if (args[0] == "explain")
        {
            if (args is not [_, var code] || (DiagnosticHelp.Explain(code) ?? AnalysisRules.Explain(code)) is not { } help)
                return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "UnknownDiagnosticCode", 2);
            if (json)
                return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "DiagnosticExplained",
                    0, new { version = 1, code, help.Message, help.Example });
            await output.WriteLineAsync($"{code} — {help.Message}\nExample: {help.Example}");
            return 0;
        }

        var detailed = args.Contains("--diagnostics", StringComparer.Ordinal);
        if (detailed)
        {
            if (args.Count(a => a == "--diagnostics") > 1)
                return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "DuplicateDiagnosticsOption", 2);
            args = args.Where(a => a != "--diagnostics").ToArray();
        }

        if (args[0] == "lint" || args.Contains("--catalog", StringComparer.Ordinal))
            return await AnalysisCommand.ExecuteAsync(args, output, diagnostics, json, cancellationToken, inputs);
        if (args is ["validate", "--allow-root", var allowed, "--project", var project])
            return await ValidateProjectAsync(project, inputs ?? new(allowed), output, diagnostics, json, detailed, cancellationToken);
        ValidationDiagnostics? details = null;
        ValidationResult result;
        if (args is ["validate", "--allow-root", var root, var contractFile])
            (result, details) = await ValidateFileAsync(contractFile, inputs ?? new(root), detailed || !json, cancellationToken);
        else if (args is ["validate", "--gua-schema", var schema, var file])
        {
            try
            {
                // Read at most the limit + 1, including files that grow while being read.
                await using var stream = File.OpenRead(StaticPathAuthority.ExplicitLocalFile(file));
                var bytes = new byte[CliApplication.MaxDocumentBytes + 1];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
                    if (read == 0) break;
                    count += read;
                }
                result = count > CliApplication.MaxDocumentBytes
                    ? new(ValidationStatus.Invalid, "document-too-large")
                    : await new ValidationRunner(new PackagedSchemaValidator(schema)).ValidateAsync(
                        new UTF8Encoding(false, true).GetString(bytes, 0, count).TrimStart('\uFEFF'), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            { result = new(ValidationStatus.Interrupted, "validation-interrupted"); }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { result = new(ValidationStatus.Invalid, "document-unreadable"); }
        }
        else result = new(ValidationStatus.Unavailable, "explicit-validation-arguments-required");

        if (result.Status == ValidationStatus.Interrupted) details = null;
        // Preserve the existing two-field JSON response for localized errors.
        // Only the explicit diagnostics mode selects the versioned envelope.
        if (json && !detailed && result.Pointer is { } pointer)
        {
            var message = result.Code switch
            {
                "TypeMismatch" => "Match the checkpoint operator and expected value to the declared read type.",
                "IntegerRange" => "Use an exact integer in the allowed range.",
                "RegexInvalid" => "Use a valid regular expression.",
                "DisplayNameInvalid" or "DescriptionInvalid" or "CheckpointArrayRequired" or "CheckpointObjectRequired"
                    or "CheckpointLimitExceeded" or "CheckpointIdInvalid" or "DuplicateCheckpointId" or "CheckpointBooleanRequired"
                    or "CheckpointFieldUnknown" or "UnicodeInvalid" or "SelectorDistanceInvalid" => DiagnosticHelp.Explain(result.Code)!.Message,
                _ => DiagnosticHelp.Explain("CheckpointConditionInvalid")!.Message
            };
            return await CommandOutput.WriteAsync(output, diagnostics, true, result.Status.ToString(), result.Code,
                result.ExitCode, new { pointer, message });
        }
        details ??= ValidationDiagnostics.FromResult(result);
        var exit = await CommandOutput.WriteAsync(output, diagnostics, json, result.Status.ToString(), result.Code,
            result.Status == ValidationStatus.Interrupted ? 4 : result.ExitCode, detailed ? details : null);
        if (!json) await WriteDiagnosticsAsync(diagnostics, details, "");
        return exit;
    }

    private static async Task<(ValidationResult, ValidationDiagnostics?)> ValidateFileAsync(string file, ValidationInputs inputs,
        bool detailed, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var authorized = inputs.File(file, "InvalidAllowedRoots");
            var validator = inputs.Validator();
            ValidationDiagnostics? details = null;
            var adapter = detailed ? new ContractValidatorAdapter(validator, report => details = report)
                : new ContractValidatorAdapter(validator);
            var result = await new ValidationRunner(adapter).ValidateAsync(authorized, token);
            return (result, details);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return (new(ValidationStatus.Interrupted, "validation-interrupted"), null); }
        catch (Exception)
        { return (new(ValidationStatus.Invalid, "InvalidAllowedRoots"), null); }
    }

    internal static async Task<int> ValidateProjectAsync(string project, ValidationInputs inputs, TextWriter output,
        TextWriter diagnostics, bool json, bool detailed, CancellationToken token, AnalysisCommand.CatalogCheck? catalog = null)
    {
        Task<int> Invalid(string code) => CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", code, 2);
        try
        {
            token.ThrowIfCancellationRequested();
            var path = inputs.File(project, "InvalidAllowedRoots");
            var config = await AuthoringFiles.ReadAsync<PlaytestProject>(path, 65536, token);
            if (config.SchemaVersion != 1 || config.Files.Length > 256 ||
                config.Files.Any(f => string.IsNullOrWhiteSpace(f) || Path.IsPathRooted(f) || f.Contains(':')))
                return await Invalid("InvalidProject");
            if (config.Files.Length == 0) return await Invalid("NoValidationTargets");
            var directory = Path.GetDirectoryName(path)!;
            var targets = config.Files.Select(f => Path.GetFullPath(f, directory)).ToArray();
            if (targets.Distinct(StringComparer.Ordinal).Count() != targets.Length) return await Invalid("InvalidProject");
            var results = new List<object>();
            int failed = 0;
            foreach (var target in targets)
            {
                ValidationResult result;
                object? report;
                if (catalog is null) (result, report) = await ValidateFileAsync(target, inputs, detailed || !json, token);
                else (result, report) = await catalog.ValidateAsync(target, inputs, token);
                token.ThrowIfCancellationRequested();
                if (result.Status == ValidationStatus.Interrupted) throw new OperationCanceledException();
                if (result.Status != ValidationStatus.Valid) failed++;
                report ??= ValidationDiagnostics.FromResult(result);
                if (!json) await WriteDiagnosticsAsync(diagnostics, report, $"files[{results.Count}]/");
                results.Add(new { index = results.Count, status = result.Status.ToString(), result.Code, details = detailed ? report : null });
            }
            return await CommandOutput.WriteAsync(output, diagnostics, json, failed == 0 ? "Valid" : "Invalid",
                failed == 0 ? "ProjectValid" : "ProjectInvalid", failed == 0 ? 0 : 2, new { version = 1, count = results.Count, failed, results });
        }
        catch (OperationCanceledException)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "validation-interrupted", 4); }
        catch (Exception) { return await Invalid("InvalidProject"); }
    }

    internal static async Task WriteDiagnosticsAsync(TextWriter diagnostics, object report, string prefix)
    {
        if (report is AnalysisReport analysis)
        {
            await AnalysisCommand.WriteDiagnosticsAsync(diagnostics, analysis, prefix);
            return;
        }
        var details = (ValidationDiagnostics)report;
        foreach (var item in details.Diagnostics)
        {
            var position = item.Start is { } start ? $":{start.Line}:{start.Column}" : "";
            var hint = string.Join(", ", item.Suggestions);
            await diagnostics.WriteLineAsync($"{prefix}{item.DocumentId}{position} {item.Pointer} {item.Code} — {item.Message} {hint} (gua-playtest explain {item.Code})");
        }
        if (details.Truncated) await diagnostics.WriteLineAsync($"Showing the first {details.Limit} diagnostics.");
    }
}
