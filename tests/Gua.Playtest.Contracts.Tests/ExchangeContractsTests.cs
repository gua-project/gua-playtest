using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Contracts.Tests;

public sealed class ExchangeContractsTests
{
    private static JsonObject Envelope(JsonObject decision) => new()
    {
        ["kind"]="plannerDecision", ["schemaVersion"]=1, ["runId"]="run-1",
        ["decisionRequestId"]="decision-1", ["basedOnObservationId"]="observation-1", ["decision"]=decision.DeepClone()
    };

    [Fact]
    public async Task TimedSemanticArgumentsCannotBeConfusedWithConditionsOrTypedValues()
    {
        using var scope = new Scope();
        var segment = JsonNode.Parse("""
            {"schemaVersion":1,"durationMilliseconds":100,"maxLatenessMilliseconds":0,
             "executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,
             "inputs":[{"offsetMilliseconds":0,"kind":1,"operation":2,"target":"move",
                        "semanticValueType":3,"value":{"x":1,"y":2}}]}
            """)!;
        foreach (var extra in new[] {
            """{"kind":"time","withinMilliseconds":0.5}""",
            """{"kind":"targets","count":0.5}""",
            """{"kind":"assertion","tolerance":"argument"}""",
            """{"type":"integer","value":0.5}""" })
        {
            var value = JsonNode.Parse(extra)!.AsObject();
            value["x"] = 1; value["y"] = 2;
            segment["inputs"]![0]!["value"] = value;
            var decision = new JsonObject { ["kind"] = "execute", ["mode"] = "timed", ["segment"] = segment.DeepClone() };
            var report = await scope.Validate(Envelope(decision));
            Assert.True(report.IsValid, report.Code);
            var parsed = Assert.IsType<PlannerDecisionDocument>(report.Document);
            Assert.True(JsonNode.DeepEquals(value, parsed.Decision["segment"]!["inputs"]![0]!["value"]));
            Assert.False(report.RuntimeVerified);
        }
        var wait = JsonNode.Parse("""
            {"kind":"wait","timeoutMilliseconds":1000,"condition":{"kind":"time","withinMilliseconds":0.5,
             "condition":{"kind":"targets","target":{"source":"world"},"operator":"exists"}}}
            """)!.AsObject();
        Assert.False((await scope.Validate(Envelope(wait))).IsValid);
        wait["condition"]!["withinMilliseconds"] = 1;
        Assert.True((await scope.Validate(Envelope(wait))).IsValid);
    }

    [Fact]
    public async Task AllDecisionBranchesHaveTypedModelsAndCannotClaimResult()
    {
        using var scope = new Scope();
        JsonObject[] branches = [
            new() { ["kind"]="execute", ["mode"]="single", ["action"]=new JsonObject { ["kind"]="semantic", ["actionId"]="jump", ["operation"]="press" } },
            new() { ["kind"]="execute", ["mode"]="timed", ["segment"]=new JsonObject { ["schemaVersion"]=1,["durationMilliseconds"]=100,["maxLatenessMilliseconds"]=0,["executionTimeoutMilliseconds"]=1000,["cleanupTimeoutMilliseconds"]=1000,["inputs"]=new JsonArray(new JsonObject { ["offsetMilliseconds"]=0,["kind"]=1,["operation"]=1,["target"]="jump" }) } },
            new() { ["kind"]="observe", ["reads"]=new JsonArray(new JsonObject { ["target"]=new JsonObject { ["source"]="world" },["region"]="property",["name"]="phase",["valueType"]=new JsonObject { ["type"]="enum",["enumType"]="Fixture.Phase" } }) },
            new() { ["kind"]="wait", ["durationMilliseconds"]=100 },
            new() { ["kind"]="finish", ["report"]="goalClaimed" }
        ];
        foreach (var branch in branches)
        {
            var result = await scope.Validate(Envelope(branch));
            Assert.True(result.IsValid, result.Code); Assert.IsType<PlannerDecisionDocument>(result.Document);
            Assert.False(result.RuntimeVerified);
            branch["status"]="Passed";
            Assert.Equal("SchemaInvalid", (await scope.Validate(Envelope(branch))).Code);
            branch.Remove("status");
        }
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("owner")]
    [InlineData("requestId")]
    [InlineData("shell")]
    [InlineData("url")]
    [InlineData("profile")]
    public async Task PlannerCannotAddControlFields(string name)
    {
        using var scope = new Scope();
        var action = new JsonObject { ["kind"]="semantic", ["actionId"]="jump", ["operation"]="press", [name]="SECRET_MARKER" };
        var result = await scope.Validate(Envelope(new() { ["kind"]="execute", ["mode"]="single", ["action"]=action }));
        Assert.Equal("SchemaInvalid", result.Code); Assert.DoesNotContain("SECRET_MARKER", result.ToString());
    }

