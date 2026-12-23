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

    public static AssertionValue Read(JsonObject node, EnumCatalogSnapshot? catalog) => Read(node, catalog, null)!;

    private static AssertionValue? Read(JsonObject node, EnumCatalogSnapshot? catalog, DiagnosticCollector? diagnostics)
    {
        var type = ValueTypeIdentity.Read(node);
        if (type.Kind == "enum" || (type.IsCollection && type.ElementKind == "enum"))
        {
            if (type.EnumType.Length == 0) throw new ContractException("EnumTypeInvalid");
            if (catalog is null) throw new ContractException("EnumUnknown");
            catalog.RequireType(type.EnumType); // including empty enum collections
        }
        if (node["value"] is null || (type.IsCollection && node["value"] is not JsonArray)) throw new ContractException("ValueShapeInvalid");
        object[]? items = type.IsCollection
            ? ReadCollection(node["value"]!.AsArray(), type, catalog, diagnostics)
            : [Scalar(node["value"]!, type.Kind, type.EnumType, catalog)];
        if (items is null) return null; // Already reported by the collecting path.
        var value = new AssertionValue(type, items);
        ContractSchemas.Validate("value-v1.schema.json", SchemaValue(node, value), diagnostics, node);
        return value;
    }

    private static object[]? ReadCollection(JsonArray array, ValueTypeIdentity type, EnumCatalogSnapshot? catalog,
        DiagnosticCollector? diagnostics)
    {
        var items = new object[array.Count];
        string? prefix = null;
        void Invalid(ContractException error, int index)
        {
            if (diagnostics is null) throw error;
            diagnostics.Remember(error);
            // Null elements have no JsonNode. Use the index in the admitted
            // array directly, avoiding a repeated linear search for each error.
            prefix ??= DiagnosticCollector.Pointer(array) + "/";
            diagnostics.Add(error.Code, prefix + index.ToString(CultureInfo.InvariantCulture));
        }
        for (var i = 0; i < array.Count; i++)
        {
            try
            {
                var item = array[i] ?? throw new ContractException("ValueShapeInvalid");
                items[i] = Scalar(item, type.ElementKind, type.EnumType, catalog);
            }
            catch (ContractException error) when (diagnostics is not null) { Invalid(error, i); }
        }
        // Preserve the original precedence of element checks over uniqueness.
        if (prefix is null && type.Kind == "set")
        {
            var distinct = new HashSet<object>();
            for (var i = 0; i < items.Length; i++)
                if (!distinct.Add(items[i])) Invalid(new("SetDuplicate"), i);
        }
        return prefix is null ? items : null;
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

    internal static JsonObject SchemaDocument(JsonObject document, DiagnosticCollector? diagnostics = null)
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
                break;
            case "replayPlan":
                Condition(result["initial"]);
                if (result["checkpoints"] is JsonArray checkpoints)
                    foreach (var point in checkpoints.OfType<JsonObject>()) Condition(point["condition"]);
                break;
            case "plannerDecision" when result["decision"] is JsonObject decision:
                Condition(decision["condition"]);
                break;
            case "plannerInput" when result["observation"] is JsonObject observation && observation["reads"] is JsonArray reads:
                foreach (var read in reads.OfType<JsonObject>()) NormalizeValue(read["value"]);
                break;
        }
        return result;

        void Condition(JsonNode? node)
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
                    NormalizeInteger(map, "count");
                    break;
                case "assertion":
                    NormalizeValue(map["expected"]);
                    if (map["tolerance"] is { } tolerance)
                    {
                        if (tolerance.GetValueKind() != JsonValueKind.Number ||
                            !double.TryParse(tolerance.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ||
                            !double.IsFinite(number) || number < 0)
                        {
                            var error = new ContractException("ToleranceInvalid");
                            if (diagnostics is null) throw error;
                            diagnostics.Capture(error, tolerance);
                            break;
                        }
                        map["tolerance"] = 0;
                    }
                    break;
            }
        }

        void NormalizeValue(JsonNode? node)
        {
            if (node is not JsonObject map || !map.ContainsKey("value")) return;
            var type = ValueTypeIdentity.Read(map);
            if (type.Kind is "number" or "integer" || (type.IsCollection && type.ElementKind is "number" or "integer"))
            {
                try
                {
                    var value = Read(map, null, diagnostics);
                    if (value is not null) map["value"] = SchemaValue(map, value)["value"]!.DeepClone();
                }
                catch (ContractException error) when (diagnostics is not null)
                {
                    // The schema evaluator has already located structural errors
                    // (e.g. unknown fields) on the original typed Value.
                    if (error.Code != "SchemaInvalid") diagnostics.Capture(error, map["value"] ?? map);
                }
            }
        }

        void NormalizeInteger(JsonObject map, string field)
        {
            if (map[field] is { } number && number.GetValueKind() == JsonValueKind.Number)
            {
                try { map[field] = ExactInteger(number.ToJsonString()); }
                catch (ContractException error) when (diagnostics is not null)
                { diagnostics.Capture(error, number); }
            }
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
