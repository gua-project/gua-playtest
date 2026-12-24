using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

public sealed partial class CatalogAnalyzer
{
    private sealed partial class Check
    {
        private void Allowed(ValidatedFile file, JsonArray ids, string path)
        {
            for (int i = 0; i < ids.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var id = (string)ids[i]!;
                var point = new Location(file, $"{path}/{i}");
                // The allow-list contains both UI operations and semantic IDs.
                if (catalog.operations.Contains(id) || catalog.actions?.ContainsKey(id) == true) matched++;
                else if (id == "press_physical_key") Unknown("CatalogUnsupported", point);
                else if (catalog.actions is null) Unknown("CatalogActionsUnknown", point);
                else Missing(point, id, catalog.actions.Keys.Concat(catalog.operations));
            }
        }

        private void Decision(ValidatedFile file, JsonObject decision)
        {
            if (decision["reads"] is JsonArray reads) Reads(file, reads, "/decision/reads");
            if (decision["condition"] is JsonObject condition) VisitCondition(file, new(condition, "/decision/condition"));
            if (decision["action"] is JsonObject action)
            {
                const string path = "/decision/action";
                switch ((string)action["kind"]!)
                {
                    case "semantic":
                        Semantic(file, action, path, "actionId", (string)action["operation"]!, action["secret"] is not null);
                        break;
                    case "ui":
                        var id = Selector(file, "ui", action["selector"]!, path + "/selector");
                        if (id is not null) Ui(file, id, (string)action["operation"]!, path + "/operation");
                        if (action["secret"] is not null) Unknown("CatalogSecretUnknown", new(file, path + "/secret"));
                        break;
                    default: Unknown("CatalogUnsupported", new(file, path + "/kind")); break;
                }
            }
            if (decision["segment"]?["inputs"] is not JsonArray inputs) return;
            for (int i = 0; i < inputs.Count; i++)
            {
                var input = inputs[i]!.AsObject();
                var path = $"/decision/segment/inputs/{i}";
                if ((int)input["kind"]! != 1) { Unknown("CatalogUnsupported", new(file, path + "/kind")); continue; }
                var operation = (int)input["operation"]! switch { 1 => "press", 2 => "set", _ => "release" };
                Semantic(file, input, path, "target", operation, (bool?)input["sensitive"] == true, timed: true);
            }
        }

