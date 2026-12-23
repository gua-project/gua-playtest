using System.Text.Json.Nodes;
using Json.Pointer;

namespace Gua.Playtest.Core.Contracts;

public static partial class ContractSchemas
{
    // The schema's published ID need not have the same basename as its resource.
    private sealed record Resource(string Name, JsonObject Schema);
    private static readonly Lazy<Dictionary<string, Resource>> ById = new(() =>
        Schemas.Keys.Select(name => new Resource(name, JsonNode.Parse(ReadSchema(name))!.AsObject()))
            .ToDictionary(r => r.Schema["$id"]!.GetValue<string>(), StringComparer.Ordinal));

    internal static JsonNode? At(Uri location)
    {
        if (!ById.Value.TryGetValue(location.GetLeftPart(UriPartial.Path), out var resource)) return null;
        if (location.Fragment.Length == 0) return resource.Schema;
        return JsonPointer.Parse(location.Fragment).TryEvaluate(resource.Schema, out var node) ? node : null;
    }

    /// <summary>Returns independent editor copies of the three authoring schemas and their
    /// transitive dependencies. All references stay in the same local directory.</summary>
    public static IReadOnlyDictionary<string, JsonObject> ReadEditorSchemas()
    {
        var result = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var kind in new[] { "scenario", "environment", "replayPlan" })
            Include(ById.Value.Values.Single(r => r.Name == KindNames[kind] + ".schema.json"));
        return result;

        void Include(Resource resource)
        {
            if (result.ContainsKey(resource.Name)) return;
            var schema = resource.Schema.DeepClone().AsObject();
            var origin = new Uri(schema["$id"]!.GetValue<string>());
            schema.Remove("$id");
            result.Add(resource.Name, schema); // recursive condition references
            Rewrite(schema, origin);
        }

        void Rewrite(JsonNode? node, Uri origin)
        {
            if (node is JsonObject map)
            {
                if (map["$ref"] is { } reference)
                {
                    var uri = new Uri(origin, reference.GetValue<string>());
                    if (At(uri) is null) throw new InvalidOperationException("SchemaReferenceMissing");
                    var target = ById.Value[uri.GetLeftPart(UriPartial.Path)];
                    Include(target);
                    map["$ref"] = (uri == origin && uri.Fragment.Length != 0 ? "" : target.Name) + uri.Fragment;
                }
                foreach (var pair in map) Rewrite(pair.Value, origin);
            }
            else if (node is JsonArray array)
                foreach (var item in array) Rewrite(item, origin);
        }
    }
}
