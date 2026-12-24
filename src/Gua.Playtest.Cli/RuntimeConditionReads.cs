using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

internal enum RuntimeReadLane { Observe, SingleClick, FixedClicks, ScriptedExplore, Replay }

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
    private static bool Scalar(JsonObject read) =>
        read["valueType"]?["type"]?.GetValue<string>() is "bool" or "integer" or "number" or "string";

    internal static bool Supported(JsonObject read) => Scalar(read) ||
        read["valueType"]?["type"]?.GetValue<string>() is "list" or "set" &&
        read["valueType"]?["elementType"]?.GetValue<string>() is "bool" or "integer" or "number" or "string";

    internal static bool Permitted(ScenarioDocument scenario, EnvironmentDocument environment, RuntimeReadLane lane,
        ReplayPlanDocument? plan = null, IReadOnlyList<JsonObject>? progressReads = null)
    {
        bool sequence = lane == RuntimeReadLane.FixedClicks;
        bool scripted = lane == RuntimeReadLane.ScriptedExplore;
        bool fixedInput = sequence || lane == RuntimeReadLane.SingleClick;
        if (fixedInput && scenario.Goal.Failure is not null) return false;
        var reads = new List<JsonObject>();
        var checkpointReads = new List<JsonObject>();
        // Preserve the existing ceiling for Goal, Setup and Plan. Each extra
        // distinct Scenario read occupies one more slot at that boundary.
        bool Fits() => reads.Count + checkpointReads.Count(point =>
            !reads.Any(existing => JsonNode.DeepEquals(existing, point))) <= environment.Limits.MaxObservationNodes;
        bool Bind(JsonObject condition, bool setup, bool requiresHistory = false, bool checkpoint = false)
        {
            var kind = condition["kind"]!.GetValue<string>();
            if (!checkpoint && sequence && kind is not ("all" or "assertion")) return false;
            if (!checkpoint && lane == RuntimeReadLane.SingleClick &&
                (setup ? kind is not ("all" or "any" or "assertion") : kind != "assertion")) return false;
            switch (kind)
            {
                case "all" or "any":
                    return condition["conditions"]!.AsArray().All(child => Bind(child!.AsObject(), setup, requiresHistory, checkpoint));
                case "time" when !setup:
                    bool positiveHold = condition["forMilliseconds"] is { } hold && ConditionStructure.ReadNonnegativeInteger(hold, 86400000) > 0;
                    return Bind(condition["condition"]!.AsObject(), false, requiresHistory || positiveHold, checkpoint);
                case "assertion" or "targets":
                    var read = Read(condition);
                    if (!checkpoint && lane == RuntimeReadLane.SingleClick && !setup && !Scalar(read)) return false;
                    if (condition["target"] is not null && read["target"]!["source"]!.GetValue<string>() is not ("ui" or "object"))
                        return false;
                    // Only World properties carry a registration and a complete
                    // change cursor independent of selector membership.
                    if (requiresHistory && !WorldProperty(read)) return false;
                    if (!checkpoint) reads.Add(read);
                    else if (!checkpointReads.Any(existing => JsonNode.DeepEquals(existing, read))) checkpointReads.Add(read);
                    return Supported(read) && environment.Permissions.Reads.Any(allowed => JsonNode.DeepEquals(allowed, read));
                default:
                    return false;
            }
        }

        if (scenario.Goal.Success is { } success ? !Bind(success, false) : !scripted) return false;
        if (scenario.Goal.Failure is { } failure && !Bind(failure, false)) return false;
        foreach (var point in scenario.Checkpoints ?? [])
            if (!Bind(point.Condition, false, checkpoint: true)) return false;
        foreach (var read in progressReads ?? [])
        {
            if (!scripted || !environment.Permissions.Reads.Any(allowed => JsonNode.DeepEquals(allowed, read))) return false;
            if (!checkpointReads.Any(existing => JsonNode.DeepEquals(existing, read))) checkpointReads.Add(read);
        }
        var runningLeaves = reads.Count;
        if (scenario.Setup is { } initial && !Bind(initial, true) ||
            plan?.Initial is { } start && !Bind(start, false)) return false;
        if (!Fits()) return false;
        if (plan is not null)
        {
            // Scenario conditions stay active across every reached Plan boundary.
            // Setup and Plan.initial only occupy the certified unit.
            foreach (var point in plan.Checkpoints)
            {
                reads.RemoveRange(runningLeaves, reads.Count - runningLeaves);
                if (!Bind(point.Condition, false) || !Fits()) return false;
            }
        }
        var allReads = reads.Concat(checkpointReads);
        if (scripted && (environment.Profile != "Player" || !allReads.All(ScriptedUiExplore.PublicUiReadAllowed)))
            throw new InvalidDataException("ScriptedExplorePublicUiRequired");
        return !sequence || allReads.All(UiPoint);
    }
}
