using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

/// <summary>One conjunction, one evaluation unit. No truth inference across
/// alternatives, latched facts, empty searches or independently chosen witnesses.</summary>
internal sealed class NumericBounds
{
    private const double Safe = 9007199254740991;
    private readonly Dictionary<string, Interval> intervals = new(StringComparer.Ordinal);

    // Sort object keys, preserving array order, exact number tokens and
    // ordinal strings. Keys stay private even when a diagnostic is emitted.
    internal static string Key(JsonNode node)
    {
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes);
        Write(node);
        writer.Flush();
        return Encoding.UTF8.GetString(bytes.WrittenSpan);

        void Write(JsonNode? item)
        {
            switch (item)
            {
                case JsonObject map:
                    writer.WriteStartObject();
                    foreach (var pair in map.OrderBy(p => p.Key, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(pair.Key);
                        Write(pair.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonArray array:
                    writer.WriteStartArray();
                    foreach (var child in array) Write(child);
                    writer.WriteEndArray();
                    break;
                case null: writer.WriteNullValue(); break;
                default: item.WriteTo(writer); break;
            }
        }
    }

    public string? Conflict(Condition leaf)
    {
        var node = leaf.Node;
        var op = (string)node["operator"]!;
        bool targets = leaf.Kind == "targets";
        bool count = op.StartsWith("count", StringComparison.Ordinal);
        if (targets && !count) return null;
        var subject = node[targets ? "target" : "read"]!;
        bool integer = count;
        if (!targets)
        {
            var kind = (string)subject["valueType"]!["type"]!;
            if (!count && kind is not ("integer" or "number")) return null;
            integer |= kind == "integer";
            // Two 'any' assertions may have different witnesses. 'none' may
            // be true on an empty search, and Unknown is never a complement.
            var quantifier = (string)node["quantifier"]!;
            if (quantifier == "none" || quantifier == "any" && (string)subject["target"]!["source"]! != "world")
                return null;
        }
        var key = Key(subject);
        if (!intervals.TryGetValue(key, out var bounds))
            intervals.Add(key, bounds = new(integer, count));
        var expected = targets ? node["count"]! : node["expected"]!["value"]!;
        // Exact safe integers were admitted by Core before conversion. They
        // have exact binary64 representations, including exponent spellings.
        return bounds.Add(op, (double)expected, (double?)node["tolerance"] ?? 0, leaf.Pointer);
    }

    private sealed class Interval(bool integer, bool count)
    {
        private double min = count ? 0 : integer ? -Safe : double.MinValue;
        private double max = integer ? Safe : double.MaxValue;
        private string? lower, upper;
        private readonly Dictionary<double, string> excluded = [];
        private bool reported;

        public string? Add(string op, double value, double tolerance, string pointer)
        {
            if (reported) return null;
            switch (op)
            {
                case "equals" or "countEquals": Lower(value); Upper(value); break;
                case "notEquals" or "countNotEquals": excluded.TryAdd(value, pointer); break;
                case "greaterThan" or "countGreaterThan": Lower(Next(value)); break;
                case "greaterThanOrEqual" or "countGreaterThanOrEqual": Lower(value); break;
                case "lessThan" or "countLessThan": Upper(integer ? value - 1 : Math.BitDecrement(value)); break;
                case "lessThanOrEqual" or "countLessThanOrEqual": Upper(value); break;
                case "approximatelyEquals" when tolerance == 0: Lower(value); Upper(value); break;
                case "approximatelyEquals":
                    Lower(FirstMatch(value, tolerance));
                    Upper(-FirstMatch(-value, tolerance));
                    break;
            }
            while (min <= max && excluded.TryGetValue(min, out var witness))
            {
                min = Next(min);
                lower = witness;
            }
            if (min <= max) return null;
            reported = true;
            // When the domain alone rules out the comparison the leaf is
            // sufficient evidence. Other cases point at the opposing bound.
            return lower is not null && lower != pointer ? lower : upper ?? pointer;

            double Next(double n) => integer ? n + 1 : Math.BitIncrement(n);
            void Lower(double n) { if (n > min) { min = n; lower = pointer; } }
            void Upper(double n) { if (n < max) { max = n; upper = pointer; } }
        }

        // Subtraction rounds, so value - tolerance need not be the first
        // matching double. Search the ordered binary64 encodings below value
        // with the exact comparison used by PreparedAssertion (at most 64 probes).
        private static double FirstMatch(double value, double tolerance)
        {
            const ulong sign = 1UL << 63;
            static ulong Key(double x)
            {
                var bits = BitConverter.DoubleToUInt64Bits(x);
                return (bits & sign) == 0 ? bits | sign : ~bits;
            }
            static double Decode(ulong key) =>
                BitConverter.UInt64BitsToDouble((key & sign) == 0 ? ~key : key ^ sign);

            var outside = Key(double.NegativeInfinity);
            var inside = Key(value);
            while (inside - outside > 1)
            {
                var mid = outside + (inside - outside) / 2;
                if (Math.Abs(Decode(mid) - value) <= tolerance) inside = mid;
                else outside = mid;
            }
            return Decode(inside);
        }
    }
}
