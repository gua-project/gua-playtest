using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Contracts.Tests;

public sealed class ScenarioCheckpointTests : IDisposable
{
    private static string Fixtures => Path.Combine(AppContext.BaseDirectory, "fixtures");
    private readonly string root = Directory.CreateTempSubdirectory("gua-checkpoint-").FullName;
    private static JsonObject Scenario() => JsonNode.Parse(File.ReadAllBytes(Path.Combine(Fixtures, "scenario.json")))!.AsObject();
    private static JsonObject Point(string id = "chest-a") => new()
    {
        ["id"] = id, ["name"] = "宝箱を回収",
        ["condition"] = new JsonObject { ["kind"] = "targets", ["target"] = new JsonObject { ["source"] = "world" }, ["operator"] = "exists" }
    };
    private async Task<StaticValidationReport> Validate(JsonObject scenario)
    {
        var path = Path.Combine(root, "scenario.json");
        await File.WriteAllTextAsync(path, scenario.ToJsonString());
        return await new StaticContractValidator([root]).ValidateFileAsync(path);
    }

    [Fact]
    public void EmbeddedSchemasGuideAuthorsWithoutSuggestingPrivatePlannerFields()
    {
        var scenario = JsonNode.Parse(ContractSchemas.ReadSchema("scenario.schema.json"))!["properties"]!;
        var goal = scenario["goal"]!["properties"]!;
        var items = scenario["checkpoints"]!["items"]!;
        var point = items["properties"]!;
        Assert.Equal(["id", "name", "condition"], items["required"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("common.schema.json#/$defs/condition", point["condition"]!["$ref"]!.GetValue<string>());
        foreach (var flag in new[] { "exposeToPlanner", "useForStagnation" })
            Assert.False(point[flag]!["default"]!.GetValue<bool>());
        foreach (var field in new[] { scenario["description"], goal["name"], goal["description"], scenario["checkpoints"] }
            .Concat(point.AsObject().Select(field => field.Value)))
            Assert.False(string.IsNullOrWhiteSpace(field!["description"]!.GetValue<string>()));
        var input = JsonNode.Parse(ContractSchemas.ReadSchema("planner-input.schema.json"))!;
        var label = input["properties"]!["checkpoints"]!["items"]!;
        Assert.False(label["additionalProperties"]!.GetValue<bool>());
        Assert.Equal(["id", "name"], label["properties"]!.AsObject().Select(field => field.Key).Order());
    }

    [Fact]
    public async Task ReviewFieldsAndIndependentCheckpointsExtendTheExistingSingleGoal()
    {
        var scenario = Scenario();
        scenario["description"] = "人間向けの説明\n村に戻るまで";
        scenario["goal"]!["name"] = "全て回収して村に帰還";
        scenario["goal"]!["description"] = "<b>報告</b>";
        scenario["checkpoints"] = new JsonArray(Point("c"), Point("a"));
        var report = await Validate(scenario);
        Assert.Equal("Valid", report.Code);
        Assert.True(JsonNode.DeepEquals(scenario, JsonNode.Parse(ContractJson.Serialize(report.Document!))));
        var model = Assert.IsType<ScenarioDocument>(report.Document);
        Assert.Equal(new ScenarioReview("Purchase one item", "人間向けの説明\n村に戻るまで", "全て回収して村に帰還", "<b>報告</b>"), model.GetReview());
        Assert.Equal(["c", "a"], model.Checkpoints!.Select(point => point.Id));
        Assert.All(model.Checkpoints!, point => { Assert.False(point.ExposeToPlanner); Assert.False(point.UseForStagnation); });
        Assert.Null(model.GetPlannerCheckpoints());
    }

    [Fact]
    public async Task DuplicateIdReportsTheSecondOccurrenceEvenWhenTheNameChanges()
    {
        var scenario = Scenario();
        var other = Point();
        other["name"] = "同じ ID を再利用";
        scenario["checkpoints"] = new JsonArray(Point(), Point("b"), other);
        var report = await Validate(scenario);
        Assert.Equal("DuplicateCheckpointId", report.Code);
        Assert.Equal("/checkpoints/2/id", report.Pointer);
        Assert.Empty(report.Files);
    }

    [Fact]
    public async Task TreasureFixturesAgreeAndRevealNoIntermediateGoals()
    {
        var validator = new StaticContractValidator([Fixtures]);
        var json = await validator.ValidateFileAsync(Path.Combine(Fixtures, "treasure.json"));
        var yaml = await validator.ValidateFileAsync(Path.Combine(Fixtures, "treasure.yaml"));
        Assert.True(json.IsValid, json.Code);
        Assert.True(yaml.IsValid, yaml.Code);
        Assert.True(JsonNode.DeepEquals(Assert.Single(json.Files.Values).CopyJson(), Assert.Single(yaml.Files.Values).CopyJson()));
        var scenario = Assert.IsType<ScenarioDocument>(yaml.Document);
        Assert.Equal("宝箱回収テスト", scenario.Name);
        Assert.Equal("全て回収して村に帰還", scenario.Goal.Name);
        Assert.Equal("周囲を探索し、村へ戻ってください。", scenario.Goal.Objective);
        Assert.Equal(["chest-A", "chest-B", "chest-C"], scenario.Checkpoints!.Select(p => p.Id));
        Assert.Equal("chest-B", Assert.Single(scenario.Checkpoints!, p => p.UseForStagnation).Id);
        Assert.Null(scenario.GetPlannerCheckpoints());
    }

    [Fact]
    public async Task LegacyPinsSurviveOmissionAndFailOnReviewOnlyChanges()
    {
        foreach (var file in new[] { "scenario.json", "plan.json", "recording.json" })
            File.Copy(Path.Combine(Fixtures, file), Path.Combine(root, file));
        var validator = new StaticContractValidator([root]);
        var plan = Path.Combine(root, "plan.json");
        var original = await validator.ValidateFileAsync(plan);
        var pin = Assert.IsType<ReplayPlanDocument>(original.Document).Scenario;
        Assert.Equal("0d3286f141bc59214a1d70972a9f255c34633f85f5c61032fb81c4c006458d0b", pin.Sha256);
        var retained = Assert.Single(original.Files.Values, file => file.Sha256 == pin.Sha256);
        var legacy = Assert.IsType<ScenarioDocument>((await validator.ValidateFileAsync(retained.Path)).Document);
        Assert.Null(legacy.Checkpoints);
        Assert.Equal(new ScenarioReview(legacy.Name, null, "最終目標", null), legacy.GetReview());
        Assert.True(JsonNode.DeepEquals(retained.CopyJson(), JsonNode.Parse(ContractJson.Serialize(legacy))));
        var edited = retained.CopyJson();
        edited["goal"]!["description"] = "レビュー用";
        var changed = await Validate(edited);
        Assert.NotEqual(pin.Sha256, Assert.Single(changed.Files.Values).Sha256);
        Assert.Null(retained.CopyJson()["goal"]!["description"]);
        Assert.Equal("HashMismatch", (await validator.ValidateFileAsync(plan)).Code);
        edited["checkpoints"] = new JsonArray();
        Assert.Empty(Assert.IsType<ScenarioDocument>((await Validate(edited)).Document).Checkpoints!);
        edited["goal"]!.AsObject().Remove("objective");
        Assert.False((await Validate(edited)).IsValid);
        var missingName = Scenario();
        missingName.Remove("name");
        Assert.False((await Validate(missingName)).IsValid);
    }

    [Theory]
    [InlineData("name", "")]
    [InlineData("name", " \u3000")]
    [InlineData("name", "\uFEFF")]
    [InlineData("name", " \uFEFF\u3000")]
    [InlineData("name", "改\n行")]
    [InlineData("name", "改\u2028行")]
    [InlineData("description", " \n  ")]
    [InlineData("description", "\uFEFF\n ")]
    [InlineData("description", "\t説明")]
    [InlineData("description", "a\rb")]
    [InlineData("description", "a\u0000b")]
    [InlineData("description", "a\u0085b")]
    [InlineData("description", null)]
    public async Task InvalidReviewTextIsRejectedAtEachNewField(string field, string? value)
    {
        var scenario = Scenario();
        scenario["goal"]![field] = value;
        var report = await Validate(scenario);
        Assert.Equal("/goal/" + field, report.Pointer);
        Assert.Equal(field == "name" ? "DisplayNameInvalid" : "DescriptionInvalid", report.Code);
        scenario["goal"]!.AsObject().Remove(field);
        var point = Point();
        point[field] = value;
        scenario["checkpoints"] = new JsonArray(point);
        Assert.Equal("/checkpoints/0/" + field, (await Validate(scenario)).Pointer);
        if (field == "description")
        {
            scenario.Remove("checkpoints");
            scenario[field] = value;
            Assert.Equal("/description", (await Validate(scenario)).Pointer);
        }
    }

    [Fact]
    public async Task TextLimitsCountUnicodeScalarsAndLeaveLegacyNamesReadable()
    {
        var title = new string('宝', 127) + "📦";
        var description = new string('箱', 4095) + "📦";
        var scenario = Scenario();
        scenario["goal"]!["name"] = title;
        scenario["description"] = description;
        scenario["checkpoints"] = new JsonArray(Point("ID"), Point("id"));
        var report = await Validate(scenario);
        Assert.True(report.IsValid, report.Code);
        Assert.Equal(title, Assert.IsType<ScenarioDocument>(report.Document).GetReview().GoalName);
        scenario["goal"]!["name"] = title + "!";
        Assert.Equal("DisplayNameInvalid", (await Validate(scenario)).Code);
        scenario["goal"]!["name"] = title;
        scenario["description"] = description + "!";
        Assert.Equal("DescriptionInvalid", (await Validate(scenario)).Code);
        var old = Scenario();
        old["name"] = "legacy\nname";
        var legacy = Assert.IsType<ScenarioDocument>((await Validate(old)).Document);
        Assert.Equal("legacy\nname", legacy.Name);
        Assert.Equal("シナリオ", legacy.GetReview().ScenarioName);
        old["name"] = "\uFEFF";
        old["goal"]!["name"] = "\uFEFF宝箱";
        var review = Assert.IsType<ScenarioDocument>((await Validate(old)).Document).GetReview();
        Assert.Equal("シナリオ", review.ScenarioName);
        Assert.Equal("\uFEFF宝箱", review.GoalName);
    }

    [Theory]
    [InlineData("id", null, "CheckpointIdInvalid")]
    [InlineData("id", "\"宝箱\"", "CheckpointIdInvalid")]
    [InlineData("id", "\"abc\\n\"", "CheckpointIdInvalid")]
    [InlineData("name", null, "DisplayNameInvalid")]
    [InlineData("condition", null, "CheckpointConditionInvalid")]
    [InlineData("condition", "null", "CheckpointConditionInvalid")]
    [InlineData("condition", "{\"kind\":\"all\",\"conditions\":[]}", "CheckpointConditionInvalid")]
    [InlineData("condition", "{\"kind\":\"targets\",\"target\":{\"source\":\"world\"},\"operator\":\"countEquals\"}", "ConditionShapeInvalid")]
    [InlineData("exposeToPlanner", "\"true\"", "CheckpointBooleanRequired")]
    [InlineData("useForStagnation", "0", "CheckpointBooleanRequired")]
    [InlineData("beforeStep", "0", "CheckpointFieldUnknown")]
    [InlineData("SECRET_MARKER", "true", "CheckpointFieldUnknown")]
    public async Task InvalidCheckpointIdentifiesOnlyTrustedSegments(string field, string? value, string code)
    {
        var scenario = Scenario();
        var point = Point("bad");
        if (value is null) point.Remove(field); else point[field] = JsonNode.Parse(value);
        scenario["checkpoints"] = new JsonArray(Point(), point);
        var report = await Validate(scenario);
        Assert.Equal(code, report.Code);
        Assert.Equal("/checkpoints/1" + (code == "CheckpointFieldUnknown" ? "" : "/" + field), report.Pointer);
        Assert.DoesNotContain("SECRET_MARKER", report.ToString());
        Assert.Empty(report.Files);
        Assert.Null(report.Document);
    }

    [Fact]
    public async Task OrderAndCountAreBoundedWithoutMakingNamesUnique()
    {
        var scenario = Scenario();
        scenario["checkpoints"] = null;
        Assert.Equal("CheckpointArrayRequired", (await Validate(scenario)).Code);
        var points = new JsonArray();
        for (int i = 0; i < 100; i++) points.Add(Point("p" + i));
        scenario["checkpoints"] = points;
        points[0]!["id"] = new string('x', 128);
        Assert.True((await Validate(scenario)).IsValid);
        points[0]!["id"] = new string('x', 129);
        Assert.Equal("CheckpointIdInvalid", (await Validate(scenario)).Code);
        points[0] = Point();
        points.Add(Point("p100"));
        var report = await Validate(scenario);
        Assert.Equal(("CheckpointLimitExceeded", "/checkpoints"), (report.Code, report.Pointer));
    }

    [Theory]
    [InlineData("scenario.json", false)]
    [InlineData("scenario.json", true)]
    [InlineData("plan.json", false)]
    [InlineData("plan.json", true)]
    [InlineData("registry.json", false)]
    [InlineData("registry.json", true)]
    public async Task CheckpointStateTextMustDecodeEvenThroughFixedReferences(string entry, bool assertion)
    {
        var scenario = Scenario();
        var point = Point("second");
        if (assertion)
        {
            point["condition"] = scenario["goal"]!["success"]!.DeepClone();
            point["condition"]!["read"]!["field"] = "active";
        }
        (point["condition"]!["read"] ?? point["condition"]!)["target"] = JsonNode.Parse(
            """{"source":"object","selector":{"state":{"key":"PRIVATE_KEY","value":"STATE_VALUE"}}}""");
        scenario["checkpoints"] = new JsonArray(Point("first"), point);
        File.Copy(Path.Combine(Fixtures, "recording.json"), Path.Combine(root, "recording.json"));
        var validator = new StaticContractValidator([root]);
        var path = Path.Combine(root, "scenario.json");
        var template = await File.ReadAllTextAsync(Path.Combine(Fixtures, entry));
        const string pin = "0d3286f141bc59214a1d70972a9f255c34633f85f5c61032fb81c4c006458d0b";
        foreach (string token in new[] { "\"\\ud800\"", "\"\\udc00\"", "\"開封済み📦\"", "null", "1e308" })
        {
            await File.WriteAllTextAsync(path, scenario.ToJsonString().Replace("\"STATE_VALUE\"", token, StringComparison.Ordinal));
            if (entry != "scenario.json")
            {
                var hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));
                await File.WriteAllTextAsync(Path.Combine(root, entry), template.Replace(pin, hash, StringComparison.Ordinal));
            }
            var report = await validator.ValidateFileAsync(Path.Combine(root, entry));
            if (token.Contains("\\u", StringComparison.Ordinal))
            {
                Assert.Equal("UnicodeInvalid", report.Code);
                Assert.Equal("/checkpoints/1/condition", report.Pointer);
                Assert.Empty(report.Files);
                Assert.DoesNotContain("PRIVATE_KEY", report.ToString());
            }
            else Assert.True(report.IsValid, report.Code);
        }
    }

