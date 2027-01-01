using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using YamlDotNet.Core;
using YamlDotNet.Core.Tokens;

namespace Gua.Playtest.Analysis;

/// <summary>Produce an in-memory proposal. The caller controls publication and file authority.</summary>
public static class DocumentFormatter
{
    public static byte[]? Propose(ValidatedFile file, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var model = file.CopyJson();
        if ((string?)model["kind"] is not ("scenario" or "environment")) return null;
        var extension = Path.GetExtension(file.Path);
        var proposal = Format(file.CopyBytes(), extension, cancellationToken);
        if (proposal is null) return null;
        var (_, decoded) = ContractJson.Inspect(proposal, extension);
        // Compare all values, including fields omitted by typed model serialization.
        if (!JsonNode.DeepEquals(model, decoded)) return null;
        var second = Format(proposal, extension, cancellationToken);
        return proposal.AsSpan().SequenceEqual(second) ? proposal : null;
    }

    private static byte[]? Format(byte[] bytes, string extension, CancellationToken token)
    {
        var bom = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
        var payload = bytes.AsMemory(bom);
        var newline = payload.Span.IndexOf("\r\n"u8) >= 0 ? "\r\n" : "\n";
        string? text;
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            // JsonElement.WriteTo retains the exact numeric token, including large integers and exponents.
            using var document = JsonDocument.Parse(payload);
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions
            {
                Indented = true, NewLine = newline, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            })) document.WriteTo(writer);
            text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length) + newline;
        }
        else text = FormatYaml(Encoding.UTF8.GetString(payload.Span), newline, token);
        if (text is null) return null;
        token.ThrowIfCancellationRequested();
        return Encoding.UTF8.GetBytes(bom == 0 ? text : "\uFEFF" + text);
    }

    // Edit only whitespace between scanner tokens. Never serialize YAML scalar values or
    // search for '#' / ':' inside user text. Refuse forms whose layout carries content.
    private static string? FormatYaml(string text, string newline, CancellationToken cancellation)
    {
        var scanner = new Scanner(new StringReader(text), skipComments: false);
        var result = new StringBuilder(text.Length);
        int previous = 0, indent = -1;
        Token? last = null;
        while (scanner.MoveNext())
        {
            cancellation.ThrowIfCancellationRequested();
            var token = scanner.Current!;
            switch (token)
            {
                case StreamStart or StreamEnd: continue;
                case BlockMappingStart or BlockSequenceStart: indent++; continue;
                case BlockEnd: indent--; continue;
                case Key when token.Start.Index == token.End.Index: continue;
                case Scalar { Style: ScalarStyle.Literal or ScalarStyle.Folded }: return null;
                case Scalar or Comment or Value or BlockEntry or FlowEntry or FlowSequenceStart
                    or FlowSequenceEnd or FlowMappingStart or FlowMappingEnd or DocumentStart or DocumentEnd: break;
                default: return null;
            }
            if (token.Start.Line != token.End.Line) return null;
            int start = (int)token.Start.Index;
            // YamlDotNet reports the mark of the delimiter for flow and document end tokens.
            int end = token switch
            {
                FlowMappingStart or FlowMappingEnd or FlowSequenceStart or FlowSequenceEnd => start + 1,
                DocumentStart or DocumentEnd => start + 3,
                _ => (int)token.End.Index
            };
            if (start < previous || end <= start || end > text.Length) return null;
            var gap = text.AsSpan(previous, start - previous);
            if (gap.ContainsAnyExcept(" \t\r\n")) return null;
            if (last is null || token.Start.Line > last.End.Line)
            {
                if (last is not null) result.Append(newline);
                if (last is not null && token.Start.Line > last.End.Line + 1) result.Append(newline);
                int spaces = token is Comment ? (int)token.Start.Column - 1 : 2 * Math.Max(indent, 0);
                result.Append(' ', spaces);
            }
            else if (token is Comment) result.Append("  ");
            else if (token is not (Value or FlowEntry or FlowMappingEnd or FlowSequenceEnd)
                && last is not (FlowMappingStart or FlowSequenceStart)) result.Append(' ');
            result.Append(text.AsSpan(start, end - start));
            previous = end;
            last = token;
        }
        if (text.AsSpan(previous).ContainsAnyExcept(" \t\r\n")) return null;
        return result.Append(newline).ToString();
    }
}
