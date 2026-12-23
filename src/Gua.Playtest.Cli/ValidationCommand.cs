using System.Text;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner;

namespace Gua.Playtest.Cli;

internal static class ValidationCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken cancellationToken)
    {
        if (args[0] == "explain")
        {
            if (args is not [_, var code] || DiagnosticHelp.Explain(code) is not { } help)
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

        ValidationDiagnostics? details = null;
        ValidationResult result;
        if (args is ["validate", "--allow-root", var root, var contractFile])
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var authorized = StaticPathAuthority.File(contractFile, [root], "InvalidAllowedRoots");
                var validator = StaticPathAuthority.Validator([root]);
                var adapter = detailed || !json
                    ? new ContractValidatorAdapter(validator, report => details = report)
                    : new ContractValidatorAdapter(validator);
                result = await new ValidationRunner(adapter).ValidateAsync(authorized, cancellationToken);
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
        if (!json)
        {
            foreach (var item in details.Diagnostics)
            {
                var position = item.Start is { } start ? $":{start.Line}:{start.Column}" : "";
                var hint = string.Join(", ", item.Suggestions);
                await diagnostics.WriteLineAsync($"{item.DocumentId}{position} {item.Pointer} {item.Code} — {item.Message} {hint} (gua-playtest explain {item.Code})");
            }
            if (details.Truncated) await diagnostics.WriteLineAsync($"Showing the first {details.Limit} diagnostics.");
        }
        return exit;
    }
}
