using System.Text.Json.Nodes;
using Json.Pointer;
using Json.Schema;

namespace Gua.Playtest.Core.Contracts;

/// <summary>Project failed evaluations, never evaluator error text or instance values.</summary>
internal sealed class SchemaDiagnostics(JsonNode document, DiagnosticCollector diagnostics, JsonNode? sourceNode)
{
    // Normalized numeric Values are evaluated as standalone schema instances.
    // Keep evaluation relative to that copy and locations relative to the file.
    private readonly JsonPointer? prefix = sourceNode is null ? null : JsonPointer.Parse(DiagnosticCollector.Pointer(sourceNode));
    private JsonPointer Location(EvaluationResults result) => prefix?.Combine(result.InstanceLocation) ?? result.InstanceLocation;

    internal void Visit(EvaluationResults result) => Visit(result, ContractSchemas.At(result.SchemaLocation));

    private void Visit(EvaluationResults result, JsonNode? definition, bool envelopeOnly = false)
    {
        if (result.IsValid) return;
        var at = Location(result);
        // The child of an additionalProperties keyword is an arbitrary user key.
        // Stop even for an open dictionary whose values have a schema.
        if (result.EvaluationPath is [.., "additionalProperties"] && at.Count > 0)
        {
            var parent = at[..^1];
            if (definition is JsonValue)
            {
                var fields = definition.Parent?["properties"] as JsonObject;
                diagnostics.Add("UnknownProperty", parent.ToString(), fields?.Select(p => p.Key).Take(8).ToArray(), at, key: true);
            }
            else diagnostics.Add("SchemaInvalid", parent.ToString(), location: at);
            return;
        }
        if (result.HasErrors)
        {
            if (definition is not JsonObject schema || !result.InstanceLocation.TryEvaluate(document, out var value))
            {
                diagnostics.Add("SchemaInvalid", at.ToString());
                return;
            }
            foreach (var keyword in result.Errors!.Keys.Order(StringComparer.Ordinal))
            {
                if (keyword == "oneOf")
                {
                    VisitChoice(result, schema, value);
                    continue;
                }
                if (keyword == "required" && schema[keyword] is JsonArray required && value is JsonObject map)
                {
                    foreach (var field in required.Select(f => f!.GetValue<string>()).Where(f => !map.ContainsKey(f)))
                        diagnostics.Add("RequiredProperty", at.Combine(field).ToString(), [field], at);
                    continue;
                }
                var code = keyword switch
                {
                    "type" => "InvalidType",
                    "enum" or "const" => "InvalidChoice",
                    "minimum" or "maximum" or "exclusiveMinimum" or "exclusiveMaximum" => "InvalidRange",
                    "minLength" or "maxLength" or "minItems" or "maxItems" => "InvalidLength",
                    "pattern" or "format" => "InvalidPattern",
                    _ => "SchemaInvalid"
                };
                var suggestions = keyword switch
                {
                    "enum" or "const" => Choices(schema),
                    "type" => [schema[keyword]!.ToString()],
                    _ when code is "InvalidRange" or "InvalidLength" => [keyword + " " + schema[keyword]],
                    _ => null
                };
                diagnostics.Add(code, at.ToString(), suggestions);
            }
        }
        if (!result.HasDetails) return;
        foreach (var child in result.Details)
        {
            var step = child.EvaluationPath[result.EvaluationPath.Count..];
            if (envelopeOnly && step is ["properties", "decision"]) continue;
            // Probe failures under if/not and rejected alternatives of a successful
            // oneOf/anyOf are not violations. In particular, a failed "required"
            // under "not" must never recommend adding a sensitive value.
            if (step is ["not"])
            {
                if (child.IsValid)
                {
                    if (definition?["not"]?["required"] is JsonArray required && required.Count == 1)
                        diagnostics.Add("ForbiddenProperty", at.Combine(required[0]!.GetValue<string>()).ToString());
                    else diagnostics.Add("SchemaInvalid", at.ToString());
                }
                continue;
            }
            if (child.IsValid || step is ["if"] or ["oneOf" or "anyOf", _]) continue;
            // JsonSchema.Net 7 can omit the fragment of an ancestor $ref from a
            // descendant's SchemaLocation. Follow the actual evaluation path.
            if (step is ["$ref"]) Visit(child, ContractSchemas.At(child.SchemaLocation));
            else if (step.TryEvaluate(definition, out var next)) Visit(child, next);
            else diagnostics.Add("SchemaInvalid", at.ToString());
        }
    }

