using System.Text.Json.Nodes;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>Explicit local bindings only. No default variable names, environment
/// enumeration or serialization. Keep partial supplies covered on every failure path.</summary>
internal sealed class PlanSecretBindings
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
    private readonly HashSet<string> variables = new(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyDictionary<string, string> Values => values;
    internal IReadOnlySet<string> Variables => variables;

    internal static PlanSecretBindings Resolve(IEnumerable<JsonNode> documents, IEnumerable<string> mappings,
        List<string> resolved, bool forReplay = false)
    {
        var references = new HashSet<string>(StringComparer.Ordinal);
        foreach (var document in documents) CollectSecretKeys(document, references);
        if (references.Count > 1024) throw new InvalidDataException("CommandInputRejected");
        var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var binding in mappings)
        {
            var parts = binding.Split('=', 2);
            if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[1]) || parts[1].Contains('=') || parts[1].Contains('\0') ||
                !bindings.TryAdd(parts[0], parts[1]) || forReplay && SystemProcessLauncher.IsPlannerCredential(parts[1]))
                throw new InvalidDataException("SecretBindingInvalid");
            if (!references.Contains(parts[0])) throw new InvalidDataException("SecretBindingNotReferenced");
        }
        var result = new PlanSecretBindings();
        long secretCharacters = 0;
        foreach (var key in references)
        {
            if (!bindings.TryGetValue(key, out var variable))
                throw new InvalidDataException("SecretUnavailable");
            var supply = Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrEmpty(supply)) throw new InvalidDataException("SecretUnavailable");
            resolved.Add(supply);
            secretCharacters += supply.Length;
            if (secretCharacters > PersistenceRedactor.MaxSecretCharacters)
                throw new InvalidDataException("CommandInputRejected");
            result.values.Add(key, supply);
            result.variables.Add(variable);
        }
        return result;
    }

    private static void CollectSecretKeys(JsonNode? node, HashSet<string> keys)
    {
        if (node is JsonObject obj)
            foreach (var property in obj)
            {
                if (property.Key == "secretKey" && property.Value is JsonValue value && value.TryGetValue<string>(out var key)) keys.Add(key);
                else CollectSecretKeys(property.Value, keys);
            }
        else if (node is JsonArray array) foreach (var item in array) CollectSecretKeys(item, keys);
    }
}
