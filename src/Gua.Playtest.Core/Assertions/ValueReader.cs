using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Core.Assertions;

internal sealed record ValueTypeIdentity(string Kind, string ElementKind, string EnumType)
{
    public bool IsCollection => Kind is "list" or "set";
    public static ValueTypeIdentity Read(JsonNode node) => new(ContractSemantics.Text(node, "type"), ContractSemantics.Text(node, "elementType"), ContractSemantics.Text(node, "enumType"));
}

internal sealed record AssertionValue(ValueTypeIdentity Type, object[] Items)
{
    public object Scalar => Items[0];
}

/// <summary>Reads the existing Gua wire contract without native dependencies or lossy integer coercion.</summary>
internal static class ValueReader
{
    internal static bool IsValueException(Exception ex) => ex is ContractException or JsonException or InvalidOperationException or FormatException or OverflowException or ArgumentException;

    public static AssertionValue Read(JsonObject node, EnumCatalogSnapshot? catalog)
    {
        var type = ValueTypeIdentity.Read(node);
        if (type.Kind == "enum" || (type.IsCollection && type.ElementKind == "enum"))
        {
            if (type.EnumType.Length == 0) throw new ContractException("EnumTypeInvalid");
            if (catalog is null) throw new ContractException("EnumUnknown");
            catalog.RequireType(type.EnumType); // including empty enum collections
        }
        if (node["value"] is null || (type.IsCollection && node["value"] is not JsonArray)) throw new ContractException("ValueShapeInvalid");
        var items = type.IsCollection
            ? node["value"]!.AsArray().Select(item => item is null ? throw new ContractException("ValueShapeInvalid") : Scalar(item, type.ElementKind, type.EnumType, catalog)).ToArray()
            : [Scalar(node["value"]!, type.Kind, type.EnumType, catalog)];
        var value = new AssertionValue(type, items);
        if (type.Kind == "set" && items.Distinct().Count() != items.Length) throw new ContractException("SetDuplicate");
        ContractSchemas.Validate("value-v1.schema.json", SchemaValue(node, value));
        return value;
    }

    internal static JsonObject SchemaValue(JsonObject wire, AssertionValue value)
    {
        // JsonSchema.Net 7 uses decimal and cannot read valid Gua binary64 values such as 1e308.
        // Scalar/element semantics and set uniqueness were already checked above. Preserve all
        // fields/type metadata. Gua collections have no minimum length: an empty structural copy
        // avoids the schema library's quadratic uniqueItems scan without skipping element checks.
        var result = wire.DeepClone().AsObject();
        if (value.Type.IsCollection) result["value"] = new JsonArray();
        else if (value.Type.Kind == "number") result["value"] = JsonValue.Create(0d);
        else if (value.Type.Kind == "integer") result["value"] = JsonValue.Create((long)value.Scalar);
        return result;
    }

    // Call only on structural copies. Keep the actual selector and its numeric tokens for host reads.
    internal static void NormalizeTarget(JsonNode? target)
    {
        if (target is not JsonObject map || ContractSemantics.Text(map, "source") != "object" ||
            map["selector"] is not JsonObject selector) return;
        // state.value admits several primitive types. A schema type check alone may leave a
        // malformed escaped string unread until after a hash-pinned Scenario was accepted.
        if (selector["state"] is JsonObject state && state["value"] is JsonValue value &&
            value.GetValueKind() == JsonValueKind.String)
        {
            try { CheckUnicode(value.GetValue<string>()); }
            catch (InvalidOperationException) { throw new ContractException("UnicodeInvalid"); }
        }
        if (selector["limit"] is JsonValue limit && limit.GetValueKind() == JsonValueKind.Number)
        {
            var count = WireIntegers.Read(limit.ToJsonString(), uint.MaxValue);
            if (count < 1) throw new ContractException("IntegerRange");
            selector["limit"] = count;
        }
        if (selector["near"] is not JsonObject near || near["maxDistance"] is not JsonValue distance ||
            distance.GetValueKind() != JsonValueKind.Number) return;
        var token = distance.ToJsonString();
        // Check the sign before decimal rounding or binary64 underflow can turn a negative into zero.
        int exponent = token.AsSpan().IndexOfAny('e', 'E');
        var mantissa = token.AsSpan(0, exponent < 0 ? token.Length : exponent);
        if ((token[0] == '-' && mantissa.ContainsAnyInRange('1', '9')) ||
            !double.IsFinite(double.Parse(token, CultureInfo.InvariantCulture)))
            throw new ContractException("SelectorDistanceInvalid");
        near["maxDistance"] = 0;
    }

