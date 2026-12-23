using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Gua.Playtest.Core.Contracts;

internal sealed class ContractException(string code, string? pointer = null) : Exception
{
    public string Code { get; } = code;
    public string? Pointer { get; } = pointer;
}

internal static class ContractDecoder
{
    public const int MaxBytes = 4 * 1024 * 1024;
    private const int MaxDepth = 64;
    private const int MaxNodes = 50000;

    public static JsonObject Decode(byte[] bytes, string extension, SourceMap? source = null)
    {
        if (bytes.Length > MaxBytes) throw new ContractException("DocumentTooLarge");
        string text;
        try { text = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new ContractException("MalformedDocument"); }
        if (text.StartsWith('\uFEFF')) text = text[1..];
        if (extension.Equals(".yaml", StringComparison.OrdinalIgnoreCase) || extension.Equals(".yml", StringComparison.OrdinalIgnoreCase))
            return DecodeYaml(text, source);
        if (!extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) throw new ContractException("UnsupportedFormat");
        ReadOnlySpan<byte> payload = bytes;
        if (payload.StartsWith(Encoding.UTF8.Preamble)) payload = payload[Encoding.UTF8.Preamble.Length..];
        try
        {
            // Finish syntax validation before checking duplicates, as in the original decoder.
            var json = JsonNode.Parse(payload, documentOptions: new() { MaxDepth = MaxDepth });
            var reader = new Utf8JsonReader(payload, new JsonReaderOptions { MaxDepth = MaxDepth });
            reader.Read();
            int count = 0;
            CheckJson(ref reader, payload, ref count, source, source?.Root);
            return json as JsonObject ?? throw new ContractException("SchemaInvalid");
        }
        catch (JsonException error) { source?.SyntaxError(error, payload); throw; }
    }