        // Only inspect the Gua-owned, hash-checked Recording already admitted
        // by Core. Never reinterpret arbitrary argument names as document paths.
        private void Recording(ValidatedFile file, JsonArray steps)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var step = steps[i]!;
                var path = $"/steps/{i}";
                var sensitive = (bool)step["sensitive"]!;
                var action = (string)step["action"]!;
                // The wire format admits a generic operation and an open bag
                // even for UI steps. Only report fixed schema field names.
                // Gua also serializes zero scroll/key defaults on ordinary steps.
                foreach (var (field, value) in step.AsObject())
                {
                    bool unsupported = field switch
                    {
                        "arguments" when action != "game_input" => value is JsonObject { Count: > 0 },
                        "operation" => action != "game_input",
                        "value" => action is not ("set_value" or "set_checked" or "select" or "press_key"),
                        "deltaX" or "deltaY" or "scrollUnit" => action != "scroll" && (double)value! != 0,
                        "modifiers" => action != "press_key" && (double)value! != 0,
                        _ => false
                    };
                    if (unsupported) Unknown("CatalogUnsupported", new(file, path + "/" + field));
                }
                if (action == "game_input")
                {
                    var op = (string)step["operation"]! switch
                    {
                        "press_game_input_action" => "press", "set_game_input_action" => "set",
                        "release_game_input_action" => "release", _ => null
                    };
                    if (op is null) Unknown("CatalogUnsupported", new(file, path + "/operation"));
                    else
                    {
                        var arguments = step["arguments"]!.AsObject();
                        // Recording permits an open argument bag. Do not
                        // certify opaque host-specific fields or echo their keys.
                        if (arguments.Any(p => p.Key is not ("actionId" or "value")))
                            Unknown("CatalogUnsupported", new(file, path + "/arguments"));
                        Semantic(file, arguments, path + "/arguments", "actionId", op, sensitive);
                    }
                }
                else if (step["target"]?["id"] is { } id)
                {
                    var target = (string)id!;
                    if (!catalog.ui.ContainsKey(target)) Missing(new(file, path + "/target/id"), target, catalog.ui.Keys);
                    else Ui(file, target, action, path + "/action");
                    if (sensitive) Unknown("CatalogSecretUnknown", new(file, path + "/secretKey"));
                }
                else Unknown("CatalogSelectorUnknown", new(file, path));
            }
        }

        private void Ui(ValidatedFile file, string id, string operation, string pointer)
        {
            if (catalog.ui[id].Contains(operation)) matched++;
            else Missing(new(file, pointer), operation, catalog.ui[id]);
        }

        private void Semantic(ValidatedFile file, JsonObject args, string path, string idField, string operation,
            bool sensitive, bool timed = false)
        {
            token.ThrowIfCancellationRequested();
            var point = new Location(file, path + "/" + idField);
            if (args[idField]?.GetValueKind() != JsonValueKind.String || string.IsNullOrEmpty((string?)args[idField]))
            {
                Error("CatalogArgumentMissing", new(file, path));
                return;
            }
            var id = (string)args[idField]!;
            if (catalog.actions is null) { Unknown("CatalogActionsUnknown", point); return; }
            if (!catalog.actions.TryGetValue(id, out var action)) { Missing(point, id, catalog.actions.Keys); return; }

            var type = action.ArgumentType;
            var value = args["value"];
            var declared = timed ? (int?)args["semanticValueType"] : null;
            if (timed && (declared is not null || operation == "set" && type == "text") &&
                declared != (type switch { "button" => 1, "axis1d" => 2, "vector2" => 3, _ => 4 }))
                Error("CatalogArgumentType", new(file, declared is null ? path : path + "/semanticValueType"));
            else if (operation == "press" && type != "button" ||
                operation != "press" && type == "button" && !action.Holdable ||
                operation != "set" && (value is not null || sensitive))
                Error("CatalogOperationMismatch", point);
            else if (sensitive) Unknown("CatalogSecretUnknown", point);
            else if (operation != "set") matched++;
            else if (value is null) Error("CatalogArgumentMissing", new(file, path));
            else if (ArgumentError(action, value) is { } error) Error(error, new(file, path + "/value"));
            else matched++;
        }

        private static string? ArgumentError(DeclaredAction action, JsonNode value)
        {
            const string wrongType = "CatalogArgumentType", range = "CatalogArgumentRange";
            bool Outside(JsonNode number, SchemaBounds? bounds)
            {
                var x = (double)number;
                return !double.IsFinite(x) || x < (bounds?.Minimum ?? action.Range?.Minimum) ||
                    x > (bounds?.Maximum ?? action.Range?.Maximum);
            }
            switch (action.ArgumentType)
            {
                case "button": return value.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? null : wrongType;
                case "axis1d":
                    if (value.GetValueKind() != JsonValueKind.Number) return wrongType;
                    return Outside(value, action.Number) ? range : null;
                case "vector2":
                    if (value is not JsonObject vector) return wrongType;
                    if (vector["x"] is null || vector["y"] is null) return "CatalogArgumentMissing";
                    if (vector.Count != 2 || vector["x"]!.GetValueKind() != JsonValueKind.Number ||
                        vector["y"]!.GetValueKind() != JsonValueKind.Number) return wrongType;
                    return Outside(vector["x"]!, action.X) || Outside(vector["y"]!, action.Y) ? range : null;
                case "text":
                    if (value.GetValueKind() != JsonValueKind.String) return wrongType;
                    var length = ((string)value!).EnumerateRunes().Count();
                    return length < action.MinLength || length > (action.MaxLength ?? 40) ? range : null;
                default: return wrongType;
            }
        }
    }
}