    [Fact]
    public async Task TimedBoundsAndSingleRawCleanupAreRejected()
    {
        using var scope = new Scope();
        var input = new JsonObject { ["offsetMilliseconds"]=2,["kind"]=2,["operation"]=1,["target"]="Space" };
        var segment = new JsonObject { ["schemaVersion"]=1,["durationMilliseconds"]=1,["maxLatenessMilliseconds"]=0,["executionTimeoutMilliseconds"]=1000,["cleanupTimeoutMilliseconds"]=1000,["inputs"]=new JsonArray(input) };
        Assert.Equal("SegmentTimingInvalid", (await scope.Validate(Envelope(new() { ["kind"]="execute",["mode"]="timed",["segment"]=segment }))).Code);
        var raw = new JsonObject { ["kind"]="raw", ["input"]=new JsonObject { ["offsetMilliseconds"]=0,["kind"]=6,["operation"]=10,["target"]="" } };
        Assert.Equal("ActionForbidden", (await scope.Validate(Envelope(new() { ["kind"]="execute", ["mode"]="single", ["action"]=raw }))).Code);
    }

    [Fact]
    public async Task EnumCollectionAndUnsupportedOperatorTypesFailStatically()
    {
        using var scope = new Scope();
        var scenario = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"fixtures","scenario.json")))!.AsObject();
        var assertion = scenario["goal"]!["success"]!;
        assertion["read"]=new JsonObject { ["target"]=new JsonObject { ["source"]="world" },["region"]="property",["name"]="phases",["valueType"]=new JsonObject { ["type"]="set",["elementType"]="enum",["enumType"]="Fixture.Phase" } };
        assertion["expected"]=new JsonObject { ["type"]="set",["elementType"]="enum",["enumType"]="Other.Phase",["value"]=new JsonArray("Second") };
        Assert.Equal("TypeMismatch", (await scope.Validate(scenario)).Code);
        assertion["expected"]!["enumType"]="Fixture.Phase";
        Assert.True((await scope.Validate(scenario)).IsValid);
        assertion["operator"]="containsSequence";
        Assert.Equal("TypeMismatch", (await scope.Validate(scenario)).Code);
        assertion["operator"]="equals"; assertion["expected"]!["value"]=new JsonArray("Second","Second");
        Assert.Equal("SchemaInvalid", (await scope.Validate(scenario)).Code);
    }

    [Fact]
    public async Task ResultStatusesAreRepresentationNotGradingAndDoNotRequireCodex()
    {
        using var scope = new Scope();
        foreach (var status in Enum.GetNames<ResultStatus>())
        {
            var result = await scope.Validate(new JsonObject { ["kind"]="result",["schemaVersion"]=1,["runId"]="run-1",["status"]=status,["phase"]="Running",["origin"]="runner",["reason"]="fixture",["postProcessing"]=new JsonObject { ["complete"]=false,["reasons"]=new JsonArray("input-release-unconfirmed") },["finishedAt"]="2026-10-06T13:00:00Z" });
            Assert.True(result.IsValid, result.Code); Assert.IsType<ResultDocument>(result.Document); Assert.False(result.RuntimeVerified);
        }
    }

    internal static async Task<JsonObject> PlannerInput()
    {
        var environment = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"fixtures","environment.json")))!;
        var read = environment["permissions"]!["reads"]![0]!.DeepClone();
        var observationRead = new JsonObject { ["read"]=read,["status"]="available",["value"]=new JsonObject { ["type"]="bool",["value"]=true } };
        var input = new JsonObject { ["kind"]="plannerInput",["schemaVersion"]=1,["runId"]="run-1",["decisionRequestId"]="decision-1",["basedOnObservationId"]="observation-1",["objective"]="Check the exposed checkbox",["limits"]=environment["limits"]!.DeepClone(),["remaining"]=new JsonObject { ["actions"]=1,["decisions"]=1,["durationMilliseconds"]=1000 },["observation"]=new JsonObject { ["observationId"]="observation-1",["observedAt"]="2026-10-06T13:00:00Z",["profile"]="Player",["sources"]=new JsonArray(new JsonObject { ["source"]="ui",["sourceId"]="source-1",["sessionEpoch"]=1,["revision"]=1,["frameSequence"]=1 }),["complete"]=true,["reads"]=new JsonArray(observationRead) },["actionDefinitions"]=new JsonObject { ["schemaVersion"]=1,["sessionEpoch"]=1,["revision"]=1,["context"]="fixture",["actions"]=new JsonArray() },["feedback"]=new JsonArray() };
        return input;
    }

    [Theory]
    [InlineData(1, "schemaVersion")]
    [InlineData(1, "sessionEpoch")]
    [InlineData(1, "revision")]
    [InlineData(2, "schemaVersion")]
    [InlineData(2, "sessionEpoch")]
    [InlineData(2, "revision")]
    [InlineData(2, "minLength")]
    [InlineData(2, "maxLength")]
    public async Task ActionDefinitionIntegersAreExactInFilesAndPlannerExchange(int version, string field)
    {
        using var scope = new Scope();
        var input = await PlannerInput();
        var definitions = input["actionDefinitions"]!;
        definitions["schemaVersion"] = version;
        definitions["revision"] = JsonNode.Parse("18446744073709551615");
        var target = definitions;
        if (field is "minLength" or "maxLength")
        {
            definitions["actions"] = JsonNode.Parse("""
                [{"id":"name","description":"Name","valueType":"text","holdable":false,"active":true,
                  "bindings":[],"risk":"safe","requiresConfirmation":false,"valueSchema":{"type":"string"}}]
                """);
            target = definitions["actions"]![0]!["valueSchema"]!;
        }
        var integer = field == "schemaVersion" && version == 2 ? "2" : "1";
        target[field] = JsonNode.Parse(integer + "e0");
        PlannerExchangeResult Exchange() => PlannerExchange.Validate(System.Text.Encoding.UTF8.GetBytes(input.ToJsonString()), "plannerInput");
        Assert.True((await scope.Validate(input)).IsValid);
        Assert.True(Exchange().IsValid);
        target[field] = JsonNode.Parse(integer + ".000000000000000000000000000001");
        var invalid = await scope.Validate(input);
        var exchange = Exchange();
        Assert.Equal(("IntegerRange", "IntegerRange"), (invalid.Code, exchange.Code));
        Assert.Null(invalid.Document);
        Assert.Null(exchange.Document);
    }

    [Theory]
    [InlineData("1e308", "Valid")]
    [InlineData("-1e-100", "SelectorDistanceInvalid")]
    public async Task ObjectReadDistanceAgreesAcrossPermissionsObservationsAndRequests(string distance, string code)
    {
        using var scope = new Scope();
        var environment = JsonNode.Parse(await File.ReadAllTextAsync(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "environment.json")))!.AsObject();
        var read = environment["permissions"]!["reads"]![0]!;
        read["field"] = "active";
        read["target"] = JsonNode.Parse("""{"source":"object","selector":{"near":{"relativeToObjectId":"origin"},"limit":1}}""");
        read["target"]!["selector"]!["near"]!["maxDistance"] = JsonNode.Parse(distance);
        Assert.Equal(code, (await scope.Validate(environment)).Code);

        var input = await PlannerInput();
        input["observation"]!["sources"]![0]!["source"] = "object";
        input["observation"]!["reads"]![0]!["read"] = read.DeepClone();
        var request = Envelope(new() { ["kind"] = "observe", ["reads"] = new JsonArray(read.DeepClone()) });
        foreach (var document in new[] { input, request })
        {
            var wire = System.Text.Encoding.UTF8.GetBytes(document.ToJsonString());
            var result = PlannerExchange.Validate(wire, document["kind"]!.GetValue<string>());
            Assert.Equal(code, result.Code);
            if (result.IsValid) Assert.Contains(distance, ContractJson.Serialize(result.Document!));
        }
    }

    [Fact]
    public async Task PlannerCheckpointWireAllowsOnlyUniquePublicIdsAndLabels()
    {
        var input = await PlannerInput();
        PlannerExchangeResult Exchange() => PlannerExchange.Validate(System.Text.Encoding.UTF8.GetBytes(input.ToJsonString()), "plannerInput");
        var label = new JsonObject { ["id"] = "chest-C", ["name"] = "宝箱Cを回収" };
        var checkpoints = new JsonArray(label);
        input["checkpoints"] = checkpoints;
        var parsed = Assert.IsType<PlannerInputDocument>(Exchange().Document);
        Assert.Equal(new PlannerCheckpoint("chest-C", "宝箱Cを回収"), Assert.Single(parsed.Checkpoints!));
        label["name"] = " \uFEFF ";
        Assert.Equal("DisplayNameInvalid", Exchange().Code);
        label["name"] = "宝箱Cを回収";
        foreach (string extra in new[] { "description", "condition", "useForStagnation", "exposeToPlanner", "beforeStep" })
        {
            label[extra] = "PRIVATE";
            Assert.False(Exchange().IsValid);
            label.Remove(extra);
        }
        checkpoints.Add(label.DeepClone());
        Assert.Equal("DuplicateCheckpointId", Exchange().Code);
        checkpoints.Clear();
        Assert.False(Exchange().IsValid);
        input.Remove("checkpoints");
        Assert.Null(Assert.IsType<PlannerInputDocument>(Exchange().Document).Checkpoints);
    }

    [Fact]
    public async Task PlannerInputKeepsIndependentSourcesCompletenessAndValueType()
    {
        using var scope = new Scope();
        var input = await PlannerInput();
        var observationRead = input["observation"]!["reads"]![0]!.AsObject();
        var result = await scope.Validate(input); Assert.True(result.IsValid, result.Code); Assert.IsType<PlannerInputDocument>(result.Document);
        observationRead["status"]="gap"; observationRead.Remove("value");
        Assert.Equal("ObservationShapeInvalid", (await scope.Validate(input)).Code);
        input["observation"]!["complete"]=false;
        Assert.True((await scope.Validate(input)).IsValid);
        input["basedOnObservationId"]="different";
        Assert.Equal("IdentityMismatch", (await scope.Validate(input)).Code);
    }

    [Fact]
    public async Task ModelsSerializeToTheirSchemaWithOptionalFieldsOmitted()
    {
        using var scope = new Scope();
        var fixtureRoot = Path.Combine(AppContext.BaseDirectory,"fixtures");
        foreach (var name in new[] { "scenario.json", "environment.json" })
        {
            var original = await new StaticContractValidator([fixtureRoot]).ValidateFileAsync(Path.Combine(fixtureRoot,name));
            Assert.True(original.IsValid, original.Code);
            var serialized = JsonNode.Parse(ContractJson.Serialize(original.Document!))!.AsObject();
            Assert.Equal(original.Document!.Kind, serialized["kind"]!.GetValue<string>());
            var roundtrip = await scope.Validate(serialized);
            Assert.True(roundtrip.IsValid, roundtrip.Code); Assert.Equal(original.Document.GetType(), roundtrip.Document!.GetType());
        }
    }

    [Fact]
    public async Task TimedCleanupAndResetCannotEscapeRuntimeOwnership()
    {
        using var scope = new Scope();
        foreach (var (kind, operation) in new[] { (6,10), (4,9) })
        {
            var segment = new JsonObject { ["schemaVersion"]=1,["durationMilliseconds"]=1,["maxLatenessMilliseconds"]=0,["executionTimeoutMilliseconds"]=1000,["cleanupTimeoutMilliseconds"]=1000,["inputs"]=new JsonArray(new JsonObject { ["offsetMilliseconds"]=0,["kind"]=kind,["operation"]=operation,["target"]="" }) };
            Assert.Equal("ActionForbidden", (await scope.Validate(Envelope(new() { ["kind"]="execute",["mode"]="timed",["segment"]=segment }))).Code);
        }
    }

    [Theory]
    [InlineData("set_value", "123", false)]
    [InlineData("set_value", "\"\"", true)]
    [InlineData("select", "true", false)]
    [InlineData("select", "\"\"", false)]
    [InlineData("select", "\"item\"", true)]
    [InlineData("press_key", "{\"x\":1,\"y\":2}", false)]
    [InlineData("press_key", "\"\"", false)]
    [InlineData("press_key", "\"Enter\"", true)]
    [InlineData("scroll", "2", false)]
    [InlineData("scroll", "{\"x\":1,\"y\":-2}", true)]
    [InlineData("set_checked", "\"true\"", false)]
    [InlineData("set_checked", "false", true)]
    public async Task UiPayloadMatchesPinnedCommandTypes(string operation, string json, bool valid)
    {
        using var scope = new Scope();
        var action = new JsonObject { ["kind"]="ui",["selector"]=new JsonObject { ["id"]=new JsonObject { ["value"]="fixture" } },["operation"]=operation,["value"]=JsonNode.Parse(json) };
        var report = await scope.Validate(Envelope(new() { ["kind"]="execute",["mode"]="single",["action"]=action }));
        Assert.Equal(valid,report.IsValid);
        if (!valid) Assert.Equal("TypeMismatch",report.Code);
    }

    [Theory]
    [InlineData("x", false)]
    [InlineData("Fixture.", false)]
    [InlineData("1Fixture.Phase", false)]
    [InlineData("Fixture.Phase", true)]
    [InlineData("_Fixture._Phase2", true)]
    public async Task EnumDeclarationsMatchWirePatternWithoutExpectedValue(string enumType, bool valid)
    {
        using var scope = new Scope();
        foreach (var type in new[] { "enum", "set" })
        {
            var valueType = new JsonObject { ["type"]=type,["enumType"]=enumType };
            if (type=="set") valueType["elementType"]="enum";
            var read = new JsonObject { ["target"]=new JsonObject { ["source"]="world" },["region"]="property",["name"]="phase",["valueType"]=valueType };
            Assert.Equal(valid,(await scope.Validate(Envelope(new() { ["kind"]="observe",["reads"]=new JsonArray(read.DeepClone()) }))).IsValid);
            var environment = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"fixtures","environment.json")))!.AsObject();
            environment["permissions"]!["reads"]=new JsonArray(read.DeepClone());
            Assert.Equal(valid,(await scope.Validate(environment)).IsValid);
            if (type=="set")
            {
                var scenario = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"fixtures","scenario.json")))!.AsObject();
                scenario["goal"]!["success"]=new JsonObject { ["kind"]="assertion",["read"]=read.DeepClone(),["quantifier"]="one",["operator"]="isEmpty" };
                Assert.Equal(valid,(await scope.Validate(scenario)).IsValid);
            }
        }
    }

    private sealed class Scope : IDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("gua-exchange-").FullName;
        public async Task<StaticValidationReport> Validate(JsonObject value)
        {
            var file = Path.Combine(root,"input.json"); await File.WriteAllTextAsync(file,value.ToJsonString());
            return await new StaticContractValidator([root]).ValidateFileAsync(file);
        }
        public void Dispose() => Directory.Delete(root,true);
    }
}