    [Theory]
    [InlineData("-1e-100", "1", "SelectorDistanceInvalid")]
    [InlineData("-1e-500", "1", "SelectorDistanceInvalid")]
    [InlineData("-0.0", "1", "Valid")]
    [InlineData("1e308", "1e0", "Valid")]
    [InlineData("12", "1e308", "IntegerRange")]
    public async Task SelectorNumbersAreCheckedBeforeSchemaRounding(string distance, string limit, string code)
    {
        var scenario = Scenario();
        var point = Point();
        scenario["checkpoints"] = new JsonArray(point);
        var target = JsonNode.Parse("""{"source":"object","selector":{"near":{"relativeToObjectId":"origin"}}}""")!;
        target["selector"]!["near"]!["maxDistance"] = JsonNode.Parse(distance);
        target["selector"]!["limit"] = JsonNode.Parse(limit);
        var assertion = scenario["goal"]!["success"]!.DeepClone();
        assertion["read"]!["field"] = "active";
        assertion["read"]!["target"] = target.DeepClone();
        point["condition"]!["target"] = target;
        foreach (var condition in new[] { point["condition"]!.DeepClone(), assertion })
        {
            point["condition"] = condition;
            var report = await Validate(scenario);
            Assert.Equal(code, report.Code);
            if (!report.IsValid) Assert.Equal("/checkpoints/0/condition", report.Pointer);
            else
            {
                var copy = Assert.Single(Assert.IsType<ScenarioDocument>(report.Document).Checkpoints!).Condition;
                var selector = (copy["read"] ?? copy)["target"]!["selector"]!;
                Assert.Equal(distance, selector["near"]!["maxDistance"]!.ToJsonString());
                Assert.Equal(limit, selector["limit"]!.ToJsonString());
            }
        }
    }

