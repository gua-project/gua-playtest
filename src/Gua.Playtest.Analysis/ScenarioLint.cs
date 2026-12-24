using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

/// <summary>Read-only suggestions for an admitted Scenario. The caller owns
/// revalidation and any explicit decision to publish the proposed bytes.</summary>
public static class ScenarioLint
{
    public static LintResult Analyze(ValidatedFile scenario, ValidatedFile? environment = null,
        IReadOnlySet<string>? suppressed = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var doc = scenario.CopyJson();
        var env = environment?.CopyJson();
        if ((string?)doc["kind"] != "scenario" || env is not null && (string?)env["kind"] != "environment" ||
            suppressed?.Any(code => !AnalysisRules.IsLintRule(code)) == true)
            throw new ArgumentException();

        var findings = new Findings();
        var constraints = doc["constraints"]!;
        long limit = (long)constraints["maxDurationMilliseconds"]!;
        var deadline = new Location(scenario, "/constraints/maxDurationMilliseconds");
        if (env is not null && (long)env["limits"]!["maxDurationMilliseconds"]! < limit)
        {
            limit = (long)env["limits"]!["maxDurationMilliseconds"]!;
            deadline = new(environment!, "/limits/maxDurationMilliseconds", "environment");
        }

        foreach (var root in Condition.Roots(doc))
        {
            var earliest = Visit(root, null);
            // Preparation has a different origin. At the run limit a failure
            // or checkpoint fact can still be recorded, but success cannot win.
            if (root.Pointer != "/setup" && earliest.Hold is { } hold &&
                (earliest.Time > limit || earliest.Time == limit && root.Pointer == "/goal/success"))
                Warn("HoldExceedsDeadline", hold, deadline);
        }

        var duplicates = new List<int>();
        if (constraints["allowedActionIds"] is JsonArray actions)
        {
            var permitted = env?["permissions"]!["actionIds"]!.AsArray()
                .Select(a => (string)a!).ToHashSet(StringComparer.Ordinal);
            var seen = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < actions.Count; i++)
            {
                var id = (string)actions[i]!;
                var path = $"/constraints/allowedActionIds/{i}";
                if (!seen.TryAdd(id, path))
                {
                    if (Warn("DuplicateActionId", path, new(scenario, seen[id]))) duplicates.Add(i);
                }
                else if (permitted is not null && !permitted.Contains(id))
                    Warn("ActionNotPermitted", path, new(environment!, "/permissions/actionIds", "environment"));
                else if (id == "press_physical_key" && env is not null && !(bool)env["permissions"]!["rawInput"]!)
                    Warn("ActionNotPermitted", path, new(environment!, "/permissions/rawInput", "environment"));
            }
        }
        token.ThrowIfCancellationRequested();
        return LintResult.Propose(findings.Report(), scenario, doc, duplicates);

        bool Warn(string code, string path, Location? related)
        {
            if (suppressed?.Contains(code) == true) return false;
            findings.Add(code, "warning", new(scenario, path), related);
            return true;
        }

        (long Time, string? Hold) Visit(Condition node, NumericBounds? conjunction)
        {
            token.ThrowIfCancellationRequested();
            switch (node.Kind)
            {
                case "all" or "any":
                    bool all = node.Kind == "all";
                    var sameUnit = all ? conjunction ?? new NumericBounds() : null;
                    var siblings = new Dictionary<string, string>(StringComparer.Ordinal);
                    (long Time, string? Hold) result = (all ? 0 : long.MaxValue, null);
                    foreach (var child in node.Children())
                    {
                        var key = NumericBounds.Key(child.Node);
                        if (!siblings.TryAdd(key, child.Pointer))
                            Warn("DuplicateCondition", child.Pointer, new(scenario, siblings[key]));
                        var start = Visit(child, sameUnit);
                        if (all ? start.Time > result.Time : start.Time < result.Time) result = start;
                    }
                    // Resolve the outer conjunction after all its nested 'all'
                    // groups so a later singleton also constrains earlier witnesses.
                    if (sameUnit is not null && conjunction is null)
                        foreach (var (path, other) in sameUnit.Conflicts())
                            Warn("ConflictingBounds", path, other == path ? null : new(scenario, other));
                    return result;

                case "time":
                    var inner = Visit(node.Inner, null);
                    // within is an inclusive deadline for START, never for
                    // completion. Nested time nodes share the root origin.
                    if (node.Node["withinMilliseconds"] is { } within && inner.Time > Milliseconds(within))
                    {
                        if (inner.Hold is { } source)
                            Warn("HoldStartsTooLate", node.Pointer + "/withinMilliseconds", new(scenario, source));
                        return (long.MaxValue, null);
                    }
                    if (inner.Time == long.MaxValue || node.Node["forMilliseconds"] is not { } duration) return inner;
                    var delay = Milliseconds(duration);
                    return delay == 0 ? inner : (inner.Time + delay, node.Pointer + "/forMilliseconds");

                default:
                    conjunction?.Collect(node);
                    return (0, null);
            }
        }

        static long Milliseconds(JsonNode value) => ConditionStructure.ReadNonnegativeInteger(value, 86400000);
    }
}
