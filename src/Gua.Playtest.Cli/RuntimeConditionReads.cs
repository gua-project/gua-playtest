using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

/// <summary>Bind each leaf to an exact Environment read before acquiring a host. The same
/// binding is used to issue the prepared leaf requests. No implicit query permission.</summary>
internal static class RuntimeConditionReads
{
    internal static JsonObject Read(JsonObject leaf) => leaf["read"] is JsonObject read ? read : new()
    {
        ["target"] = leaf["target"]!.DeepClone(), ["region"] = "standard",
        ["field"] = "id", ["valueType"] = new JsonObject { ["type"] = "string" }
    };

    internal static bool UiPoint(JsonObject read) =>
        read["target"]?["source"]?.GetValue<string>() == "ui" && read["region"]?.GetValue<string>() == "standard";

    internal static bool WorldProperty(JsonObject read) =>
        read["target"]?["source"]?.GetValue<string>() == "world" && read["region"]?.GetValue<string>() == "property";

    // No approved enum catalog input exists on these commands.
    internal static bool Supported(JsonObject read) =>
        read["valueType"]?["type"]?.GetValue<string>() is "bool" or "integer" or "number" or "string" ||
        read["valueType"]?["type"]?.GetValue<string>() is "list" or "set" &&
        read["valueType"]?["elementType"]?.GetValue<string>() is "bool" or "integer" or "number" or "string";

    internal static bool Permitted(ScenarioDocument scenario, EnvironmentDocument environment, bool sequence, bool scripted)
    {
        var reads = new List<JsonObject>();
        bool Bind(JsonObject condition, bool setup, bool requiresHistory = false)
        {
            switch (condition["kind"]!.GetValue<string>())
            {
                case "all" or "any":
                    return condition["conditions"]!.AsArray().All(child => Bind(child!.AsObject(), setup, requiresHistory));
                case "time" when !setup:
                    bool positiveHold = condition["forMilliseconds"] is { } hold && ConditionStructure.ReadNonnegativeInteger(hold, 86400000) > 0;
                    return Bind(condition["condition"]!.AsObject(), false, requiresHistory || positiveHold);
                case "assertion" or "targets":
                    var read = Read(condition);
                    if (condition["target"] is not null && read["target"]!["source"]!.GetValue<string>() is not ("ui" or "object"))
                        return false;
                    // Only World properties carry a registration and a complete
                    // change cursor independent of selector membership.
                    if (requiresHistory && !WorldProperty(read)) return false;
                    reads.Add(read);
                    return Supported(read) && environment.Permissions.Reads.Any(allowed => JsonNode.DeepEquals(allowed, read));
                default:
                    return false;
            }
        }

        if (scenario.Goal.Success is { } success ? !Bind(success, false) : !scripted) return false;
        if (scenario.Goal.Failure is { } failure && !Bind(failure, false) ||
            scenario.Setup is { } initial && !Bind(initial, true)) return false;
        if (scripted && (environment.Profile != "Player" || !reads.All(ScriptedUiExplore.PublicUiReadAllowed)))
            throw new InvalidDataException("ScriptedExplorePublicUiRequired");
        return reads.Count <= environment.Limits.MaxObservationNodes && (!sequence || reads.All(UiPoint));
    }
}
