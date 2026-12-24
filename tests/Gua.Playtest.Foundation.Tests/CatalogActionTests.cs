using System.Text.Json.Nodes;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CatalogActionTests : AnalysisFixture
{
    private string Definitions()
    {
        var doc = Shop;
        foreach (var action in new[]
        {
            """{"id":"jump","argumentType":"button","range":null,"holdable":false,"risk":"safe","requiresConfirmation":false}""",
            """{"id":"speed","argumentType":"axis1d","range":{"minimum":-1,"maximum":1},"number":{"minimum":null,"maximum":0.8},"holdable":false,"risk":"safe","requiresConfirmation":false}""",
            """{"id":"say","argumentType":"text","range":null,"minLength":1,"maxLength":2,"holdable":false,"risk":"caution","requiresConfirmation":true}"""
        }) doc["declaredActions"]!.AsArray().Add(JsonNode.Parse(action));
        return Save("actions.json", doc);
    }

    [Theory]
    [InlineData("guard", "set", "true", null)]
    [InlineData("guard", "set", "1", "CatalogArgumentType")]
    [InlineData("guard", "release", null, null)]
    [InlineData("jump", "press", null, null)]
    [InlineData("jump", "set", "true", "CatalogOperationMismatch")]
    [InlineData("jump", "release", null, "CatalogOperationMismatch")]
    [InlineData("speed", "press", null, "CatalogOperationMismatch")]
    [InlineData("speed", "set", "-1", null)]
    [InlineData("speed", "set", "0.8", null)]
    [InlineData("speed", "set", "0.81", "CatalogArgumentRange")]
    [InlineData("speed", "set", "-1.001", "CatalogArgumentRange")]
    [InlineData("speed", "set", "\"0.1\"", "CatalogArgumentType")]
    [InlineData("spead", "set", "0.2", "CatalogIdMissing")]
    [InlineData("move", "set", "{\"x\":-0.5,\"y\":0.75}", null)]
    [InlineData("move", "set", "{\"x\":-0.51,\"y\":0}", "CatalogArgumentRange")]
    [InlineData("move", "set", "{\"x\":0,\"y\":0.76}", "CatalogArgumentRange")]
    [InlineData("move", "set", "{\"x\":1.01,\"y\":0}", "CatalogArgumentRange")]
    [InlineData("move", "set", "false", "CatalogArgumentType")]
    [InlineData("say", "set", "\"😀あ\"", null)]
    [InlineData("say", "set", "\"PRIVATE\"", "CatalogArgumentRange")]
    [InlineData("say", "set", "\"\"", "CatalogArgumentRange")]
    public async Task PublicArgumentConstraintsMatchScalarAndVectorShapes(string id, string op, string? value, string? error)
    {
        var action = new JsonObject { ["kind"] = "semantic", ["actionId"] = id, ["operation"] = op };
        if (value is not null) action["value"] = JsonNode.Parse(value);
        var path = Save("action.json", Decision(action));
        var result = await Catalog(path, Definitions(), error is null ? "CatalogMatched" : "CatalogMismatch", error is null ? 0 : 2);
        if (error is null) Assert.Empty(result["diagnostics"]!.AsArray());
        else
        {
            var item = Diagnostic(result, error);
            Assert.StartsWith("/decision/action/", (string?)item["pointer"]);
            if (error == "CatalogIdMissing") Assert.Equal("speed", (string?)Assert.Single(item["suggestions"]!.AsArray()));
        }
    }

    [Theory]
    [InlineData("json", false)]
    [InlineData("yaml", false)]
    [InlineData("json", true)]
    [InlineData("yaml", true)]
    public async Task OnlyHoldableButtonsCanBeReleasedInSegmentsAndRecordings(string extension, bool recording)
    {
        JsonNode document;
        string pointer;
        if (recording)
        {
            var steps = Save("r." + extension, """
                {"schemaVersion":2,"steps":[
                 {"action":"game_input","operation":"release_game_input_action","arguments":{"actionId":"guard"},
                  "relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false},
                 {"action":"game_input","operation":"release_game_input_action","arguments":{"actionId":"jump"},
                  "relativeMilliseconds":1,"preRevision":1,"postRevision":1,"sensitive":false}]}
                """);
            document = JsonNode.Parse(Fixture("contracts/plan.json"))!;
            document["scenario"] = Reference(Save("s.yaml", Fixture("authoring/shop.scenario.yaml")));
            document["recording"] = Reference(steps);
            document["checkpoints"] = new JsonArray();
            pointer = "/steps/1/arguments/actionId";
        }
        else
        {
            document = Decision(new JsonObject());
            document["decision"] = JsonNode.Parse("""
                {"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":10,
                 "maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":50,"cleanupTimeoutMilliseconds":50,
                 "inputs":[{"offsetMilliseconds":0,"kind":1,"operation":3,"target":"guard"},
                           {"offsetMilliseconds":1,"kind":1,"operation":3,"target":"jump","semanticValueType":1}]}}
                """);
            pointer = "/decision/segment/inputs/1/target";
        }
        var path = Save("entry." + extension, document);
        await Check(0, "Valid", ["validate", "--allow-root", Root, path]);
        var report = await Catalog(path, Definitions(), "CatalogMismatch");
        var error = Diagnostic(report, "CatalogOperationMismatch");
        Assert.Equal(recording ? "entry/recording" : "entry", (string?)error["documentId"]);
        Assert.Equal(pointer, (string?)error["pointer"]);
        Assert.Equal(1, (int)report["coverage"]!["conflicts"]!);
        Assert.Equal(recording ? 3 : 1, (int)report["coverage"]!["matched"]!);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task MissingSetValuesAndSecretReferencesNeverCountAsChecked(string extension)
    {
        var catalog = Definitions();
        var action = new JsonObject { ["kind"] = "semantic", ["actionId"] = "say", ["operation"] = "set" };
        var path = Save("missing." + extension, Decision(action));
        await Catalog(path, catalog, "ActionShapeInvalid");
        action["secret"] = new JsonObject { ["secretKey"] = "PRIVATE" };
        var hidden = await Catalog(Save("secret." + extension, Decision(action)), catalog, "CatalogUnverified");
        Diagnostic(hidden, "CatalogSecretUnknown");
        Assert.Equal(0, (int)hidden["coverage"]!["matched"]!);
        var inputs = """
            [{"offsetMilliseconds":0,"kind":1,"operation":2,"target":"speed"},
             {"offsetMilliseconds":1,"kind":1,"operation":2,"target":"move","value":{"x":1}},
             {"offsetMilliseconds":2,"kind":1,"operation":2,"target":"guard","semanticValueType":2,"value":1},
             {"offsetMilliseconds":3,"kind":1,"operation":2,"target":"say","value":"a"},
             {"offsetMilliseconds":4,"kind":1,"operation":2,"target":"say","value":"a","semanticValueType":4}]
            """;
        var timed = new JsonObject
        {
            ["kind"] = "execute", ["mode"] = "timed", ["segment"] = new JsonObject
            {
                ["schemaVersion"] = 1, ["durationMilliseconds"] = 10, ["maxLatenessMilliseconds"] = 0,
                ["executionTimeoutMilliseconds"] = 50, ["cleanupTimeoutMilliseconds"] = 50,
                ["inputs"] = JsonNode.Parse(inputs)
            }
        };
        var decision = Decision(new JsonObject());
        decision["decision"] = timed;
        var report = await Catalog(Save("segment." + extension, decision), catalog, "CatalogMismatch");
        var issues = report["diagnostics"]!.AsArray();
        Assert.Equal(["CatalogArgumentMissing", "CatalogArgumentMissing", "CatalogArgumentType", "CatalogArgumentType"],
            issues.Select(d => (string)d!["code"]!).ToArray());
        Assert.Equal("/decision/segment/inputs/1/value", (string?)issues[1]!["pointer"]);
        Assert.Equal(1, (int)report["coverage"]!["matched"]!);
    }

    [Fact]
    public async Task UiOperationBelongsToItsExactNodeAndRegexIsNeverExecuted()
    {
        var selector = new JsonObject { ["id"] = new JsonObject { ["value"] = "cancel" } };
        var action = new JsonObject { ["kind"] = "ui", ["selector"] = selector, ["operation"] = "focus" };
        var missing = await Catalog(Save("ui.json", Decision(action)), Definitions(), "CatalogMismatch");
        Assert.Equal("/decision/action/operation", (string?)Diagnostic(missing, "CatalogIdMissing")["pointer"]);
        selector["id"]!["value"] = "purchase";
        await Catalog(Save("ui.json", Decision(action)), Definitions(), "CatalogMatched", 0);
        selector["id"]!["match"] = "regex";
        selector["id"]!["value"] = "(PRIVATE";
        var unsupported = await Catalog(Save("ui.json", Decision(action)), Definitions(), "CatalogUnverified");
        Diagnostic(unsupported, "CatalogSelectorUnknown");
    }

    private static JsonObject Decision(JsonObject action) => new()
    {
        ["kind"] = "plannerDecision", ["schemaVersion"] = 1, ["runId"] = "run",
        ["decisionRequestId"] = "request", ["basedOnObservationId"] = "unit",
        ["decision"] = new JsonObject { ["kind"] = "execute", ["mode"] = "single", ["action"] = action.DeepClone() }
    };
}
