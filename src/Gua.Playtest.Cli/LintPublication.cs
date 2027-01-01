using Gua.Playtest.Analysis;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

internal static class LintPublication
{
    /// <summary>Only replace a directly named Scenario in a caller-managed directory.
    /// Check the exact proposed bytes, the allowed semantic delta and idempotence
    /// before the one publication step. Never write through a link or edit a Plan.</summary>
    internal static Task<AnalysisReport> ApplyAsync(string input, string root, ValidatedFile source,
        ValidatedFile? environment, IReadOnlySet<string> suppressed, LintResult lint, byte[] proposal,
        CancellationToken token)
        => AuthoringFiles.ReplaceAsync(input, root, source, proposal, revised =>
        {
            if (!lint.Accepts(revised)) throw new InvalidDataException();
            var after = ScenarioLint.Analyze(revised, environment, suppressed, token);
            if (after.Report.Fixes is not { Count: 0 }) throw new InvalidDataException();
            return after.Report with { Applied = lint.Report.Fixes!.Count };
        }, token);
}