    private static void CheckJson(ref Utf8JsonReader reader, ReadOnlySpan<byte> bytes, ref int count,
        SourceMap? source, SourceMap.Node? location)
    {
        if (++count > MaxNodes) throw new ContractException("DocumentTooComplex");
        var first = source?.JsonToken(ref reader, bytes);
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var key = source?.JsonToken(ref reader, bytes);
                var name = reader.GetString()!;
                if (!names.Add(name)) throw new ContractException("DuplicateKey");
                var child = location?.Child(name);
                if (child is not null) child.Key = key;
                reader.Read();
                CheckJson(ref reader, bytes, ref count, source, child);
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            int index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                CheckJson(ref reader, bytes, ref count, source, location?.Child((index++).ToString(CultureInfo.InvariantCulture)));
        }
        else if (reader.TokenType == JsonTokenType.Number && (!reader.TryGetDouble(out var d) || !double.IsFinite(d)))
            throw new ContractException("NonFiniteNumber");
        if (location is not null && first is { } span)
            location.Value = reader.TokenType is JsonTokenType.EndObject or JsonTokenType.EndArray
                ? new(span.Start, source!.JsonToken(ref reader, bytes).End) : span;
    }

    private static JsonObject DecodeYaml(string text, SourceMap? source)
    {
        source?.BeginYaml(text);
        var parser = new Parser(new StringReader(text));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        int count = 0;
        var node = ReadYaml(parser, 0, ref count, source, source?.Root);
        parser.Consume<DocumentEnd>();
        source?.MarkToken(parser.Current);
        if (!parser.TryConsume<StreamEnd>(out _)) throw new ContractException("YamlFeatureForbidden");
        return node as JsonObject ?? throw new ContractException("SchemaInvalid");
    }

    private static JsonNode? ReadYaml(IParser parser, int depth, ref int count, SourceMap? source, SourceMap.Node? location)
    {
        source?.MarkToken(parser.Current);
        if (depth >= MaxDepth || ++count > MaxNodes) throw new ContractException("DocumentTooComplex");
        if (parser.Accept<AnchorAlias>(out _)) throw new ContractException("YamlFeatureForbidden");
        if (parser.TryConsume<Scalar>(out var scalar))
        {
            if (location is not null) location.Value = source!.YamlSpan(scalar.Start, scalar.End);
            CheckFeatures(scalar);
            if (scalar.Style != ScalarStyle.Plain) return JsonValue.Create(scalar.Value);
            if (scalar.Value == "null") return null;
            if (scalar.Value is "true" or "false") return JsonValue.Create(scalar.Value == "true");
            if (scalar.Value.Equals(".inf", StringComparison.OrdinalIgnoreCase) || scalar.Value.Equals("-.inf", StringComparison.OrdinalIgnoreCase)
                || scalar.Value.Equals("+.inf", StringComparison.OrdinalIgnoreCase) || scalar.Value.Equals(".nan", StringComparison.OrdinalIgnoreCase))
                throw new ContractException("NonFiniteNumber");
            // Only JSON numeric spelling. YAML timestamps, yes/no, octal etc. remain strings.
            if (IsJsonNumber(scalar.Value))
            {
                if (!double.TryParse(scalar.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) || !double.IsFinite(d))
                    throw new ContractException("NonFiniteNumber");
                return JsonNode.Parse(scalar.Value);
            }
            return JsonValue.Create(scalar.Value);
        }
        if (parser.TryConsume<MappingStart>(out var mapping))
        {
            CheckFeatures(mapping);
            var result = new JsonObject();
            MappingEnd? end;
            while (!parser.TryConsume<MappingEnd>(out end))
            {
                source?.MarkToken(parser.Current);
                var key = parser.Consume<Scalar>(); CheckFeatures(key);
                if (key.Value == "<<") throw new ContractException("YamlFeatureForbidden");
                if (key.Style == ScalarStyle.Plain && (key.Value is "true" or "false" or "null" || IsJsonNumber(key.Value)))
                    throw new ContractException("YamlFeatureForbidden");
                if (result.ContainsKey(key.Value)) throw new ContractException("DuplicateKey");
                var child = location?.Child(key.Value);
                if (child is not null) child.Key = source!.YamlSpan(key.Start, key.End);
                result[key.Value] = ReadYaml(parser, depth + 1, ref count, source, child);
            }
            if (location is not null) location.Value = source!.YamlSpan(mapping.Start, end.End, mapping.Style == MappingStyle.Flow ? '}' : null);
            return result;
        }
        if (parser.TryConsume<SequenceStart>(out var sequence))
        {
            CheckFeatures(sequence);
            var result = new JsonArray();
            SequenceEnd? end;
            while (!parser.TryConsume<SequenceEnd>(out end))
                result.Add(ReadYaml(parser, depth + 1, ref count, source, location?.Child(result.Count.ToString(CultureInfo.InvariantCulture))));
            if (location is not null) location.Value = source!.YamlSpan(sequence.Start, end.End, sequence.Style == SequenceStyle.Flow ? ']' : null);
            return result;
        }
        throw new ContractException("MalformedDocument");
    }

    private static void CheckFeatures(NodeEvent node)
    {
        if (!node.Tag.IsEmpty || !node.Anchor.IsEmpty) throw new ContractException("YamlFeatureForbidden");
    }

    private static bool IsJsonNumber(string value)
    {
        // Bounded linear pattern, no caller pattern or regex execution here.
        int i = 0;
        if (i < value.Length && value[i] == '-') i++;
        if (i == value.Length) return false;
        if (value[i] == '0') i++;
        else { if (value[i] < '1' || value[i] > '9') return false; while (i < value.Length && char.IsAsciiDigit(value[i])) i++; }
        if (i < value.Length && value[i] == '.') { i++; int start = i; while (i < value.Length && char.IsAsciiDigit(value[i])) i++; if (i == start) return false; }
        if (i < value.Length && (value[i] is 'e' or 'E')) { i++; if (i < value.Length && (value[i] is '+' or '-')) i++; int start = i; while (i < value.Length && char.IsAsciiDigit(value[i])) i++; if (i == start) return false; }
        return i == value.Length;
    }
}
