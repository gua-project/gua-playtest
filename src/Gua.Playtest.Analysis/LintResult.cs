using System.Text;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

public sealed record LintEdit(string Op, string Path, SourcePosition Start, SourcePosition End);

public sealed class LintResult
{
    private readonly byte[]? proposal;
    private readonly JsonObject? expected;
    public AnalysisReport Report { get; }

    private LintResult(AnalysisReport report, byte[]? proposal = null, JsonObject? expected = null) =>
        (Report, this.proposal, this.expected) = (report, proposal, expected);

    public byte[]? CopyProposal() => proposal?.ToArray();

    // Only accept the identical proposed bytes, validated by Core. The sole
    // permitted structural change is removing later occurrences in a set.
    public bool Accepts(ValidatedFile candidate) => proposal is not null &&
        candidate.CopyBytes().AsSpan().SequenceEqual(proposal) && JsonNode.DeepEquals(candidate.CopyJson(), expected);

    internal static LintResult Propose(AnalysisReport report, ValidatedFile file, JsonObject original, List<int> duplicates)
    {
        if (duplicates.Count == 0) return new(report with { Fixes = [] });
        var allowed = original["constraints"]!["allowedActionIds"]!.AsArray();
        var bytes = file.CopyBytes();
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble);
        var text = Encoding.UTF8.GetString(bytes.AsSpan(bom ? Encoding.UTF8.Preamble.Length : 0));
        var lines = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (text[i] is '\r' or '\n') lines.Add(i + 1);
        }

        var edits = new List<LintEdit>();
        var updated = new StringBuilder(text);
        // Descending JSON Patch order keeps both source offsets and indices
        // stable. Never reserialize a document or delete a comment token.
        foreach (var index in duplicates.AsEnumerable().Reverse())
        {
            var path = $"/constraints/allowedActionIds/{index}";
            if (file.Locate(path) is not { } span || span.Start.Line != span.End.Line ||
                span.Start.Line < 1 || span.Start.Line > lines.Count) continue;
            var line = lines[span.Start.Line - 1];
            int first = line + span.Start.Column - 1, last = line + span.End.Column - 1;
            if (first < line || last <= first || last > text.Length) continue;
            var raw = text[first..last];
            var id = (string)allowed[index]!;
            if (raw != id && raw != "\"" + id + "\"" && raw != "'" + id + "'") continue;
            int separator = first - 1;
            while (separator >= 0 && text[separator] is ' ' or '\t' or '\r' or '\n') separator--;
            if (separator < 0) continue;
            if (text[separator] == '-')
            {
                // YAML block sequence item on its own line, with an optional
                // trailing comment. Leave indentation, comments and EOL intact.
                if (separator < line || !text.AsSpan(line, separator - line).IsWhiteSpace()) continue;
            }
            else
            {
                // A comma at the end of a YAML comment can look like the
                // separator. Require the entire gap between the two tokens
                // to contain only whitespace and one actual delimiter.
                if (text[separator] != ',' ||
                    file.Locate($"/constraints/allowedActionIds/{index - 1}") is not { } previous ||
                    previous.End.Line < 1 || previous.End.Line > lines.Count) continue;
                var end = lines[previous.End.Line - 1] + previous.End.Column - 1;
                if (end > separator || !text.AsSpan(end, separator - end).IsWhiteSpace()) continue;
            }
            int row = lines.BinarySearch(separator);
            if (row < 0) row = ~row - 1;
            edits.Add(new("remove", path, new(row + 1, separator - lines[row] + 1), span.End));
            updated.Remove(separator, last - separator);
            allowed.RemoveAt(index);
        }
        report = report with { Fixes = edits.AsReadOnly() };
        if (edits.Count == 0) return new(report);
        if (bom) updated.Insert(0, '\uFEFF');
        return new(report, Encoding.UTF8.GetBytes(updated.ToString()), original);
    }
}
