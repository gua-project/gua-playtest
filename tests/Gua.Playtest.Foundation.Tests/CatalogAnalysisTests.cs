using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CatalogAnalysisTests : AnalysisFixture
{
    private string Definitions => Save("definitions.json", Shop);
    private string Snapshot => Save("snapshot.json", Fixture("authoring/shop.catalog.json"));

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task SameTypoHasDifferentEvidenceAndNeverChangesTheGoal(string extension)
    {
        var yaml = Fixture("authoring/shop.scenario.yaml").Replace("purchaseCount", "purchaseCont")
            .Replace("購入テスト", "PRIVATE").ReplaceLineEndings("\r\n");
        var (_, doc) = ContractJson.Inspect(System.Text.Encoding.UTF8.GetBytes(yaml), ".yaml");
        var path = Save("PRIVATE." + extension, extension == "yaml" ? yaml : doc!.ToJsonString());
        var original = File.ReadAllBytes(path);
        await Check(0, "Valid", ["validate", "--allow-root", Root, path]);
        var known = await Catalog(path, Definitions, "CatalogMismatch");
        var sample = await Catalog(path, Snapshot, "CatalogUnverified");
        var error = Diagnostic(known, "CatalogIdMissing");
        var unknown = Diagnostic(sample, "CatalogNotObserved");
        Assert.Equal("complete", (string?)known["coverage"]!["completeness"]);
        Assert.Equal("currentSession", (string?)sample["coverage"]!["scope"]);
        Assert.Equal("error", (string?)error["severity"]);
        Assert.Equal("warning", (string?)unknown["severity"]);
        Assert.Equal(0, (int)sample["coverage"]!["conflicts"]!);
        foreach (var item in new[] { error, unknown })
        {
            Assert.Equal("/goal/success/read/name", (string?)item["pointer"]);
            Assert.Equal("purchaseCount", (string?)Assert.Single(item["suggestions"]!.AsArray()));
            Assert.DoesNotContain("purchaseCont\"", item.ToJsonString());
            Assert.True((int)item["end"]!["column"]! > (int)item["start"]!["column"]!);
            if (extension == "yaml") Assert.Equal((13, 13), ((int)item["start"]!["line"]!, (int)item["start"]!["column"]!));
        }
        await Check(2, "InvalidAnalysisArguments", ["validate", "--catalog", Definitions, "--allow-root", Root, "--fix", path]);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task CheckpointsSetupAndBothGoalTreesUseTheSameTypeAndOperatorRules(string extension)
    {
        var path = Save("PRIVATE." + extension, Fixture("contracts/treasure." + extension));
        var original = File.ReadAllBytes(path);
        var definitions = Shop;
        var states = definitions["declaredStates"]!.AsArray();
        states.Clear();
        states.Add(JsonNode.Parse("""{"source":"world","runtimeId":"","name":"collectedChestIds","type":"set","elementType":"string","enumType":null}"""));
        states.Add(JsonNode.Parse("""{"source":"world","runtimeId":"","name":"location","type":"string","elementType":null,"enumType":null}"""));
        var valid = await Catalog(path, Save("all.json", definitions), "CatalogMatched", 0);
        Assert.Equal(5, (int)valid["coverage"]!["matched"]!);
        Assert.False((bool)valid["runtimeVerified"]!);
        states[0]!["type"] = "integer";
        states[0]!["elementType"] = null;
        states[1]!["name"] = "locations";
        var report = await Catalog(path, Save("changed.json", definitions), "CatalogMismatch");
        var diagnostics = report["diagnostics"]!.AsArray();
        Assert.Equal(9, diagnostics.Count);
        foreach (var prefix in new[] { "/goal/success/conditions/0", "/checkpoints/0/condition", "/checkpoints/1/condition", "/checkpoints/2/condition" })
        {
            Assert.Contains(diagnostics, d => (string?)d!["pointer"] == prefix + "/operator" && (string?)d["code"] == "CatalogOperatorMismatch");
            Assert.Contains(diagnostics, d => (string?)d!["pointer"] == prefix + "/read/valueType" && (string?)d["code"] == "CatalogTypeMismatch");
        }
        Assert.Equal("/goal/success/conditions/1/read/name", (string?)Diagnostic(report, "CatalogIdMissing")["pointer"]);
        Assert.Equal(original, File.ReadAllBytes(path));

        var doc = Scenario;
        var condition = JsonNode.Parse("""
            {"kind":"assertion","read":{"target":{"source":"object","selector":{"id":{"value":"shop"}}},
             "region":"observe","name":"items","valueType":{"type":"list","elementType":"integer"}},
             "quantifier":"one","operator":"contains","expected":{"type":"integer","value":1}}
            """)!;
        doc["setup"] = condition;
        doc["goal"]!["failure"] = condition.DeepClone();
        doc["goal"]!["success"] = JsonNode.Parse("""{"kind":"targets","target":{"source":"ui","selector":{"id":{"value":"purchase"}}},"operator":"exists"}""");
        var siblings = await Catalog(Save("both." + extension, doc), Definitions, "CatalogMismatch");
        Assert.Equal(["/goal/failure/read/valueType", "/setup/read/valueType"],
            siblings["diagnostics"]!.AsArray().Select(d => (string)d!["pointer"]!).Order().ToArray());
    }

    [Fact]
    public async Task NoProofFromMissingStaleUnscopedOrDynamicData()
    {
        var path = Save("shop.yml", Fixture("authoring/shop.scenario.yaml"));
        var definitions = Definitions;
        var partial = Snapshot;
        var matched = await Catalog(path, partial, "CatalogMatched", 0);
        Assert.Equal("partial", (string?)matched["coverage"]!["completeness"]);
        Assert.Equal(2, (int)matched["coverage"]!["matched"]!);
        await Catalog(path, FileIn("PRIVATE.json"), "InvalidCatalog");
        var noTarget = await Catalog(path, definitions, "CatalogUnverified", target: []);
        Diagnostic(noTarget, "CatalogTargetUnknown");
        var stale = await Catalog(path, definitions, "CatalogUnverified", target: ["--build-id", "old"]);
        Assert.Equal(0, (int)stale["coverage"]!["matched"]!);
        Diagnostic(stale, "CatalogBuildMismatch");
        var env = EnvironmentFile;
        env["buildId"] = "sample-shop";
        env["connection"]!["credential"]!["secretKey"] = "PRIVATE";
        var envPath = Save("env.json", env);
        await Catalog(path, definitions, "CatalogMatched", 0, ["--environment", envPath]);
        env["profile"] = "Debug";
        var scoped = await Catalog(path, definitions, "CatalogUnverified", target: ["--environment", Save("debug.json", env)]);
        Diagnostic(scoped, "CatalogProfileMismatch");

        var unknown = JsonNode.Parse(File.ReadAllText(partial))!;
        unknown["observedStates"]![0]!["type"] = null;
        unknown["actionSource"] = "unsupported";
        unknown["declaredActions"] = null;
        var check = await Catalog(Save("guard.yml", File.ReadAllText(path).Replace("[click]", "[guard]")),
            Save("unknown.json", unknown), "CatalogUnverified");
        Diagnostic(check, "CatalogTypeUnknown");
        Diagnostic(check, "CatalogActionsUnknown");
        var selector = await Catalog(Save("scenario.json", Scenario), definitions, "CatalogUnverified");
        Diagnostic(selector, "CatalogSelectorUnknown");
        Assert.DoesNotContain("CatalogIdMissing", selector.ToJsonString());

        foreach (var mutation in new Action<JsonNode>[]
        {
            c => c["scope"] = "currentSession", c => c["completeness"] = "partial", c => c["profile"] = "debug",
            c => c["objectIds"] = new JsonArray(), c => c["declaredStates"]![0]!["value"] = "PRIVATE",
            c => c["source"] = "observe-v1", c => c["declaredActions"] = null,
            c => c["declaredUi"]!.AsArray().Add(c["declaredUi"]![0]!.DeepClone())
        })
        {
            var invalid = Shop;
            mutation(invalid);
            await Catalog(path, Save("bad.json", invalid), "InvalidCatalog");
        }
        await Catalog(path, Save("duplicate.json", File.ReadAllText(definitions).Replace("\"schemaVersion\":2", "\"schemaVersion\":2,\"schemaVersion\":2")), "InvalidCatalog");
        await Catalog(path, Save("large.json", File.ReadAllText(definitions) + new string(' ', PublicCatalog.MaxBytes)), "InvalidCatalog");
        await Catalog(path, Path.Combine(FixtureCase.Repository, "fixtures/authoring/shop.catalog.json"), "InvalidCatalog");
    }

    [Fact]
    public async Task CatalogCoverageRetainsUnverifiedReasonsPastTheDisplayLimit()
    {
        var scenario = Scenario;
        var actions = new JsonArray();
        for (int i = 0; i < 21; i++) actions.Add("absent" + i);
        actions.Add("press_physical_key");
        scenario["constraints"]!["allowedActionIds"] = actions;
        var file = Save("many.json", scenario);
        var result = await Catalog(file, Definitions, "CatalogMismatch");
        Assert.True((bool)result["truncated"]!);
        Assert.Equal(20, result["diagnostics"]!.AsArray().Count);
        Assert.Equal(21, (int)result["coverage"]!["conflicts"]!);
        Assert.Equal(2, (int)result["coverage"]!["unverified"]!);
        Assert.Contains("CatalogUnsupported", result["coverage"]!["reasons"]!.AsArray().Select(r => (string)r!));
        var text = await Invoke(["validate", "--catalog", Definitions, "--build-id", "sample-shop", "--allow-root", Root, file]);
        Assert.Contains("CatalogUnsupported", text.Error);
        Assert.Contains("unverified=2", text.Error);
    }

    [Fact]
    public async Task ObserveIdentityRemainsScopedToSourceRuntimeIdAndEnumType()
    {
        var catalog = JsonNode.Parse(Fixture("authoring/shop.catalog.json"))!;
        catalog["observedStates"] = JsonNode.Parse("""
            [{"source":"ui","runtimeId":"hidden","name":"phase","type":"enum","elementType":null,"enumType":"Shop.Phase"},
             {"source":"object","runtimeId":"hidden","name":"phase","type":"string","elementType":null,"enumType":null},
             {"source":"ui","runtimeId":"other","name":"phase","type":"bool","elementType":null,"enumType":null}]
            """);
        var partial = Save("partial.json", catalog);
        var scenario = Scenario;
        var success = scenario["goal"]!["success"]!;
        success["read"] = JsonNode.Parse("""
            {"target":{"source":"ui","selector":{"id":{"value":"hidden"}}},
             "region":"observe","name":"phase","valueType":{"type":"enum","enumType":"Shop.Phase"}}
            """);
        success["expected"] = JsonNode.Parse("""{"type":"enum","enumType":"Shop.Phase","value":"PRIVATE"}""");
        await Catalog(Save("shop.json", scenario), partial, "CatalogMatched", 0);
        success["read"]!["valueType"]!["enumType"] = "Other.Phase";
        success["expected"]!["enumType"] = "Other.Phase";
        var bad = await Catalog(Save("shop.json", scenario), partial, "CatalogMismatch");
        Diagnostic(bad, "CatalogTypeMismatch");
        success["read"]!["target"]!["selector"]!["id"]!["value"] = "missing";
        var missing = await Catalog(Save("shop.json", scenario), partial, "CatalogUnverified");
        Diagnostic(missing, "CatalogNotObserved");
        Assert.Equal(0, (int)missing["coverage"]!["conflicts"]!);
    }

    [Fact]
    public async Task OnlyPublicCandidatesAreOfferedAndEveryProjectItemHasItsOwnResult()
    {
        var catalog = Shop;
        var states = catalog["declaredStates"]!.AsArray();
        var other = states[0]!.DeepClone();
        other["name"] = "purchaseCourt";
        states.Add(other);
        var publicFile = Save("public.json", catalog);
        var scenario = Fixture("authoring/shop.scenario.yaml");
        var bad = Save("a.yaml", scenario.Replace("purchaseCount", "purchaseCout"));
        Save("b.yaml", scenario);
        var ambiguous = await Catalog(bad, publicFile, "CatalogMismatch");
        var issue = Diagnostic(ambiguous, "CatalogIdMissing");
        Assert.Equal(["purchaseCount", "purchaseCourt"], issue["suggestions"]!.AsArray().Select(s => (string)s!).ToArray());
        var project = Save("p.json", """{"schemaVersion":1,"files":["a.yaml","b.yaml"]}""");
        var args = new[] { "validate", "--diagnostics", "--catalog", publicFile, "--allow-root", Root,
            "--project", project, "--build-id", "sample-shop" };
        var failed = await Check(2, "ProjectInvalid", args);
        Assert.Equal(1, (int)failed["failed"]!);
        Assert.Equal("CatalogMismatch", (string?)failed["results"]![0]!["code"]);
        Assert.Equal("CatalogMatched", (string?)failed["results"]![1]!["code"]);
        var text = await Invoke(args);
        Assert.Contains("files[0]/entry:13:13", text.Error);
        Assert.Contains("CatalogIdMissing", text.Error);
        Assert.Contains("purchaseCourt", text.Error);
        Assert.DoesNotContain("purchaseCout,", text.Error);
        Assert.Equal(scenario.Replace("purchaseCount", "purchaseCout"), File.ReadAllText(bad));
        Save("a.yaml", scenario);
        await Check(0, "ProjectValid", args);
        await Check(4, "validation-interrupted", args, new CancellationToken(true));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task PinnedRecordingArgumentsAreCheckedOnlyAfterCoreHashAdmission(string extension)
    {
        var scenario = Save("s.yaml", Fixture("authoring/shop.scenario.yaml"));
        var recording = Save("r." + extension, """
            {"schemaVersion":2,"steps":[{"action":"game_input","operation":"set_game_input_action",
             "arguments":{"actionId":"move"},"relativeMilliseconds":0,"preRevision":1,"postRevision":1,"sensitive":false}]}
            """);
        var plan = JsonNode.Parse(Fixture("contracts/plan.json"))!;
        plan["checkpoints"] = new JsonArray();
        plan["scenario"] = Reference(scenario);
        plan["recording"] = Reference(recording);
        var path = Save("plan." + extension, plan);
        var missing = Diagnostic(await Catalog(path, Definitions, "CatalogMismatch"), "CatalogArgumentMissing");
        Assert.Equal("entry/recording", (string?)missing["documentId"]);
        Assert.Equal("/steps/0/arguments", (string?)missing["pointer"]);
        Assert.NotNull(missing["start"]);
        File.WriteAllText(recording, File.ReadAllText(recording).Replace("\"move\"", "\"move\",\"value\":{\"x\":0,\"y\":0}"));
        await Catalog(path, Definitions, "HashMismatch");
        plan["recording"] = Reference(recording);
        await Catalog(Save("plan." + extension, plan), Definitions, "CatalogMatched", 0);
        File.WriteAllText(recording, File.ReadAllText(recording).Replace("\"move\"", "\"move\",\"PRIVATE\":true"));
        plan["recording"] = Reference(recording);
        var opaque = await Catalog(Save("plan." + extension, plan), Definitions, "CatalogUnverified");
        Assert.Equal("/steps/0/arguments", (string?)Diagnostic(opaque, "CatalogUnsupported")["pointer"]);

        var ui = JsonNode.Parse("""
            {"schemaVersion":2,"steps":[{"action":"click","target":{"id":"purchase"},
             "relativeMilliseconds":0,"preRevision":1,"postRevision":2,"sensitive":false}]}
            """)!;
        async Task<JsonNode> CheckStep(JsonNode doc, string code, int exit = 2, string? catalog = null)
        {
            plan["recording"] = Reference(Save("r." + extension, doc));
            return await Catalog(Save("plan." + extension, plan), catalog ?? Definitions, code, exit);
        }
        await CheckStep(ui, "CatalogMatched", 0);
        foreach (var extra in new JsonObject
        {
            ["arguments"] = new JsonObject { ["PRIVATE"] = true }, ["operation"] = "key_down",
            ["value"] = "PRIVATE", ["modifiers"] = 1, ["scrollUnit"] = 1, ["deltaX"] = -2, ["deltaY"] = 4
        })
        {
            var candidate = ui.DeepClone();
            candidate["steps"]![0]![extra.Key] = extra.Value!.DeepClone();
            var unsupported = Diagnostic(await CheckStep(candidate, "CatalogUnverified"), "CatalogUnsupported");
            Assert.Equal("entry/recording", (string?)unsupported["documentId"]);
            Assert.Equal("/steps/0/" + extra.Key, (string?)unsupported["pointer"]);
        }
        // Gua can emit default fields for an ordinary click.
        var step = ui["steps"]![0]!;
        step["deltaX"] = 0;
        step["deltaY"] = 0;
        step["scrollUnit"] = 0;
        step["modifiers"] = 0;
        step["arguments"] = new JsonObject();
        await CheckStep(ui, "CatalogMatched", 0);
        var withInputs = Shop;
        withInputs["declaredUi"]![0]!["actions"] = new JsonArray("click", "scroll", "press_key");
        var controls = Save("controls.json", withInputs);
        var scrolling = ui.DeepClone();
        scrolling["steps"]![0]!["action"] = "scroll";
        scrolling["steps"]![0]!["deltaY"] = -2;
        scrolling["steps"]![0]!["scrollUnit"] = 1;
        await CheckStep(scrolling, "CatalogMatched", 0, controls);
        step["action"] = "press_key";
        step["value"] = "Backspace";
        step["modifiers"] = 1;
        await CheckStep(ui, "CatalogMatched", 0, controls);

        static JsonObject Reference(string path) => new()
        {
            ["path"] = Path.GetFileName(path), ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))
        };
    }
}
