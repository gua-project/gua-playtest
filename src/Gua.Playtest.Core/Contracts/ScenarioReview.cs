using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.Core.Contracts;

/// <summary>Plain text for local review. Accepts the four display fields only, including redacted copies.</summary>
public sealed record ScenarioReview(string ScenarioName, string? ScenarioDescription, string GoalName, string? GoalDescription)
{
    public static ScenarioReview Create(string? name, string? description, string? goalName, string? goalDescription)
        => new(ScenarioNameOrDefault(name), ValidDescription(description) ? description : null,
            IsValidLabel(goalName) ? goalName! : "最終目標", ValidDescription(goalDescription) ? goalDescription : null);

    // Legacy v1 Scenario names keep their original wire constraints and source hashes.
    public static string ScenarioNameOrDefault(string? name) => ValidText(name, 4096, false) ? name! : "シナリオ";
    /// <summary>Single-line Goal and Checkpoint titles, including labels after transport redaction.</summary>
    public static bool IsValidLabel(string? value) => ValidText(value, 128, false);
    internal static bool ValidDescription(string? value) => ValidText(value, 4096, true);

    private static bool ValidText(string? value, int limit, bool multiline)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2 * limit) return false;
        bool hasText = false;
        var remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (--limit < 0 || Rune.DecodeFromUtf16(remaining, out var rune, out int consumed) != OperationStatus.Done)
                return false;
            remaining = remaining[consumed..];
            if (multiline && rune.Value == '\n') continue;
            if (rune.Value is < 32 or >= 127 and <= 159 or 0x2028 or 0x2029) return false;
            // ECMAScript includes the zero width no-break space in \s, .NET does not.
            if (rune.Value != 0xfeff && !Rune.IsWhiteSpace(rune)) hasText = true;
        }
        return hasText;
    }
}

/// <summary>Use only contract field names and numeric positions in diagnostics, never user data.</summary>
internal static class ScenarioFields
{
    public static void Validate(JsonObject document, bool plannerInput)
    {
        if (!plannerInput)
        {
            Description(document, "");
            if (document["goal"] is JsonObject goal)
            {
                if (goal.ContainsKey("name")) Name(goal, "/goal");
                Description(goal, "/goal");
            }
        }
        if (!document.ContainsKey("checkpoints")) return;
        if (document["checkpoints"] is not JsonArray points)
            throw new ContractException("CheckpointArrayRequired", "/checkpoints");
        if (points.Count > 100) throw new ContractException("CheckpointLimitExceeded", "/checkpoints");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int index = 0; index < points.Count; index++)
        {
            string path = FormattableString.Invariant($"/checkpoints/{index}");
            if (points[index] is not JsonObject point) throw new ContractException("CheckpointObjectRequired", path);
            var id = Text(point, "id", path);
            if (id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0]) ||
                !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                throw new ContractException("CheckpointIdInvalid", path + "/id");
            if (!ids.Add(id)) throw new ContractException("DuplicateCheckpointId", path + "/id");
            Name(point, path);
            if (plannerInput) continue; // The closed Planner schema permits only id and name.
            Description(point, path);
            foreach (var flag in new[] { "exposeToPlanner", "useForStagnation" })
                if (point.ContainsKey(flag) && point[flag]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ContractException("CheckpointBooleanRequired", path + "/" + flag);
            if (point["condition"] is not JsonObject) throw new ContractException("CheckpointConditionInvalid", path + "/condition");
            if (point.Any(pair => pair.Key is not ("id" or "name" or "description" or "condition" or "exposeToPlanner" or "useForStagnation")))
                throw new ContractException("CheckpointFieldUnknown", path);
        }
    }

    private static string Text(JsonObject map, string field, string path)
    {
        try
        {
            var text = ContractSemantics.Text(map, field);
            Assertions.ValueReader.CheckUnicode(text);
            return text;
        }
        catch (Exception e) when (e is InvalidOperationException or ContractException)
        { throw new ContractException("UnicodeInvalid", path + "/" + field); }
    }

    private static void Name(JsonObject map, string path)
    {
        if (!ScenarioReview.IsValidLabel(Text(map, "name", path)))
            throw new ContractException("DisplayNameInvalid", path + "/name");
    }

    private static void Description(JsonObject map, string path)
    {
        if (map.ContainsKey("description") && !ScenarioReview.ValidDescription(Text(map, "description", path)))
            throw new ContractException("DescriptionInvalid", path + "/description");
    }

    // The exact-number pass, schema failure localization and static semantics all use the same locations.
    public static void VisitConditions(JsonObject scenario, Action<JsonObject> visit)
    {
        if (scenario["checkpoints"] is not JsonArray points) return;
        for (int index = 0; index < points.Count; index++)
        {
            try { visit(points[index]!["condition"]!.AsObject()); }
            catch (Exception e) when (Assertions.ValueReader.IsValueException(e))
            {
                string code = e is ContractException { Code: not "SchemaInvalid" } error ? error.Code : "CheckpointConditionInvalid";
                throw new ContractException(code, FormattableString.Invariant($"/checkpoints/{index}/condition"));
            }
        }
    }
}
