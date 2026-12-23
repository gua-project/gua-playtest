using System.Text;
using System.Text.Json;
using Json.Pointer;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Gua.Playtest.Core.Contracts;

internal readonly record struct SourceSpan(SourcePosition Start, SourcePosition End);

/// <summary>Private token locations for one bounded document. Raw keys never form display strings.</summary>
internal sealed class SourceMap
{
    internal sealed class Node
    {
        private Dictionary<string, Node>? children;
        internal SourceSpan? Key;
        internal SourceSpan? Value;
        internal Node Child(string name) => (children ??= new(StringComparer.Ordinal))[name] = new Node();
        internal Node? Find(JsonPointer pointer)
        {
            Node? node = this;
            foreach (var part in pointer) node = node?.children?.GetValueOrDefault(part);
            return node;
        }
    }

    internal Node Root { get; } = new();
    internal SourceSpan? Failure { get; private set; }
    private string yaml = "";
    private SourcePosition eof;

    internal void BeginYaml(string text)
    {
        yaml = text;
        // YamlDotNet may report a synthetic line break at the end of a block.
        int row = 0;
        foreach (var part in text.AsSpan().EnumerateLines()) eof = new(++row, part.Length + 1);
    }

    private SourcePosition Position(Mark mark) => mark.Index >= yaml.Length
        ? eof : new((int)mark.Line, (int)mark.Column);

    internal SourceSpan YamlSpan(Mark start, Mark end, char? closing = null)
    {
        var last = Position(end);
        // Flow collection end events point at the closing delimiter.
        if (closing is not null && end.Index < yaml.Length && yaml[(int)end.Index] == closing)
            last = last with { Column = last.Column + 1 };
        return new(Position(start), last);
    }

    internal void SyntaxError(YamlException error) =>
        Failure = error.Start.Line > 0 ? YamlSpan(error.Start, error.End) : null;
    internal void MarkToken(ParsingEvent? token)
    {
        if (token is not null) Failure = YamlSpan(token.Start, token.End);
    }

    internal void Decoded() => Failure = null;

    private int offset, line = 1, column = 1;
    private SourcePosition Advance(ReadOnlySpan<byte> bytes, int end)
    {
        // Move monotonically. Recounting the prefix per token is quadratic on long lines.
        var remaining = bytes[offset..end];
        while (remaining.IndexOfAny((byte)'\r', (byte)'\n') is var newline && newline >= 0)
        {
            line++;
            column = 1;
            var size = remaining[newline..].StartsWith("\r\n"u8) ? 2 : 1;
            remaining = remaining[(newline + size)..];
        }
        column += Encoding.UTF8.GetCharCount(remaining);
        offset = end;
        return new(line, column);
    }

    internal SourceSpan JsonToken(ref Utf8JsonReader reader, ReadOnlySpan<byte> bytes)
    {
        var start = (int)reader.TokenStartIndex;
        // BytesConsumed includes the colon and any whitespace following a property name.
        var end = reader.TokenType == JsonTokenType.PropertyName ? start + reader.ValueSpan.Length + 2 : (int)reader.BytesConsumed;
        var span = new SourceSpan(Advance(bytes, start), Advance(bytes, end));
        Failure = span;
        return span;
    }

    internal void SyntaxError(JsonException error, ReadOnlySpan<byte> bytes)
    {
        if (error.LineNumber is not long row || error.BytePositionInLine is not long pos) return;
        // System.Text.Json counts LF only. Recover its absolute byte offset and
        // use the same CR, LF, CRLF and UTF-16 conversion as ordinary tokens.
        var start = 0;
        for (var i = 0; i < row; i++)
        {
            var next = bytes[start..].IndexOf((byte)'\n');
            if (next < 0) return;
            start += next + 1;
        }
        if (pos > bytes.Length - start) return;
        offset = 0;
        line = column = 1;
        var point = Advance(bytes, start + (int)pos);
        Failure = new(point, point);
    }
}