    [Theory]
    [InlineData("1e-99", "IntegerRange")]
    [InlineData("1.0000000000000000000000000001", "IntegerRange")]
    [InlineData("1e0", "Valid")]
    public async Task EvenPrivateNestedConditionsKeepExactIntegersAndLargeValues(string token, string code)
    {
        var scenario = Scenario();
        var comparison = scenario["goal"]!["success"]!.DeepClone();
        comparison["read"]!["field"] = "bounds.x";
        comparison["read"]!["valueType"]!["type"] = "number";
        comparison["expected"] = JsonNode.Parse("""{"type":"number","value":1e308}""");
        var nested = new JsonObject { ["kind"] = "time", ["withinMilliseconds"] = JsonNode.Parse(token), ["condition"] = comparison };
        var point = Point();
        point["condition"] = new JsonObject { ["kind"] = "any", ["conditions"] = new JsonArray(scenario["goal"]!["success"]!.DeepClone(), nested) };
        scenario["checkpoints"] = new JsonArray(point);
        var report = await Validate(scenario);
        Assert.Equal(code, report.Code);
        if (report.IsValid)
        {
            var copy = Assert.Single(Assert.IsType<ScenarioDocument>(report.Document).Checkpoints!).Condition["conditions"]![1]!;
            Assert.Equal(token, copy["withinMilliseconds"]!.ToJsonString());
            Assert.Equal("1e308", copy["condition"]!["expected"]!["value"]!.ToJsonString());
        }
        else Assert.Equal("/checkpoints/0/condition", report.Pointer);
        nested["withinMilliseconds"] = 1;
        comparison["read"]!["valueType"]!["type"] = "string";
        Assert.Equal("TypeMismatch", (await Validate(scenario)).Code);
    }

    public void Dispose() => Directory.Delete(root, true);
}
