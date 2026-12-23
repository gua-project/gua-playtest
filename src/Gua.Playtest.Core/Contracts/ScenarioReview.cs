using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Pointer;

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
    public static void Validate(JsonObject document, bool plannerInput, DiagnosticCollector? diagnostics = null)
    {
        bool invalid = false;
        void Reject(string code, string path, JsonPointer? location = null, bool key = false)
        {
            var error = new ContractException(code, path);
            if (diagnostics is null) throw error;
            invalid = true;
            diagnostics.Remember(error);
            diagnostics.Add(code, path, location: location, key: key);
        }

        string? Text(JsonObject map, string field, string path)
        {
            try
            {
                var text = ContractSemantics.Text(map, field);
                Assertions.ValueReader.CheckUnicode(text);
                return text;
            }
            catch (Exception e) when (e is InvalidOperationException or ContractException)
            {
                Reject("UnicodeInvalid", path + "/" + field);
                return null;
            }
        }

        void Name(JsonObject map, string path)
        {
            if (Text(map, "name", path) is { } name && !ScenarioReview.IsValidLabel(name))
                Reject("DisplayNameInvalid", path + "/name", map.ContainsKey("name") ? null : JsonPointer.Parse(path));
        }

        void Description(JsonObject map, string path)
        {
            if (map.ContainsKey("description") && Text(map, "description", path) is { } text && !ScenarioReview.ValidDescription(text))
                Reject("DescriptionInvalid", path + "/description");
        }

        if (!plannerInput)
        {
            Description(document, "");
            if (document["goal"] is JsonObject goal)
            {
                if (goal.ContainsKey("name")) Name(goal, "/goal");
                Description(goal, "/goal");
            }
        }
        if (document.ContainsKey("checkpoints"))
        {
            if (document["checkpoints"] is not JsonArray points) Reject("CheckpointArrayRequired", "/checkpoints");
            else if (points.Count > 100) Reject("CheckpointLimitExceeded", "/checkpoints");
            else CheckPoints(points);
        }
        // Invalid metadata can leave conditions absent. Stop before walking them.
        if (invalid) diagnostics!.ThrowIfInvalid();

        void CheckPoints(JsonArray points)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < points.Count; index++)
            {
                string path = FormattableString.Invariant($"/checkpoints/{index}");
                if (points[index] is not JsonObject point) { Reject("CheckpointObjectRequired", path); continue; }
                if (Text(point, "id", path) is { } id)
                {
                    if (id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0]) ||
                        !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
                        Reject("CheckpointIdInvalid", path + "/id", point.ContainsKey("id") ? null : JsonPointer.Parse(path));
                    else if (!ids.Add(id)) Reject("DuplicateCheckpointId", path + "/id");
                }
                Name(point, path);
                if (plannerInput) continue; // The closed Planner schema permits only id and name.
                Description(point, path);
                foreach (var flag in new[] { "exposeToPlanner", "useForStagnation" })
                    if (point.ContainsKey(flag) && point[flag]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                        Reject("CheckpointBooleanRequired", path + "/" + flag);
                if (point["condition"] is not JsonObject)
                    Reject("CheckpointConditionInvalid", path + "/condition", point.ContainsKey("condition") ? null : JsonPointer.Parse(path));
                foreach (var pair in point)
                    if (pair.Key is not ("id" or "name" or "description" or "condition" or "exposeToPlanner" or "useForStagnation"))
                        Reject("CheckpointFieldUnknown", path, JsonPointer.Parse(path).Combine(pair.Key), key: true);
            }
        }
    }

    internal static ContractException ConditionError(Exception error, string path) =>
        new(error is ContractException { Code: not "SchemaInvalid" } e ? e.Code : "CheckpointConditionInvalid", path);

    // The exact-number pass, schema failure localization and static semantics all use the same locations.
    public static void VisitConditions(JsonObject scenario, Action<JsonObject> visit, DiagnosticCollector? diagnostics = null)
    {
        if (scenario["checkpoints"] is not JsonArray points) return;
        for (int index = 0; index < points.Count; index++)
        {
            string path = FormattableString.Invariant($"/checkpoints/{index}/condition");
            if (diagnostics is not null) diagnostics.CheckpointPointer = path;
            try { visit(points[index]!["condition"]!.AsObject()); }
            catch (Exception e) when (Assertions.ValueReader.IsValueException(e))
            {
                var error = ConditionError(e, path);
                if (diagnostics is null) throw error;
                diagnostics.Remember(error);
                diagnostics.Add(error.Code, path);
            }
            finally { if (diagnostics is not null) diagnostics.CheckpointPointer = null; }
        }
    }
}
