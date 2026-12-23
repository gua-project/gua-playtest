using System.Text.Json.Nodes;
using Json.Pointer;
using Json.Schema;

namespace Gua.Playtest.Core.Contracts;

/// <summary>Project failed evaluations, never evaluator error text or instance values.</summary>
internal sealed class SchemaDiagnostics(JsonNode document, DiagnosticCollector diagnostics)
{
    internal void Visit(EvaluationResults result) => Visit(result, ContractSchemas.At(result.SchemaLocation));

    private void Visit(EvaluationResults result, JsonNode? definition)
    {
        if (result.IsValid) return;
        var at = result.InstanceLocation;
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
            if (definition is not JsonObject schema || !at.TryEvaluate(document, out var value))
            {
                diagnostics.Add("SchemaInvalid", at.ToString());
                return;
            }
            if (result.Errors!.ContainsKey("oneOf"))
            {
                VisitChoice(result, schema, value);
                return;
            }
            foreach (var keyword in result.Errors.Keys.Order(StringComparer.Ordinal))
            {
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
        foreach (var child in result.Details.Where(d => !d.IsValid))
        {
            // JsonSchema.Net 7 can omit the fragment of an ancestor $ref from a
            // descendant's SchemaLocation. Follow the actual evaluation path.
            var step = child.EvaluationPath[result.EvaluationPath.Count..];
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
        var at = result.InstanceLocation;
        // Report only the selected branch. A missing/invalid discriminator is a
        // single repair, not all the errors from every unrelated alternative.
        if (schema["oneOf"] is JsonArray alternatives && value is JsonObject map)
        {
            var matches = Enumerable.Range(0, alternatives.Count).ToArray();
            foreach (var name in new[] { "kind", "region", "source", "type", "elementType", "mode" })
            {
                var domains = matches.Select(i => Choices(alternatives[i]?["properties"]?[name])).ToArray();
                if (domains.Any(d => d.Length == 0)) continue;
                var options = domains.SelectMany(d => d).Distinct(StringComparer.Ordinal).ToArray();
                if (!map.TryGetPropertyValue(name, out var field))
                {
                    diagnostics.Add("RequiredProperty", at.Combine(name).ToString(), [name], at);
                    return;
                }
                var actual = field is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
                matches = matches.Where((_, index) => domains[index].Contains(actual, StringComparer.Ordinal)).ToArray();
                if (matches.Length == 0)
                {
                    diagnostics.Add("InvalidChoice", at.Combine(name).ToString(), options);
                    return;
                }
                if (matches.Length == 1)
                {
                    var selected = result.Details.FirstOrDefault(d => d.EvaluationPath is [.., "oneOf", var index]
                        && index == matches[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
                    if (selected is { IsValid: false }) { Visit(selected, alternatives[matches[0]]); return; }
                    break;
                }
            }
        }
        diagnostics.Add("SchemaInvalid", at.ToString());
    }
}