    internal static JsonObject SchemaDocument(JsonObject document)
    {
        var result = document.DeepClone().AsObject();
        // Only descend through contract-defined fields. Input arguments can be
        // arbitrary objects, even ones with the same keys as conditions or Values.
        switch (ContractSemantics.Text(result, "kind"))
        {
            case "scenario":
                Condition(result["setup"]);
                if (result["goal"] is JsonObject goal)
                {
                    Condition(goal["success"]);
                    Condition(goal["failure"]);
                }
                ScenarioFields.VisitConditions(result, Condition);
                break;
            case "replayPlan":
                Condition(result["initial"]);
                if (result["checkpoints"] is JsonArray checkpoints)
                    foreach (var point in checkpoints.OfType<JsonObject>()) Condition(point["condition"]);
                break;
            case "environment" when result["permissions"] is JsonObject permissions:
                NormalizeReads(permissions["reads"]);
                break;
            case "plannerDecision" when result["decision"] is JsonObject decision:
                Condition(decision["condition"]);
                NormalizeReads(decision["reads"]);
                break;
            case "plannerInput" when result["observation"] is JsonObject observation && observation["reads"] is JsonArray reads:
                foreach (var read in reads.OfType<JsonObject>())
                {
                    if (read["read"] is JsonObject definition) NormalizeTarget(definition["target"]);
                    NormalizeValue(read["value"]);
                }
                break;
        }
        return result;

        static void NormalizeReads(JsonNode? node)
        {
            if (node is JsonArray reads)
                foreach (var read in reads.OfType<JsonObject>()) NormalizeTarget(read["target"]);
        }

        static void Condition(JsonNode? node)
        {
            if (node is not JsonObject map) return;
            // Check original lexemes before JsonSchema.Net can round a tiny
            // fraction to an integer. Only this structural copy is normalized.
            switch (ContractSemantics.Text(map, "kind"))
            {
                case "all" or "any" when map["conditions"] is JsonArray children:
                    foreach (var child in children) Condition(child);
                    break;
                case "time":
                    NormalizeInteger(map, "withinMilliseconds");
                    NormalizeInteger(map, "forMilliseconds");
                    Condition(map["condition"]);
                    break;
                case "targets":
                    NormalizeTarget(map["target"]);
                    NormalizeInteger(map, "count");
                    break;
                case "assertion":
                    if (map["read"] is JsonObject read) NormalizeTarget(read["target"]);
                    NormalizeValue(map["expected"]);
                    if (map["tolerance"] is { } tolerance)
                    {
                        if (tolerance.GetValueKind() != JsonValueKind.Number) throw new ContractException("ToleranceInvalid");
                        double number = double.Parse(tolerance.ToJsonString(), CultureInfo.InvariantCulture);
                        if (!double.IsFinite(number) || number < 0) throw new ContractException("ToleranceInvalid");
                        map["tolerance"] = 0;
                    }
                    break;
            }
        }

        static void NormalizeValue(JsonNode? node)
        {
            if (node is not JsonObject map || !map.ContainsKey("value")) return;
            var type = ValueTypeIdentity.Read(map);
            if (type.Kind is "number" or "integer" || (type.IsCollection && type.ElementKind is "number" or "integer"))
            {
                var value = Read(map, null);
                map["value"] = SchemaValue(map, value)["value"]!.DeepClone();
            }
        }

        static void NormalizeInteger(JsonObject map, string field)
        {
            if (map[field] is { } number && number.GetValueKind() == JsonValueKind.Number)
                map[field] = ExactInteger(number.ToJsonString());
        }
    }

    private static object Scalar(JsonNode node, string kind, string enumType, EnumCatalogSnapshot? catalog)
    {
        switch (kind)
        {
            case "bool": return node.GetValue<bool>();
            case "integer": return ExactInteger(node.ToJsonString());
            case "number":
                if (node.GetValueKind() != JsonValueKind.Number) throw new ContractException("ValueTypeInvalid");
                var number = double.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);
                if (!double.IsFinite(number)) throw new ContractException("NonFiniteNumber");
                return number == 0 ? 0d : number;
            case "string":
            case "enum":
                var text = node.GetValue<string>();
                CheckUnicode(text);
                if (kind == "enum")
                {
                    if (enumType.Length == 0) throw new ContractException("EnumTypeInvalid");
                    if (catalog is null) throw new ContractException("EnumUnknown");
                    catalog.RequireMember(enumType, text);
                }
                return text;
            default: throw new ContractException("ValueTypeInvalid");
        }
    }

    internal static long ExactInteger(string token) => WireIntegers.Read(token);

    internal static void CheckUnicode(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (!char.IsSurrogate(value[i])) continue;
            if (!char.IsHighSurrogate(value[i]) || i + 1 >= value.Length || !char.IsLowSurrogate(value[++i])) throw new ContractException("UnicodeInvalid");
        }
    }
}
