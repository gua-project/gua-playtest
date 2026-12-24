using System.Text.Json.Nodes;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class ScenarioLintTests : AnalysisFixture
{
    private static JsonObject Number(string op, string value, string type = "integer", string name = "PRIVATE") => new()
    {
        ["kind"] = "assertion", ["read"] = new JsonObject
        {
            ["target"] = new JsonObject { ["source"] = "world" }, ["region"] = "property",
            ["name"] = name, ["valueType"] = new JsonObject { ["type"] = type }
        },
        ["quantifier"] = "one", ["operator"] = op,
        ["expected"] = new JsonObject { ["type"] = type, ["value"] = JsonNode.Parse(value) }
    };

    private static JsonObject Group(string kind, params JsonNode[] children) => new()
    {
        ["kind"] = kind, ["conditions"] = new JsonArray(children.Select(c => c.DeepClone()).ToArray())
    };

    private static JsonObject Hold(JsonNode child, int duration, int? within = null)
    {
        var node = new JsonObject { ["kind"] = "time", ["forMilliseconds"] = duration, ["condition"] = child.DeepClone() };
        if (within.HasValue) node["withinMilliseconds"] = within;
        return node;
    }

    private string Goal(JsonNode condition, int duration = 5000)
    {
        var scenario = Scenario;
        scenario["goal"]!["success"] = condition.DeepClone();
        scenario["constraints"]!["maxDurationMilliseconds"] = duration;
        return Save("PRIVATE.json", scenario);
    }

    private Task<JsonNode> Lint(string path, string code = "LintClean", params string[] options) =>
        Check(code == "LintFailed" ? 2 : 0, code, ["lint", "--allow-root", Root, .. options, path]);

    [Theory]
    [InlineData("integer", "greaterThan", "1", "lessThan", "2", true)]
    [InlineData("number", "greaterThan", "1", "lessThan", "2", false)]
    [InlineData("number", "greaterThan", "1", "lessThan", "1.0000000000000002", true)]
    [InlineData("number", "greaterThan", "0", "lessThan", "5e-324", true)]
    [InlineData("number", "greaterThanOrEqual", "1.5", "lessThanOrEqual", "1.5", false)]
    [InlineData("number", "greaterThan", "1e308", "lessThanOrEqual", "1e308", true)]
    [InlineData("integer", "greaterThanOrEqual", "9007199254740991", "lessThanOrEqual", "9007199254740990", true)]
    [InlineData("integer", "equals", "1.00", "notEquals", "1e0", true)]
    [InlineData("number", "equals", "-0", "notEquals", "0", true)]
    [InlineData("integer", "lessThan", "2", "notEquals", "1", false)]
    public async Task SameUnitBoundsUseExactIntegerOrBinary64Domain(string type, string a, string x, string b, string y, bool conflict)
    {
        var path = Goal(Group("all", Number(a, x, type), Group("all", Number(b, y, type))));
        await Check(0, "Valid", ["validate", "--allow-root", Root, path]);
        var report = await Lint(path, conflict ? "LintWarnings" : "LintClean");
        if (!conflict) { Assert.Empty(report["diagnostics"]!.AsArray()); return; }
        var item = Diagnostic(report, "ConflictingBounds");
        Assert.Equal("warning", (string?)item["severity"]);
        Assert.Equal("/goal/success/conditions/1/conditions/0", (string?)item["pointer"]);
        Assert.Equal("/goal/success/conditions/0", (string?)item["related"]!["pointer"]);
        Assert.NotNull(item["start"]);
        Assert.NotNull(item["related"]!["end"]);
        Assert.NotEmpty(item["suggestions"]!.AsArray());
        await Lint(path, "LintFailed", "--fail-on-warning");
        await Lint(path, "LintClean", "--suppress", "ConflictingBounds", "--fail-on-warning");
    }

    [Fact]
    public async Task HistoryAlternativesDistinctObjectsAndThreeValuedQuantifiersRemainIndependent()
    {
        var a = Number("greaterThan", "5");
        var b = Number("lessThan", "4");
        await Lint(Goal(Group("any", a, b)));
        await Lint(Goal(Group("all", a, Group("any", b, Number("equals", "6")))));
        await Lint(Goal(Group("all", Hold(a, 50), Hold(b, 100))));
        await Lint(Goal(Group("all", a, Hold(b, 0, 10))));
        await Lint(Goal(Group("all", a, Number("lessThan", "4", name: "other"))));
        var within = await Lint(Goal(Hold(Group("all", a, b), 50)), "LintWarnings");
        Diagnostic(within, "ConflictingBounds");
        var separate = Scenario;
        separate["goal"]!["success"] = a.DeepClone();
        separate["goal"]!["failure"] = b.DeepClone();
        separate["setup"] = b.DeepClone();
        separate["checkpoints"] = new JsonArray(new JsonObject { ["id"] = "x", ["name"] = "PRIVATE", ["condition"] = b.DeepClone() });
        await Lint(Save("independent.json", separate));

        foreach (var leaf in new[] { a, b })
        {
            leaf["read"]!["target"] = JsonNode.Parse("""{"source":"object","selector":{"kind":{"value":"enemy"}}}""");
            leaf["read"]!["region"] = "observe";
            leaf["quantifier"] = "any";
        }
        await Lint(Goal(Group("all", a, b)));
        a["quantifier"] = "none";
        await Lint(Goal(Group("all", a, b)));
        b["quantifier"] = "none";
        await Lint(Goal(Group("all", a, b)));
        a["quantifier"] = "one";
        b["quantifier"] = "one";
        Diagnostic(await Lint(Goal(Group("all", a, b)), "LintWarnings"), "ConflictingBounds");
        a["read"]!["target"]!["selector"]!["kind"]!["value"] = "npc";
        await Lint(Goal(Group("all", a, b)));
    }

    [Fact]
    public async Task AnyNeedsItsOwnWitnessInsideTheSharedBoundsInEitherOrder()
    {
        var a = Number("greaterThan", "5");
        var b = Number("lessThan", "4");
        var c = Number("greaterThanOrEqual", "0");
        foreach (var leaf in new[] { a, b, c })
        {
            leaf["read"]!["target"] = JsonNode.Parse("""{"source":"object","selector":{"kind":{"value":"enemy"}}}""");
            leaf["read"]!["region"] = "observe";
            leaf["quantifier"] = "any";
        }
        // Two different enemies can supply independent witnesses.
        await Lint(Goal(Group("all", a, b)));
        c["quantifier"] = "all";
        await Lint(Goal(Group("all", a, c, b)));
        c["quantifier"] = "one";
        Diagnostic(await Lint(Goal(Group("all", a, b, c)), "LintWarnings"), "ConflictingBounds");
        foreach (var shared in new[] { "one", "all" })
        {
            a["quantifier"] = shared;
            foreach (var group in new[] { Group("all", a, b), Group("all", b, Group("all", a)) })
            {
                var d = Diagnostic(await Lint(Goal(group), "LintWarnings"), "ConflictingBounds");
                Assert.NotNull(d["related"]);
                Assert.NotEqual((string?)d["pointer"], (string?)d["related"]!["pointer"]);
            }
            await Lint(Goal(Group("all", a, Hold(b, 1))));
            await Lint(Goal(Group("any", a, b)));
        }
        // A single existential exclusion must not narrow any other witness.
        a["quantifier"] = "any";
        a["operator"] = "notEquals";
        b["operator"] = "equals";
        b["expected"]!["value"] = 5;
        c["quantifier"] = "all";
        await Lint(Goal(Group("all", a, b, c)));
        c["operator"] = "equals";
        c["expected"]!["value"] = 5;
        Diagnostic(await Lint(Goal(Group("all", a, b, c)), "LintWarnings"), "ConflictingBounds");
    }

    [Theory]
    [InlineData("ui")]
    [InlineData("object")]
    public async Task ExplicitSelectorDefaultsDenoteTheSameNumericSubject(string source)
    {
        var a = Number("greaterThan", "5");
        var b = Number("lessThan", "4");
        foreach (var leaf in new[] { a, b })
        {
            leaf["read"]!["region"] = "observe";
            leaf["read"]!["target"] = JsonNode.Parse("""
                {"source":"object","selector":{"id":{"value":"enemy"},"scope":{"parentId":"room"}}}
                """)!;
            leaf["read"]!["target"]!["source"] = source;
        }
        var selector = b["read"]!["target"]!["selector"]!;
        selector["id"]!["match"] = "exact";
        selector["scope"]!["directChild"] = false;
        var file = Goal(Group("all", a, b));
        var bytes = File.ReadAllBytes(file);
        Diagnostic(await Lint(file, "LintWarnings", "--fix"), "ConflictingBounds");
        Assert.Equal(bytes, File.ReadAllBytes(file));
        a["quantifier"] = "any";
        b["quantifier"] = "any";
        Diagnostic(await Lint(Goal(Group("all", a, b)), "LintWarnings"), "ConflictingBounds");
        selector["id"]!["match"] = "contains";
        await Lint(Goal(Group("all", a, b)));
        a["read"]!["target"]!["selector"]!["id"]!["match"] = "contains";
        await Lint(Goal(Group("all", a, b)));
        a["read"]!["target"]!["selector"]!["id"]!["match"] = "exact";
        selector["id"]!["match"] = "exact";
        selector["scope"]!["directChild"] = true;
        await Lint(Goal(Group("all", a, b)));
        if (source == "object")
        {
            a["quantifier"] = "one";
            b["quantifier"] = "one";
            a["read"]!["target"]!["selector"] = JsonNode.Parse("""{"near":{"relativeToObjectId":"base","maxDistance":4},"limit":1}""");
            b["read"]!["target"]!["selector"] = JsonNode.Parse("""{"near":{"relativeToObjectId":"base","maxDistance":4},"limit":1.0}""");
            Diagnostic(await Lint(Goal(Group("all", a, b)), "LintWarnings"), "ConflictingBounds");
        }
    }

    [Fact]
    public async Task SelectorNumberSpellingsAreComparedWithoutRoundingStateIntegers()
    {
        foreach (var (near, first, second, same) in new[]
        {
            (true, "4", "4.0", true), (true, "4", "4e0", true), (true, "-0.0", "0", true),
            (true, "4", "4.1", false), (true, "1e308", "10e307", true),
            (false, "4", "4.0", true), (false, "4", "4e0", true), (false, "4.5", "45e-1", true),
            (false, "4", "\"4\"", false), (false, "4", "4.1", false),
            (false, "9007199254740992", "9007199254740993", false),
            (false, "18446744073709551615", "18446744073709551614", false),
            (false, "9007199254740993", "90071992547409930e-1", true)
        })
        {
            var a = Number("greaterThan", "5");
            var b = Number("lessThan", "4");
            foreach (var (leaf, token) in new[] { (a, first), (b, second) })
            {
                var selector = near
                    ? new JsonObject { ["near"] = new JsonObject { ["relativeToObjectId"] = "base", ["maxDistance"] = JsonNode.Parse(token) } }
                    : new JsonObject { ["state"] = new JsonObject { ["key"] = "level", ["value"] = JsonNode.Parse(token) } };
                leaf["read"]!["region"] = "observe";
                leaf["read"]!["target"] = new JsonObject { ["source"] = "object", ["selector"] = selector };
            }
            var report = await Lint(Goal(Group("all", a, b)), same ? "LintWarnings" : "LintClean");
            if (same) Diagnostic(report, "ConflictingBounds");

            // Structural duplicate diagnostics still preserve original numeric tokens.
            b["operator"] = "greaterThan";
            b["expected"]!["value"] = 5;
            await Lint(Goal(Group("all", a, b)));
        }
    }

    [Fact]
    public async Task QuantifiedCollectionCountsAndTargetCountsAreDifferentSubjects()
    {
        var count = JsonNode.Parse("""
            {"kind":"assertion","read":{"target":{"source":"world"},"region":"property","name":"items",
             "valueType":{"type":"list","elementType":"string"}},"quantifier":"one",
             "operator":"countLessThan","expected":{"type":"integer","value":2}}
            """)!;
        var targets = JsonNode.Parse("""{"kind":"targets","target":{"source":"world"},"operator":"countGreaterThan","count":2}""")!;
        await Lint(Goal(Group("all", count, targets)));
        var other = count.DeepClone();
        other["operator"] = "countGreaterThanOrEqual";
        Diagnostic(await Lint(Goal(Group("all", count, other)), "LintWarnings"), "ConflictingBounds");
        var approximate = Number("approximatelyEquals", "2", "number");
        approximate["tolerance"] = 0.5;
        await Lint(Goal(Group("all", approximate, Number("equals", "2.5", "number"))));
        Diagnostic(await Lint(Goal(Group("all", approximate, Number("equals", "3", "number"))), "LintWarnings"), "ConflictingBounds");
        Diagnostic(await Lint(Goal(Group("all", approximate, Number("greaterThan", "2.5", "number"))), "LintWarnings"), "ConflictingBounds");
        Diagnostic(await Lint(Goal(Group("all", approximate, Number("lessThan", "1.5", "number"))), "LintWarnings"), "ConflictingBounds");
        // abs(-1e-20 - 2) rounds to 2 on the actual binary64 comparison.
        approximate["tolerance"] = 2;
        await Lint(Goal(Group("all", approximate, Number("equals", "-1e-20", "number"))));
        await Lint(Goal(Group("all", approximate, Number("lessThan", "0", "number"))));
        var large = Number("approximatelyEquals", "1e308", "number");
        large["tolerance"] = 1e308;
        await Lint(Goal(Group("all", large, Number("equals", "1.7e308", "number"))));
        Diagnostic(await Lint(Goal(Group("all", large, Number("equals", "-1e308", "number"))), "LintWarnings"), "ConflictingBounds");
    }

    [Fact]
    public async Task DurationsUseInclusiveStartDeadlineAndEarliestPossibleRoute()
    {
        var condition = Number("equals", "1");
        await Lint(Goal(Hold(condition, 2000, 500), 2001));
        await Lint(Goal(Hold(condition, 2000, 5000), 6000));
        await Lint(Goal(Hold(Hold(condition, 2000), 200, 2000), 2201));
        var tooLate = Goal(Hold(Hold(condition, 2000), 200, 1999));
        var late = await Lint(tooLate, "LintWarnings");
        await Lint(tooLate, "LintClean", "--suppress", "HoldStartsTooLate", "--fail-on-warning");
        var start = Diagnostic(late, "HoldStartsTooLate");
        Assert.Equal("/goal/success/withinMilliseconds", (string?)start["pointer"]);
        Assert.Equal("/goal/success/condition/forMilliseconds", (string?)start["related"]!["pointer"]);
        var equal = await Lint(Goal(Hold(Hold(condition, 2000), 200, 2000), 2200), "LintWarnings");
        Assert.Equal("/constraints/maxDurationMilliseconds", (string?)Diagnostic(equal, "HoldExceedsDeadline")["related"]!["pointer"]);
        await Lint(Goal(Group("any", Hold(condition, 5000), Hold(condition, 4999))));
        await Lint(Goal(Hold(Group("any", Hold(condition, 4000), Hold(condition, 200)), 300, 200)));
        await Lint(Goal(Group("all", Hold(condition, 4000), Hold(condition, 3000))));
        var all = await Lint(Goal(Group("all", Hold(condition, 5000), Hold(condition, 3000))), "LintWarnings");
        Diagnostic(all, "HoldExceedsDeadline");
        var doc = Scenario;
        doc["constraints"]!["maxDurationMilliseconds"] = 1000;
        doc["setup"] = Hold(condition, 2000);
        doc["goal"]!["failure"] = Hold(condition, 1000);
        await Lint(Save("scope.json", doc));
    }

    [Fact]
    public async Task EnvironmentMustBeExplicitAndDoesNotImplyAllPathsAreBlocked()
    {
        var doc = Scenario;
        doc["goal"]!["success"] = Hold(Number("equals", "0"), 2000);
        doc["constraints"]!["allowedActionIds"] = new JsonArray("purchase", "PRIVATE");
        var path = Save("scenario.json", doc);
        var environment = EnvironmentFile;
        environment["limits"]!["maxDurationMilliseconds"] = 1999;
        var envPath = Save("environment.json", environment);
        await Lint(path);
        var report = await Lint(path, "LintWarnings", "--environment", envPath);
        Assert.Equal(2, (int)report["count"]!);
        var action = Diagnostic(report, "ActionNotPermitted");
        Assert.Equal("/constraints/allowedActionIds/1", (string?)action["pointer"]);
        Assert.Equal("environment", (string?)action["related"]!["documentId"]);
        Assert.Equal("/permissions/actionIds", (string?)action["related"]!["pointer"]);
        Assert.Equal("/limits/maxDurationMilliseconds", (string?)Diagnostic(report, "HoldExceedsDeadline")["related"]!["pointer"]);
        var text = await Invoke(["lint", "--allow-root", Root, "--environment", envPath, path]);
        Assert.Contains("warning ActionNotPermitted", text.Error);
        Assert.Contains("see environment:", text.Error);
        Assert.DoesNotContain("PRIVATE", text.Error + text.Output);
        await Lint(path, "LintClean", "--environment", envPath, "--suppress", "ActionNotPermitted", "--suppress", "HoldExceedsDeadline");
        await Check(2, "EnvironmentRequired", ["lint", "--environment", path, "--allow-root", Root, path]);
        doc["constraints"]!["allowedActionIds"] = new JsonArray("press_physical_key");
        environment["permissions"]!["actionIds"] = new JsonArray("press_physical_key");
        environment["limits"]!["maxDurationMilliseconds"] = 30000;
        var raw = await Lint(Save("raw.json", doc), "LintWarnings", "--environment", Save("raw-env.json", environment));
        Assert.Equal("/permissions/rawInput", (string?)Diagnostic(raw, "ActionNotPermitted")["related"]!["pointer"]);
        environment["permissions"]!["rawInput"] = true;
        await Lint(Save("raw.json", doc), "LintClean", "--environment", Save("raw-env.json", environment));
    }

    [Fact]
    public async Task DuplicateIsAdvisoryAndNoGoalEditIsAllowedEvenWithFix()
    {
        var leaf = Number("equals", "42");
        var other = new JsonObject(leaf.Reverse().Select(pair =>
            new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value?.DeepClone())));
        var path = Goal(Group("any", leaf, other));
        var bytes = File.ReadAllBytes(path);
        var result = await Lint(path, "LintFailed", "--fix", "--fail-on-warning");
        Diagnostic(result, "DuplicateCondition");
        Assert.Empty(result["fixes"]!.AsArray());
        Assert.Equal(bytes, File.ReadAllBytes(path));
        await Lint(path, "LintClean", "--suppress", "DuplicateCondition");
        await Check(0, "DiagnosticExplained", ["explain", "DuplicateCondition"]);
        await Check(2, "InvalidAnalysisArguments", ["lint", "--allow-root", Root, "--suppress", "Typo", path]);
        await Check(2, "InvalidAnalysisArguments", ["lint", "--allow-root", Root, "--fix", "--fix", path]);
        await Check(2, "ScenarioRequired", ["lint", "--allow-root", Root, Save("env.json", EnvironmentFile)]);
    }
}
