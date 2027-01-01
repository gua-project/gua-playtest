using Gua.Playtest.Analysis;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

internal static class AnalysisCommand
{
    internal sealed record Options(string Root, string Input, string? Environment, string? Catalog, string? Build,
        bool Project, bool FailOnWarning, bool Fix, HashSet<string> Suppress)
    {
        internal static Options? Parse(string[] args)
        {
            bool lint = args[0] == "lint";
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            var suppress = new HashSet<string>(StringComparer.Ordinal);
            string? input = null;
            for (int i = 1; i < args.Length; i++)
            {
                var key = args[i];
                if (!key.StartsWith("--", StringComparison.Ordinal))
                {
                    if (input is not null) return null;
                    input = key;
                }
                else if (lint && key is "--fail-on-warning" or "--fix")
                {
                    if (!options.TryAdd(key, "")) return null;
                }
                else
                {
                    if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal) ||
                        string.IsNullOrWhiteSpace(args[i])) return null;
                    if (lint && key == "--suppress")
                    {
                        if (!AnalysisRules.IsLintRule(args[i]) || !suppress.Add(args[i])) return null;
                    }
                    else
                    {
                        bool allowed = key is "--allow-root" or "--environment" ||
                            !lint && key is "--build-id" or "--catalog" or "--project";
                        if (!allowed || !options.TryAdd(key, args[i])) return null;
                    }
                }
            }
            var project = options.GetValueOrDefault("--project");
            if (!options.TryGetValue("--allow-root", out var root) || (project is null) == (input is null) ||
                options.ContainsKey("--build-id") && options.ContainsKey("--environment") ||
                !lint && !options.ContainsKey("--catalog")) return null;
            return new(root, project ?? input!, options.GetValueOrDefault("--environment"),
                options.GetValueOrDefault("--catalog"), options.GetValueOrDefault("--build-id"), project is not null,
                options.ContainsKey("--fail-on-warning"), options.ContainsKey("--fix"), suppress);
        }
    }

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token, ValidationInputs? inputs = null)
    {
        Task<int> Invalid(string code) => CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", code, 2);
        async Task<int> Write(ValidationResult result, object report)
        {
            var exit = await CommandOutput.WriteAsync(output, diagnostics, json, result.Status.ToString(),
                result.Code, result.ExitCode, report);
            if (!json) await ValidationCommand.WriteDiagnosticsAsync(diagnostics, report, "");
            return exit;
        }

        if (Options.Parse(args) is not { } options) return await Invalid("InvalidAnalysisArguments");
        inputs ??= new(options.Root);
        try
        {
            token.ThrowIfCancellationRequested();
            ValidatedFile? environment = null;
            EnvironmentDocument? target = null;
            if (options.Environment is { } path)
            {
                var (result, details, admitted) = await LoadAsync(path, inputs, token);
                if (admitted is null) return await Write(result, details with
                {
                    Diagnostics = details.Diagnostics.Select(d => d with { DocumentId = "environment/" + d.DocumentId }).ToArray()
                });
                if (admitted.Document is not EnvironmentDocument env) return await Invalid("EnvironmentRequired");
                target = env;
                environment = admitted.Files.Values.Single();
            }
            if (options.Catalog is { } catalog)
            {
                CatalogAnalyzer analyzer;
                try
                {
                    var file = inputs.File(catalog, "InvalidCatalog");
                    analyzer = await AuthoringFiles.ReadCatalogAsync(file, token) switch
                    {
                        PublicCatalog sample => CatalogAnalyzer.Create(sample),
                        PublicDefinitions definitions => CatalogAnalyzer.Create(definitions),
                        _ => throw new InvalidDataException()
                    };
                }
                catch (Exception) when (!token.IsCancellationRequested) { return await Invalid("InvalidCatalog"); }
                var check = new CatalogCheck(analyzer, target?.BuildId ?? options.Build, target?.Profile ?? "Player");
                if (options.Project)
                    return await ValidationCommand.ValidateProjectAsync(options.Input, inputs, output, diagnostics,
                        json, true, token, check);
                var (result, report) = await check.ValidateAsync(options.Input, inputs, token);
                return await Write(result, report);
            }

            var (validation, issues, snapshot) = await LoadAsync(options.Input, inputs, token);
            if (snapshot is null) return await Write(validation, issues);
            if (snapshot.Document is not ScenarioDocument) return await Invalid("ScenarioRequired");
            var scenario = snapshot.Files.Values.Single();
            var lint = ScenarioLint.Analyze(scenario, environment, options.Suppress, token);
            var reportAfter = lint.Report;
            if (options.Fix && lint.CopyProposal() is { } bytes)
            {
                try
                {
                    reportAfter = await LintPublication.ApplyAsync(options.Input, options.Root, scenario, environment,
                        options.Suppress, lint, bytes, token);
                }
                catch (Exception) when (!token.IsCancellationRequested) { return await Invalid("LintFixRejected"); }
            }
            else token.ThrowIfCancellationRequested();
            var failed = options.FailOnWarning && reportAfter.Count != 0;
            var code = failed ? "LintFailed" : reportAfter.Count != 0 ? "LintWarnings"
                : reportAfter.Applied > 0 ? "LintFixed" : "LintClean";
            return await Write(new(failed ? ValidationStatus.Invalid : ValidationStatus.Valid, code), reportAfter);
        }
        catch (Exception) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "validation-interrupted", 4); }
        catch (Exception) { return await Invalid("AnalysisFailed"); }
    }

    private static async Task<(ValidationResult Result, ValidationDiagnostics Details, StaticValidationReport? Report)>
        LoadAsync(string file, ValidationInputs inputs, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var authorized = inputs.File(file, "InvalidAllowedRoots");
            var loaded = await inputs.Validator().DiagnoseWithFilesAsync(authorized, token);
            token.ThrowIfCancellationRequested();
            return loaded;
        }
        catch (Exception) when (!token.IsCancellationRequested)
        {
            var invalid = new ValidationResult(ValidationStatus.Invalid, "InvalidAllowedRoots");
            return (invalid, ValidationDiagnostics.FromResult(invalid), null);
        }
    }

    internal sealed record CatalogCheck(CatalogAnalyzer Analyzer, string? Build, string Profile)
    {
        public async Task<(ValidationResult, object)> ValidateAsync(string file, ValidationInputs inputs, CancellationToken token)
        {
            var (result, details, snapshot) = await LoadAsync(file, inputs, token);
            if (snapshot is null) return (result, details);
            var report = Analyzer.Analyze(snapshot, Build, Profile, token);
            token.ThrowIfCancellationRequested();
            return (report.Coverage!.Result(), report);
        }
    }

    internal static async Task WriteDiagnosticsAsync(TextWriter diagnostics, AnalysisReport report, string prefix)
    {
        if (report.Coverage is { } c)
        {
            await diagnostics.WriteLineAsync($"{prefix}catalog v{c.SchemaVersion} {c.Profile}/{c.Scope} ({c.Completeness}) " +
                $"targetMatched={c.TargetMatched} matched={c.Matched} conflicts={c.Conflicts} unverified={c.Unverified}");
            if (report.Truncated && c.Reasons.Count != 0)
                await diagnostics.WriteLineAsync($"{prefix}unverified reasons = {string.Join(", ", c.Reasons)}");
        }
        foreach (var item in report.Diagnostics)
        {
            var related = item.Related is { } point
                ? $" (see {prefix}{point.DocumentId}{Position(point.Start)} {point.Pointer})" : "";
            var hint = string.Join(", ", item.Suggestions);
            await diagnostics.WriteLineAsync($"{prefix}{item.DocumentId}{Position(item.Start)} {item.Pointer} " +
                $"{item.Severity} {item.Code} — {item.Message}{related} {hint} (gua-playtest explain {item.Code})");
        }
        if (report.Truncated) await diagnostics.WriteLineAsync($"Showing the first {report.Limit} diagnostics.");
        foreach (var edit in report.Fixes ?? [])
            await diagnostics.WriteLineAsync($"--fix {edit.Op} {edit.Path} {Position(edit.Start)}..{Position(edit.End)}");
        if (report.Applied > 0) await diagnostics.WriteLineAsync(report.Applied == 1
            ? "Removed one duplicate action ID." : $"Removed {report.Applied} duplicate action IDs.");

        static string Position(SourcePosition? point) => point is { } p ? $":{p.Line}:{p.Column}" : "";
    }
}
