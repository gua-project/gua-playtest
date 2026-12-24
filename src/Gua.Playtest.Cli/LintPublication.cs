using Gua.Playtest.Analysis;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal static class LintPublication
{
    /// <summary>Only replace a directly named Scenario in a caller-managed directory.
    /// Check the exact proposed bytes, the allowed semantic delta and idempotence
    /// before the one publication step. Never write through a link or edit a Plan.</summary>
    internal static async Task<AnalysisReport> ApplyAsync(string input, string root, ValidatedFile source,
        ValidatedFile? environment, IReadOnlySet<string> suppressed, LintResult lint, byte[] proposal,
        CancellationToken token)
    {
        string Destination()
        {
            var path = ArtifactPathAuthority.LocalStorageRoot(input);
            if (StaticPathAuthority.File(path, [root], "LintFixRejected") != source.Path ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly)) throw new InvalidDataException();
            return path;
        }

        token.ThrowIfCancellationRequested();
        var path = Destination();
        var temporary = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(Path.GetDirectoryName(path)!,
            Path.GetRandomFileName() + Path.GetExtension(path)));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temporary, options);
        bool published = false;
        try
        {
            await using (stream) await stream.WriteAsync(proposal, token);
            var validator = StaticPathAuthority.Validator([root]);
            var candidate = await validator.ValidateFileAsync(temporary, token);
            token.ThrowIfCancellationRequested();
            if (candidate.Document is not ScenarioDocument) throw new InvalidDataException();
            var revised = candidate.Files.Values.Single();
            if (!lint.Accepts(revised)) throw new InvalidDataException();
            var after = ScenarioLint.Analyze(revised, environment, suppressed, token);
            if (after.Report.Fixes is not { Count: 0 }) throw new InvalidDataException();

            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            var pending = await AuthoringFiles.ReadBytesAsync(ArtifactPathAuthority.LocalStorageRoot(temporary), revised.ByteLength, token);
            if (!pending.AsSpan().SequenceEqual(revised.CopyBytes())) throw new InvalidDataException();
            var current = await AuthoringFiles.ReadBytesAsync(Destination(), source.ByteLength, token);
            if (!current.AsSpan().SequenceEqual(source.CopyBytes())) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, path, null);
            published = true;
            return after.Report with { Applied = lint.Report.Fixes!.Count };
        }
        finally { if (!published) File.Delete(temporary); }
    }
}
