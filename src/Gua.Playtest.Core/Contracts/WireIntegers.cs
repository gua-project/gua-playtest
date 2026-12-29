using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.Core.Contracts;

internal static class WireIntegers
{
    // Decide integrality on decimal digits before binary64 or decimal rounding. A
    // large exponent must never cause an allocation proportional to its value.
    internal static (bool Negative, string Digits, long Scale) Parts(string token)
    {
        var negative = token.StartsWith('-');
        var unsigned = negative ? token[1..] : token;
        int exponentIndex = unsigned.IndexOfAny(['e', 'E']);
        var mantissa = exponentIndex < 0 ? unsigned : unsigned[..exponentIndex];
        var exponentText = exponentIndex < 0 ? "0" : unsigned[(exponentIndex + 1)..];
        int dot = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (digits.Length == 0) return (false, "0", 0);
        if (!int.TryParse(exponentText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var exponent))
            throw new ContractException("IntegerRange");
        long scale = (long)exponent - (dot < 0 ? 0 : mantissa.Length - dot - 1);
        int trailingZeros = digits.Length - digits.TrimEnd('0').Length;
        if (scale < -trailingZeros) throw new ContractException("IntegerRange");
        if (scale < 0) return (negative, digits[..(digits.Length + (int)scale)], 0);
        return (negative, digits, scale);
    }

    internal static long Read(string token, long maximum = 9007199254740991L)
    {
        var (negative, digits, scale) = Parts(token);
        if (digits.Length + scale > 19 ||
            !long.TryParse(digits + new string('0', (int)scale), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ||
            value > maximum) throw new ContractException("IntegerRange");
        return negative ? -value : value;
    }

    // Gua action-map epochs and revisions are not restricted to Playtest's
    // safe integer range. Check integrality without rewriting their tokens.
    internal static void CheckFields(JsonObject map, params string[] names) => CheckFields(map, null, names);

    private static void CheckFields(JsonObject map, DiagnosticCollector? diagnostics, params string[] names)
    {
        foreach (var name in names)
            if (map[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number)
            {
                try { Parts(value.ToJsonString()); }
                catch (ContractException error) when (diagnostics is not null) { diagnostics.Capture(error, value); }
            }
    }

    internal static void CheckActionDefinitions(JsonObject definitions, DiagnosticCollector? diagnostics = null)
    {
        CheckFields(definitions, diagnostics, "schemaVersion", "sessionEpoch", "revision");
        if (definitions["actions"] is JsonArray actions)
            foreach (var item in actions.OfType<JsonObject>())
                if (item["valueSchema"] is JsonObject schema)
                    CheckFields(schema, diagnostics, "minLength", "maxLength");
    }

    // Canonicalize only the contract's integer control fields on the decoded model.
    // Keep source bytes, hashes, opaque input arguments and typed Values intact.
    internal static void NormalizeControls(JsonObject document, DiagnosticCollector? diagnostics = null)
    {
        Normalize(document, "schemaVersion");
        switch (ContractSemantics.Text(document, "kind"))
        {
            case "scenario":
                if (document["constraints"] is JsonObject constraints) Normalize(constraints, "maxDurationMilliseconds", "maxActions");
                break;
            case "replayPlan":
                if (document["checkpoints"] is JsonArray checkpoints)
                    foreach (var checkpoint in checkpoints.OfType<JsonObject>()) Normalize(checkpoint, "beforeStep", "timeoutMilliseconds");
                break;
            case "environment" or "plannerInput":
                if (document["limits"] is JsonObject limits) Normalize(limits, limits.Select(p => p.Key).ToArray());
                if (document["remaining"] is JsonObject remaining) Normalize(remaining, "actions", "decisions", "durationMilliseconds");
                if (document["observation"] is JsonObject observation && observation["sources"] is JsonArray sources)
                    foreach (var source in sources.OfType<JsonObject>()) Normalize(source, "sessionEpoch", "revision", "frameSequence");
                if (document["actionDefinitions"] is JsonObject definitions) CheckActionDefinitions(definitions, diagnostics);
                if (document["timeControl"] is JsonObject time) Normalize(time, "stepTicks", "controlPort");
                if (document["navigation"] is JsonObject navigation)
                {
                    Normalize(navigation, "schemaVersion", "spaceEpoch");
                    if (navigation["movement"] is JsonObject movement)
                        foreach (var axis in new[] { "axisX", "axisY" })
                            if (movement[axis] is JsonObject definition) Normalize(definition, "polarity");
                    if (navigation["motion"] is JsonObject motion) Normalize(motion, "maxStoppingMilliseconds");
                    if (navigation["budgets"] is JsonObject budgets) Normalize(budgets, budgets.Select(p => p.Key).ToArray());
                }
                break;
            case "plannerDecision" when document["decision"] is JsonObject decision:
                Normalize(decision, "timeoutMilliseconds", "durationMilliseconds");
                if (decision["segment"] is JsonObject segment)
                {
                    Normalize(segment, "schemaVersion", "durationMilliseconds", "maxLatenessMilliseconds",
                        "executionTimeoutMilliseconds", "cleanupTimeoutMilliseconds", "clock");
                    if (segment["inputs"] is JsonArray inputs)
                        foreach (var input in inputs.OfType<JsonObject>()) NormalizeInput(input);
                }
                if (decision["action"] is JsonObject action && action["input"] is JsonObject raw) NormalizeInput(raw);
                break;
        }

        void NormalizeInput(JsonObject input) =>
            Normalize(input, "offsetMilliseconds", "kind", "operation", "leaseMilliseconds", "deviceIndex", "semanticValueType");

        void Normalize(JsonObject map, params string[] names)
        {
            foreach (var name in names)
                if (map[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number && !value.TryGetValue<long>(out _))
                {
                    try { map[name] = JsonValue.Create(JsonSerializer.SerializeToElement(Read(value.ToJsonString()))); }
                    catch (ContractException e) when (diagnostics is not null)
                    {
                        // Two legacy numeric maps enumerate unvalidated keys. Only
                        // include a name in a pointer if the corresponding schema declares it.
                        var scope = map == document["limits"] ? "common.schema.json#/$defs/limits/properties" :
                            document["navigation"] is JsonObject nav && map == nav["budgets"]
                                ? "navigation-profile.schema.json#/properties/budgets/properties" : null;
                        bool declared = scope is null || ContractSchemas.At(new Uri("https://gua-playtest.dev/schema/" + scope)) is JsonObject fields
                            && fields.ContainsKey(name);
                        diagnostics.Capture(e, value, hideName: !declared);
                    }
                }
        }
    }
}