    private static string[] Choices(JsonNode? schema) => schema?["enum"] is JsonArray values
        ? values.Select(v => v?.ToString() ?? "null").ToArray()
        : schema?["const"] is { } constant ? [constant.ToString()] : [];

    private void VisitChoice(EvaluationResults result, JsonObject schema, JsonNode? value)
    {
        var at = Location(result);
        // Report only the selected branch. A missing/invalid discriminator is a
        // single repair, not all the errors from every unrelated alternative.
        if (schema["oneOf"] is JsonArray alternatives && value is JsonObject map)
        {
            var branches = alternatives.Select(option => option?["$ref"] is { } reference
                ? ContractSchemas.At(new Uri(result.SchemaLocation, reference.GetValue<string>())) : option).ToArray();
            var matches = Enumerable.Range(0, alternatives.Count).ToArray();
            // PlannerDecision shares one envelope across all alternatives. Only
            // its nested decision identifies the applicable payload schema.
            var nested = branches.All(b => b?["properties"]?["decision"] is JsonObject);
            if (nested)
            {
                if (map["decision"] is not JsonObject decision)
                {
                    // All alternatives require the same envelope and object type.
                    VisitSelected(0);
                    return;
                }
                branches = branches.Select(b => b!["properties"]!["decision"]).ToArray();
                map = decision;
                at = at.Combine("decision");
            }
            foreach (var name in new[] { "kind", "region", "source", "type", "elementType", "mode", "schemaVersion" })
            {
                var domains = matches.Select(i => Choices(branches[i]?["properties"]?[name])).ToArray();
                if (domains.Any(d => d.Length == 0)) continue;
                var options = domains.SelectMany(d => d).Distinct(StringComparer.Ordinal).ToArray();
                if (!map.TryGetPropertyValue(name, out var field))
                {
                    if (nested) VisitSelected(0, envelopeOnly: true);
                    diagnostics.Add("RequiredProperty", at.Combine(name).ToString(), [name], at);
                    return;
                }
                matches = matches.Where(i =>
                {
                    var property = branches[i]!["properties"]![name]!;
                    return property["enum"] is JsonArray values
                        ? values.Any(v => JsonNode.DeepEquals(v, field))
                        : JsonNode.DeepEquals(property["const"], field);
                }).ToArray();
                if (matches.Length == 0)
                {
                    if (nested) VisitSelected(0, envelopeOnly: true);
                    diagnostics.Add("InvalidChoice", at.Combine(name).ToString(), options);
                    return;
                }
                if (matches.Length == 1)
                {
                    VisitSelected(matches[0]);
                    return;
                }
            }
            if (nested)
            {
                // Only known wait fields can select a form. The chosen schema
                // still reports any extra keys at their original positions.
                var fields = matches.ToDictionary(i => i, i => branches[i]!["properties"]!.AsObject());
                var known = map.Select(p => p.Key).Where(key => fields.Values.Any(f => f.ContainsKey(key))).ToArray();
                var shapes = matches.Where(i => known.All(fields[i].ContainsKey)).ToArray();
                if (shapes.Length == 1) { VisitSelected(shapes[0]); return; }
                VisitSelected(0, envelopeOnly: true);
            }

            void VisitSelected(int index, bool envelopeOnly = false)
            {
                var selected = result.Details.FirstOrDefault(d => d.EvaluationPath is [.., "oneOf", var item]
                    && item == index.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (selected is { IsValid: false }) Visit(selected, alternatives[index], envelopeOnly);
                else diagnostics.Add("SchemaInvalid", at.ToString());
            }
        }
        diagnostics.Add("SchemaInvalid", at.ToString());
    }
}
