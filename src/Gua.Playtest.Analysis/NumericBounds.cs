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

    public void Collect(Condition leaf)
    {
        var node = leaf.Node;
        var op = (string)node["operator"]!;
        bool targets = leaf.Kind == "targets";
        bool count = op.StartsWith("count", StringComparison.Ordinal);
        if (targets && !count) return;
        var subject = node[targets ? "target" : "read"]!;
        bool integer = count;
        string quantifier = "one";
        if (!targets)
        {
            var kind = (string)subject["valueType"]!["type"]!;
            if (!count && kind is not ("integer" or "number")) return;
            integer |= kind == "integer";
            // 'none' can hold on an empty search. Unknown is never a complement.
            if ((string)node["quantifier"]! == "none") return;
            // World is a singleton and a valid query cannot return duplicate
            // runtime IDs. A literal exact ID also permits at most one witness.
            var target = subject["target"]!;
            var id = target["selector"]?["id"];
            if ((string)target["source"]! != "world" && (id is null || (string?)id["match"] is not (null or "exact")))
                quantifier = (string)node["quantifier"]!;
        }
        var key = SubjectKey(subject, targets);
        if (!intervals.TryGetValue(key, out var bounds))
            intervals.Add(key, bounds = new(integer, count));
        var expected = targets ? node["count"]! : node["expected"]!["value"]!;
        // Exact safe integers were admitted by Core before conversion. They
        // have exact binary64 representations, including exponent spellings.
        bounds.Terms.Add(new(quantifier, op, (double)expected, (double?)node["tolerance"] ?? 0, leaf.Pointer));
    }

    // Normalize only selector defaults and numbers used by the bridge. Do not change
    // original documents, comparison values or structural duplicate keys.
    private static string SubjectKey(JsonNode subject, bool targets)
    {
        if ((targets ? subject : subject["target"]!)["selector"] is null) return Key(subject);
        var copy = subject.DeepClone();
        var selector = (targets ? copy : copy["target"]!)["selector"]!.AsObject();
        if (selector["limit"] is { } limit) selector["limit"] = ConditionStructure.ReadNonnegativeInteger(limit, uint.MaxValue);
        if (selector["near"] is JsonObject near)
        {
            double distance = (double)near["maxDistance"]!;
            near["maxDistance"] = distance == 0 ? 0 : distance;
        }
        if (selector["state"] is JsonObject state && state["value"] is JsonValue value &&
            value.GetValueKind() == JsonValueKind.Number)
        {
            try
            {
                var number = ConditionStructure.ReadSelectorStateNumber(JsonSerializer.SerializeToElement(value));
                state["value"] = JsonSerializer.SerializeToNode(number);
            }
            catch (InvalidOperationException)
            {
                // No exact projection exists. Keep the original token distinct
                // from a representable neighbor, as for a rejected host query.
            }
        }
        foreach (var item in selector)
        {
            if (item.Value is not JsonObject criterion) continue;
            if ((string?)criterion["match"] == "exact") criterion.Remove("match");
            if (item.Key == "scope" && (bool?)criterion["directChild"] == false) criterion.Remove("directChild");
        }
        return Key(copy);
    }

    public IEnumerable<(string Pointer, string Related)> Conflicts() =>
        intervals.Values.SelectMany(bounds => bounds.Conflicts());

    private sealed record Term(string Quantifier, string Operator, double Value, double Tolerance, string Pointer);

    private sealed class Interval(bool integer, bool count)
    {
        public List<Term> Terms { get; } = [];
        private (double Min, double Max, string? Lower, string? Upper) shared =
            (count ? 0 : integer ? -Safe : double.MinValue, integer ? Safe : double.MaxValue, null, null);
        private readonly Dictionary<double, string> excluded = [];

        public IEnumerable<(string Pointer, string Related)> Conflicts()
        {
            // 'one' requires a complete singleton search, so every witness
            // must be that same target. Otherwise each 'any' may use its own
            // witness, but it must still satisfy every 'all' restriction.
            bool single = Terms.Any(t => t.Quantifier == "one");
            foreach (var term in Terms)
            {
                if (!single && term.Quantifier == "any") continue;
                if (Apply(term, independent: false) is not { } other) continue;
                yield return (term.Pointer, other);
                yield break;
            }
            if (single) yield break;
            foreach (var term in Terms)
                if (term.Quantifier == "any" && Apply(term, independent: true) is { } other)
                    yield return (term.Pointer, other);
        }

        private string? Apply(Term term, bool independent)
        {
            var (_, op, value, tolerance, pointer) = term;
            var (min, max, lower, upper) = shared;
            switch (op)
            {
                case "equals" or "countEquals": Lower(value); Upper(value); break;
                case "notEquals" or "countNotEquals":
                    if (!independent) excluded.TryAdd(value, pointer);
                    else if (value == min) Lower(Next(min));
                    break;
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
            if (!independent) shared = (min, max, lower, upper);
            if (min <= max) return null;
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
