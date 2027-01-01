using System.Text.Json.Nodes;
using Gua.Playtest.Analysis;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

internal static class FormatCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token)
    {
        Task<int> Invalid(string code) => CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", code, 2);
        if (args.Count(a => a is "--check" or "--write") != 1 ||
            args.Where(a => a is not ("--check" or "--write")).ToArray() is not ["format", "--allow-root", var root, var input] ||
            string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(input) ||
            root.StartsWith("--", StringComparison.Ordinal) || input.StartsWith("--", StringComparison.Ordinal))
            return await Invalid("FormatArgumentsRequired");

        string failure = "InvalidAllowedRoots";
        try
        {
            token.ThrowIfCancellationRequested();
            var path = StaticPathAuthority.File(input, [root], failure);
            var report = await StaticPathAuthority.Validator([root]).ValidateFileAsync(path, token);
            token.ThrowIfCancellationRequested();
            if (!report.IsValid) return await Invalid(report.Code);
            if (report.Document is not (ScenarioDocument or EnvironmentDocument))
                return await Invalid("FormatUnsupportedDocument");
            var source = report.Files.Values.Single();
            failure = "FormatUnsupportedSyntax";
            var proposal = DocumentFormatter.Propose(source, token);
            if (proposal is null) return await Invalid(failure);
            token.ThrowIfCancellationRequested();
            if (proposal.AsSpan().SequenceEqual(source.CopyBytes()))
                return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "FormatClean", 0);
            if (args.Contains("--check")) return await Invalid("FormatRequired");

            failure = "FormatWriteRejected";
            await AuthoringFiles.ReplaceAsync(input, root, source, proposal, revised =>
            {
                if (!JsonNode.DeepEquals(source.CopyJson(), revised.CopyJson())) throw new InvalidDataException();
                return true;
            }, token);
            return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "Formatted", 0);
        }
        catch (Exception) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "format-interrupted", 4); }
        catch (Exception) { return await Invalid(failure); }
    }
}
