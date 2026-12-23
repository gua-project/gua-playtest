using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Contracts.Tests;

[Collection("cwd")]
public sealed class ValidationDiagnosticsTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("PRIVATE-");
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);
    private StaticContractValidator Validator => new([root.FullName]);
    public void Dispose() => root.Delete(true);

    private async Task<ValidationDiagnostics> Check(string text, string extension = "json", string code = "SchemaInvalid")
    {
        var path = Path.Combine(root.FullName, "PRIVATE." + extension);
        await File.WriteAllTextAsync(path, text, new UTF8Encoding(true));
        var validator = Validator;
        var legacy = await new ContractValidatorAdapter(validator).ValidateAsync(path, default);
        var (result, details) = await validator.DiagnoseFileAsync(path);
        Assert.Equal(code, legacy.Code);
        Assert.Equal(legacy, result);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(details));
        Assert.DoesNotContain(root.FullName, JsonSerializer.Serialize(details));
        Assert.All(details.Diagnostics, d =>
        {
            Assert.Equal("error", d.Severity);
            Assert.Equal("entry", d.DocumentId);
            Assert.NotNull(DiagnosticHelp.Explain(d.Code));
            Assert.NotEmpty(d.Suggestions);
        });
        return details;
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task LocationsUseUtf16AndOriginalCrLfWithNoEchoOrCascades(string format)
    {
        const string first = "{\"kind\":\"scenario\", \"schemaVersion\":1, \"scenarioId\":\"id\", \"definitionVersion\":\"v1\",";
        const string second = "\"name\":\"購入😺\", \"goal\":{\"objective\":\"PRIVATE\", \"PRIVATE/~/鍵\":\"PRIVATE\"},";
        const string third = "\"constraints\":{\"maxActions\":-2, \"maxDurationMilliseconds\":false}}";
        var input = first + "\r\n" + second + "\r\n" + third;
        var details = await Check(input, format);
        Assert.False(details.Truncated);
        Assert.Collection(details.Diagnostics,
            d =>
            {
                Assert.Equal("UnknownProperty", d.Code);
                Assert.Equal("/goal", d.Pointer);
                AssertBounds(d, 2, second, "\"PRIVATE/~/鍵\"");
                Assert.Contains("objective", d.Suggestions);
            },
            d =>
            {
                Assert.Equal("InvalidRange", d.Code);
                Assert.Equal("/constraints/maxActions", d.Pointer);
                AssertBounds(d, 3, third, "-2");
            },
            d =>
            {
                Assert.Equal("InvalidType", d.Code);
                Assert.Equal("/constraints/maxDurationMilliseconds", d.Pointer);
                AssertBounds(d, 3, third, "false");
            });
    }

    private static void AssertBounds(ValidationDiagnostic item, int line, string source, string token)
    {
        var column = source.IndexOf(token, StringComparison.Ordinal) + 1;
        Assert.Equal(new SourcePosition(line, column), item.Start);
        Assert.Equal(new SourcePosition(line, column + token.Length), item.End);
    }

    [Fact]
    public async Task SingleCarriageReturnsHaveTheSameLocationsInBothFormats()
    {
        const string text = "{\r\"kind\":\"scenario\",\r\"schemaVersion\":3\r}";
        foreach (var format in new[] { "json", "yaml" })
        {
            var version = Assert.Single((await Check(text, format)).Diagnostics, d => d.Pointer == "/schemaVersion");
            Assert.Equal(new SourcePosition(3, 17), version.Start);
            Assert.Equal(new SourcePosition(3, 18), version.End);
        }
        var syntax = Assert.Single((await Check(text.Replace('3', '!'), code: "MalformedDocument")).Diagnostics);
        Assert.Equal(new SourcePosition(3, 17), syntax.Start);
        Assert.Equal(syntax.Start, syntax.End);
    }

    [Fact]
    public async Task YamlCollectionsEndAfterTheirDelimiterAndNeverPastTheFile()
    {
        const string input = "kind: scenario\r\ngoal: {}\r\nname: [日本😺]";
        var details = await Check(input, "yaml");
        var missing = Assert.Single(details.Diagnostics, d => d.Pointer == "/goal/objective");
        AssertBounds(missing, 2, "goal: {}", "{}");
        var type = Assert.Single(details.Diagnostics, d => d.Pointer == "/name");
        AssertBounds(type, 3, "name: [日本😺]", "[日本😺]");
        var rootField = Assert.Single(details.Diagnostics, d => d.Pointer == "/scenarioId");
        Assert.Equal(type.End, rootField.End);
    }

    [Theory]
    [InlineData("json", "{\"kind\":\"scenario\",\r\n \"PRIVATE\":1, \"PRIV\\u0041TE\":2}", "DuplicateKey", 2, 15)]
    [InlineData("yml", "kind: scenario\r\nPRIVATE: one\r\nPRIVATE: two", "DuplicateKey", 3, 1)]
    [InlineData("yaml", "kind: scenario\r\n---\r\nkind: PRIVATE", "YamlFeatureForbidden", 2, 1)]
    [InlineData("json", "{\r\n\"PRIVATE\":\"日本😺\",!", "MalformedDocument", 2, 18)]
    [InlineData("yaml", "kind: scenario\r\nname: !PRIVATE value", "YamlFeatureForbidden", 2, 7)]
    public async Task DecodeErrorsStopBeforeSchema(string format, string input, string code, int line, int column)
    {
        var details = await Check(input, format, code);
        var d = Assert.Single(details.Diagnostics);
        Assert.Equal(code, d.Code);
        Assert.Equal(new SourcePosition(line, column), d.Start);
        Assert.NotNull(d.End);
        Assert.False(details.Truncated);
    }

    [Fact]
    public async Task NonObjectRootsPointAtTheEntireValue()
    {
        foreach (var format in new[] { "json", "yaml" })
        {
            var rootError = Assert.Single((await Check("[]", format)).Diagnostics);
            Assert.Equal("", rootError.Pointer);
            AssertBounds(rootError, 1, "[]", "[]");
        }
    }

    [Fact]
    public async Task UnknownLocationsAreExplicitAndUnsupportedKindsDoNotGuessASchema()
    {
        var path = Path.Combine(root.FullName, "PRIVATE.json");
        await File.WriteAllBytesAsync(path, [0xff, 0xfe]);
        var (result, details) = await Validator.DiagnoseFileAsync(path);
        Assert.Equal("MalformedDocument", result.Code);
        var malformed = Assert.Single(details.Diagnostics);
        Assert.Null(malformed.Start);
        Assert.Null(malformed.End);
        Assert.Null(malformed.Pointer);
        var kind = Assert.Single((await Check("""{"kind":"PRIVATE"}""")).Diagnostics);
        Assert.Equal("/kind", kind.Pointer);
        Assert.Contains("scenario", kind.Suggestions);
    }

    [Fact]
    public async Task OnlyTheSelectedNestedAlternativesSupplyDiagnostics()
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        var condition = doc["goal"]!["success"]!;
        condition["read"]!["target"]!["selector"]!["role"]!["match"] = "PRIVATE";
        condition["operator"] = "PRIVATE";
        condition["expected"]!["value"] = 12;
        var details = await Check(doc.ToJsonString());
        Assert.Collection(details.Diagnostics,
            d =>
            {
                Assert.Equal("/goal/success/read/target/selector/role/match", d.Pointer);
                Assert.Equal("InvalidChoice", d.Code);
                Assert.Contains("regex", d.Suggestions);
            },
            d =>
            {
                Assert.Equal("/goal/success/operator", d.Pointer);
                Assert.Equal("InvalidChoice", d.Code);
                Assert.Contains("equals", d.Suggestions);
            },
            d =>
            {
                Assert.Equal("/goal/success/expected/value", d.Pointer);
                Assert.Equal("InvalidType", d.Code);
                Assert.Contains("boolean", d.Suggestions);
            });

        condition["kind"] = "PRIVATE";
        var discriminator = Assert.Single((await Check(doc.ToJsonString())).Diagnostics);
        Assert.Equal("/goal/success/kind", discriminator.Pointer);
        Assert.Contains("targets", discriminator.Suggestions);
    }

    [Fact]
    public async Task ExactChecksPointAtTheOriginalNumbersBeforeSchemaRounding()
    {
        var text = """
            {"kind":"scenario","schemaVersion":1.00000000000000000000000000000001,
             "scenarioId":"id","definitionVersion":"v1","name":"PRIVATE",
             "goal":{"objective":"PRIVATE","success":{"kind":"targets","target":{"source":"world"},"operator":"countEquals","count":1e-99}},
             "constraints":{"maxDurationMilliseconds":100e0,"maxActions":-0.0000000000000000000000000000001}}
            """;
        var details = await Check(text, code: "IntegerRange");
        Assert.All(details.Diagnostics, d => Assert.Equal("IntegerRange", d.Code));
        Assert.Equal(["/schemaVersion", "/goal/success/count", "/constraints/maxActions"], details.Diagnostics.Select(d => d.Pointer));
        AssertBounds(details.Diagnostics[1], 3, text.Split('\n')[2], "1e-99");

        var environment = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("environment.json")))!;
        environment["limits"]!["PRIVATE/field"] = JsonNode.Parse("1e-99");
        environment["limits"]!["maxActions"] = JsonNode.Parse("1e-99");
        var errors = await Check(environment.ToJsonString(), code: "IntegerRange");
        Assert.Equal(["/limits/maxActions", "/limits"], errors.Diagnostics.Select(d => d.Pointer));
        Assert.Equal(environment.ToJsonString().LastIndexOf("1e-99", StringComparison.Ordinal) + 1, errors.Diagnostics[1].Start?.Column);
    }

    [Fact]
    public async Task ASecondaryDecodingFailureCannotReplaceTheFirstValidationCode()
    {
        const string input = """{"kind":"scenario","schemaVersion":1.1,"goal":{"success":{"kind":"\ud800"}}}""";
        var details = await Check(input, code: "IntegerRange");
        Assert.Equal("/schemaVersion", Assert.Single(details.Diagnostics).Pointer);
    }

    [Fact]
    public async Task DocumentDecimalConversionFailureMatchesTheSchemaVerdict()
    {
        // The document-level pass also localizes malformed checkpoint conditions.
        // A schema library decimal overflow elsewhere remains a document error.
        var details = await Check("""{"kind":"scenario","name":1e308}""");
        var error = Assert.Single(details.Diagnostics);
        Assert.Equal("SchemaInvalid", error.Code);
        Assert.Equal("", error.Pointer);
        Assert.Equal(new SourcePosition(1, 1), error.Start);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task CheckpointMetadataKeepsSafeLocationsAndIndependentErrors(string format)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("treasure.json")))!;
        doc["goal"]!["name"] = " ";
        var points = doc["checkpoints"]!;
        points[0]!["PRIVATE/~"] = "PRIVATE";
        points[1]!["id"] = "chest-A";
        points[1]!["useForStagnation"] = "PRIVATE";
        points[2]!.AsObject().Remove("condition");
        var text = doc.ToJsonString();
        var items = (await Check(text, format, "DisplayNameInvalid")).Diagnostics;
        Assert.Equal(["/goal/name", "/checkpoints/0", "/checkpoints/1/id", "/checkpoints/1/useForStagnation",
            "/checkpoints/2/condition"], items.Select(d => d.Pointer));
        Assert.Equal(["DisplayNameInvalid", "CheckpointFieldUnknown", "DuplicateCheckpointId", "CheckpointBooleanRequired",
            "CheckpointConditionInvalid"], items.Select(d => d.Code));
        AssertBounds(items[1], 1, text, "\"PRIVATE/~\"");
        Assert.All(items, d => Assert.NotNull(d.Start));
    }

    [Fact]
    public async Task PinnedScenarioRetainsItsLegacyPointerAndLocatesEachCheckpointOperand()
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("treasure.json")))!;
        var points = doc["checkpoints"]!;
        points[0]!["condition"]!["expected"] = JsonNode.Parse("""{"type":"bool","value":false}""");
        points[1]!["condition"]!["operator"] = "startsWith";
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        var path = Path.Combine(root.FullName, "plan.json");
        async Task<ValidationDiagnostics> Validate(string expected)
        {
            var bytes = Encoding.UTF8.GetBytes(doc.ToJsonString());
            await File.WriteAllBytesAsync(Path.Combine(root.FullName, "scenario.json"), bytes);
            plan["scenario"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await File.WriteAllTextAsync(path, plan.ToJsonString());
            var legacy = await new ContractValidatorAdapter(Validator).ValidateAsync(path, default);
            var (result, details) = await Validator.DiagnoseFileAsync(path);
            Assert.Equal(expected, legacy.Code);
            Assert.Equal("/checkpoints/0/condition", legacy.Pointer);
            Assert.Equal(legacy, result);
            Assert.All(details.Diagnostics, d => { Assert.Equal("entry/scenario", d.DocumentId); Assert.NotNull(d.Start); });
            Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(details));
            return details;
        }
        var mismatch = await Validate("TypeMismatch");
        Assert.Equal(["/checkpoints/0/condition/expected", "/checkpoints/1/condition/operator"],
            mismatch.Diagnostics.Select(d => d.Pointer));
        points[0]!["condition"]!["read"]!["target"] = JsonNode.Parse("""
            {"source":"object","selector":{"limit":1e308,"near":{"relativeToObjectId":"PRIVATE","maxDistance":-1e-500}}}
            """);
        var numbers = await Validate("IntegerRange");
        Assert.Equal(["IntegerRange", "SelectorDistanceInvalid"], numbers.Diagnostics.Select(d => d.Code));
        Assert.Equal(["/checkpoints/0/condition/read/target/selector/limit", "/checkpoints/0/condition/read/target/selector/near/maxDistance"],
            numbers.Diagnostics.Select(d => d.Pointer));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task PlannerErrorsFollowTheNestedDecisionWithoutUnrelatedAlternatives(string format)
    {
        var doc = JsonNode.Parse("""
            {"kind":"plannerDecision","schemaVersion":1,"runId":"","decisionRequestId":"id",
             "basedOnObservationId":"base","decision":{"kind":"finish","report":"PRIVATE"}}
            """)!;
        var report = await Check(doc.ToJsonString(), format);
        Assert.Collection(report.Diagnostics,
            d => { Assert.Equal("/runId", d.Pointer); Assert.Equal("InvalidPattern", d.Code); },
            d => { Assert.Equal("/decision/report", d.Pointer); Assert.Contains("stuck", d.Suggestions); });
        Assert.All(report.Diagnostics, d => Assert.NotNull(d.Start));

        doc["decision"] = JsonNode.Parse("""{"kind":"execute","mode":"single","action":{"kind":"ui","selector":{"role":{"value":"button"}},"operation":"PRIVATE"}}""");
        Assert.Equal(["/runId", "/decision/action/operation"],
            (await Check(doc.ToJsonString(), format)).Diagnostics.Select(d => d.Pointer));
        doc["decision"] = JsonNode.Parse("""{"kind":"wait","durationMilliseconds":-1}""");
        Assert.Equal(["/runId", "/decision/durationMilliseconds"],
            (await Check(doc.ToJsonString(), format)).Diagnostics.Select(d => d.Pointer));
        doc["decision"] = JsonNode.Parse("""{"kind":"wait","condition":{"kind":"time"},"timeoutMilliseconds":-1}""");
        Assert.Equal(["/runId", "/decision/condition/condition", "/decision/timeoutMilliseconds"],
            (await Check(doc.ToJsonString(), format)).Diagnostics.Select(d => d.Pointer));
        doc["decision"] = JsonNode.Parse("""{"kind":"execute","mode":"timed","segment":{"inputs":[]}}""");
        var timed = await Check(doc.ToJsonString(), format);
        Assert.Contains(timed.Diagnostics, d => d.Pointer == "/decision/segment/inputs");
        Assert.DoesNotContain(timed.Diagnostics, d => d.Pointer == "/decision/action");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ActionMapErrorsUseTheReferencedSchemaVersion(int version)
    {
        var doc = JsonNode.Parse("""
            {"kind":"plannerInput","schemaVersion":1,
             "actionDefinitions":{"sessionEpoch":0,"revision":-1,"context":"","actions":[]}}
            """)!;
        doc["actionDefinitions"]!["schemaVersion"] = version;
        var report = await Check(doc.ToJsonString());
        Assert.Equal(["/actionDefinitions/sessionEpoch", "/actionDefinitions/revision", "/actionDefinitions/context"],
            report.Diagnostics.Where(d => d.Pointer!.StartsWith("/actionDefinitions", StringComparison.Ordinal)).Select(d => d.Pointer));
    }

    [Fact]
    public async Task ActionDefinitionIntegersAreCheckedIndependently()
    {
        const string input = """
            {"kind":"plannerInput","actionDefinitions":{"revision":0.01,
              "actions":[{"valueSchema":{"minLength":1.2,"maxLength":1.3}}]}}
            """;
        var details = await Check(input, code: "IntegerRange");
        Assert.Equal(["/actionDefinitions/revision", "/actionDefinitions/actions/0/valueSchema/minLength",
            "/actionDefinitions/actions/0/valueSchema/maxLength"], details.Diagnostics.Select(d => d.Pointer));
    }

    [Fact]
    public async Task NumericValuesReportUnknownFieldsAtKeysWithoutBlamingValidNumbers()
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        var assertion = doc["goal"]!["success"]!;
        assertion["read"]!["field"] = "state.caretPosition";
        assertion["read"]!["valueType"]!["type"] = "integer";
        assertion["expected"] = JsonNode.Parse("""{"type":"integer","value":1}""");
        Assert.Empty((await Check(doc.ToJsonString(), code: "Valid")).Diagnostics);
        foreach (var format in new[] { "json", "yaml" })
        {
            assertion["expected"] = JsonNode.Parse("""{"type":"integer","value":1,"PRIVATEKEY":"PRIVATE","elementType":"number"}""");
            var text = doc.ToJsonString();
            var report = await Check(text, format);
            Assert.All(report.Diagnostics, d =>
            {
                Assert.Equal("UnknownProperty", d.Code);
                Assert.Equal("/goal/success/expected", d.Pointer);
            });
            Assert.Collection(report.Diagnostics,
                d => AssertBounds(d, 1, text, "\"PRIVATEKEY\""),
                d => AssertBounds(d, 1, text, "\"elementType\""));
        }
        assertion["expected"] = JsonNode.Parse("""{"type":"list","elementType":"number","value":[1e308],"PRIVATEKEY":"PRIVATE"}""");
        var list = Assert.Single((await Check(doc.ToJsonString())).Diagnostics);
        Assert.Equal("UnknownProperty", list.Code);
        Assert.Equal("/goal/success/expected", list.Pointer);
    }

    [Fact]
    public async Task PlannerInputReportsIndependentReadsWithNoSecretValues()
    {
        var input = await ExchangeContractsTests.PlannerInput();
        var reads = input["observation"]!["reads"]!.AsArray();
        reads.Add(reads[0]!.DeepClone());
        Assert.Empty((await Check(input.ToJsonString(), code: "Valid")).Diagnostics);
        reads[0]!["value"] = JsonNode.Parse("""{"type":"string","value":"PRIVATE"}""");
        reads[1]!["status"] = "stale";
        var details = await Check(input.ToJsonString(), code: "TypeMismatch");
        Assert.Collection(details.Diagnostics,
            d => { Assert.Equal("TypeMismatch", d.Code); Assert.Equal("/observation/reads/0/value/type", d.Pointer); },
            d => { Assert.Equal("ObservationShapeInvalid", d.Code); Assert.Equal("/observation/reads/1/status", d.Pointer); });
        Assert.All(details.Diagnostics, d => Assert.NotNull(d.Start));
        input["basedOnObservationId"] = "PRIVATE";
        var mismatch = await Check(input.ToJsonString(), code: "IdentityMismatch");
        Assert.Equal("/basedOnObservationId", mismatch.Diagnostics[0].Pointer);
        Assert.Equal(3, mismatch.Diagnostics.Count);
    }

    [Fact]
    public async Task IndependentSemanticFailuresKeepTheFirstLegacyCode()
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("type-mismatch.json")))!;
        doc["goal"]!["failure"] = JsonNode.Parse("""{"kind":"targets","target":{"source":"world"},"operator":"countEquals"}""");
        var report = await Check(doc.ToJsonString(), code: "TypeMismatch");
        Assert.Collection(report.Diagnostics,
            d => { Assert.Equal("TypeMismatch", d.Code); Assert.Equal("/goal/success/expected", d.Pointer); },
            d => { Assert.Equal("ConditionShapeInvalid", d.Code); Assert.Equal("/goal/failure", d.Pointer); });
    }

    [Theory]
    [InlineData("startsWith")]
    [InlineData("matches")]
    [InlineData("greaterThan")]
    [InlineData("contains")]
    [InlineData("sequenceEquals")]
    [InlineData("isEmpty")]
    public async Task IncompatibleOperatorPointsAtTheOperator(string op)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        var assertion = doc["goal"]!["success"]!.AsObject();
        assertion["operator"] = op;
        if (op == "isEmpty") assertion.Remove("expected");
        var text = doc.ToJsonString();
        var d = Assert.Single((await Check(text, code: "TypeMismatch")).Diagnostics);
        Assert.Equal("/goal/success/operator", d.Pointer);
        AssertBounds(d, 1, text, JsonSerializer.Serialize(op));
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task InvalidReadDoesNotBlameTheOriginalExpectedValue(string format)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        var read = doc["goal"]!["success"]!["read"]!;
        read["valueType"]!["type"] = "string";
        var d = Assert.Single((await Check(doc.ToJsonString(), format, "TypeMismatch")).Diagnostics);
        Assert.Equal("/goal/success/read/valueType", d.Pointer);
        read["field"] = "PRIVATE";
        var field = Assert.Single((await Check(doc.ToJsonString(), format, "TypeMismatch")).Diagnostics);
        Assert.Equal("/goal/success/read/field", field.Pointer);
        Assert.Equal("UnknownStandardField", field.Code);
    }

    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    public async Task NavigationDiagnosticsSeparateIndependentRulesAndRetainTheFirstCode(string format)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("navigation-environment.json")))!;
        var nav = doc["navigation"]!;
        nav["preparation"]!["fixtureId"] = "PRIVATE";
        var fixture = Assert.Single((await Check(doc.ToJsonString(), format, "NavigationFixtureMismatch")).Diagnostics);
        Assert.Equal("/navigation/preparation/fixtureId", fixture.Pointer);
        nav["arrival"]!["speedTolerance"] = 5;
        var limits = await Check(doc.ToJsonString(), format, "NavigationLimitInvalid");
        Assert.Equal(["/navigation/arrival/speedTolerance", fixture.Pointer], limits.Diagnostics.Select(d => d.Pointer));
        nav["capsule"]!["radius"] = 1.2;
        var text = doc.ToJsonString();
        var combined = (await Check(text, format, "NavigationShapeInvalid")).Diagnostics;
        Assert.Equal(["/navigation/capsule/radius", "/navigation/arrival/speedTolerance", fixture.Pointer],
            combined.Select(d => d.Pointer));
        Assert.Equal(["NavigationShapeInvalid", "NavigationLimitInvalid", "NavigationFixtureMismatch"], combined.Select(d => d.Code));
        Assert.Equal(3, combined.Select(d => d.Message).Distinct().Count());
        Assert.All(combined.Take(2), d => Assert.DoesNotContain(d.Suggestions, s => s.Contains("fixtureId")));
        AssertBounds(combined[0], 1, text, "1.2");
    }

    [Fact]
    public async Task NavigationDiagnosticsLeaveDependentGeometryUntilTheBasisAndBoundsAreValid()
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("navigation-environment.json")))!;
        var nav = doc["navigation"]!;
        nav["plane"]!["up"]!["y"] = 2;
        nav["movement"]!["relativeTo"] = "camera";
        nav["survey"]!["min"]!["x"] = 10;
        nav["targets"]![0]!["domainId"] = nav["actorDomainId"]!.DeepClone();
        var report = await Check(doc.ToJsonString(), code: "NavigationBasisInvalid");
        Assert.Equal(["NavigationBasisInvalid", "NavigationBasisRequired", "NavigationRegionInvalid", "NavigationIdentityInvalid"],
            report.Diagnostics.Select(d => d.Code));
        Assert.Equal(["/navigation/plane", "/navigation/movement/relativeTo", "/navigation/survey", "/navigation/targets/0/domainId"],
            report.Diagnostics.Select(d => d.Pointer));
    }

    [Fact]
    public async Task NavigationReadAndPointFailuresUseTheOriginalComponentAndIndex()
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("navigation-environment.json")))!;
        var nav = doc["navigation"]!;
        nav["motion"]!["velocity"]!["x"]!["valueType"]!["type"] = "bool";
        nav["motion"]!["grounded"]!["valueType"]!["type"] = "number";
        nav["targets"]![0]!["approachPoints"]![0]!["x"] = 100;
        var report = await Check(doc.ToJsonString(), code: "NavigationObservationInvalid");
        Assert.Equal(["/navigation/motion/velocity/x/valueType", "/navigation/motion/grounded/valueType",
            "/navigation/targets/0/approachPoints/0"], report.Diagnostics.Select(d => d.Pointer));
        Assert.Equal("NavigationApproachInvalid", report.Diagnostics[^1].Code);
        Assert.All(report.Diagnostics, d => Assert.NotNull(d.Start));
    }

    [Theory]
    [InlineData("json", 2, false)]
    [InlineData("yaml", 20, false)]
    [InlineData("json", 21, true)]
    public async Task InvalidCollectionMembersUseElementLocationsAndTheSameLimit(string format, int count, bool truncated)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        var assertion = doc["goal"]!["success"]!;
        var read = assertion["read"]!.AsObject();
        read.Remove("field");
        read["region"] = "observe";
        read["name"] = "counts";
        read["valueType"] = JsonNode.Parse("""{"type":"list","elementType":"integer"}""");
        var expected = assertion["expected"] = JsonNode.Parse("""{"type":"list","elementType":"integer","value":[1,2,3]}""")!;
        Assert.Empty((await Check(doc.ToJsonString(), format, "Valid")).Diagnostics);
        var numbers = new JsonArray(1);
        for (int i = 0; i < count; i++) numbers.Add(i + 2.5);
        expected["value"] = numbers;
        var text = doc.ToJsonString();
        var details = await Check(text, format, "IntegerRange");
        Assert.Equal(truncated, details.Truncated);
        Assert.Equal(Math.Min(count, details.Limit), details.Diagnostics.Count);
        for (int i = 0; i < details.Diagnostics.Count; i++)
        {
            var d = details.Diagnostics[i];
            Assert.Equal("IntegerRange", d.Code);
            Assert.Equal("/goal/success/expected/value/" + (i + 1), d.Pointer);
            AssertBounds(d, 1, text, numbers[i + 1]!.ToJsonString());
        }
    }

    [Theory]
    [InlineData("[1,2,1,2]", "SetDuplicate", 2, 3)]
    [InlineData("[null,2,1.2]", "ValueShapeInvalid", 0, 2)]
    public async Task NumericSetsCheckEachMemberBeforeUniqueness(string members, string code, int first, int second)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        var expected = JsonNode.Parse("""{"type":"set","elementType":"integer"}""")!;
        expected["value"] = JsonNode.Parse(members);
        doc["goal"]!["success"]!["expected"] = expected;
        var report = await Check(doc.ToJsonString(), code: code);
        const string path = "/goal/success/expected/value/";
        Assert.Equal([path + first, path + second], report.Diagnostics.Select(d => d.Pointer));
        Assert.All(report.Diagnostics, d => Assert.NotNull(d.Start));
        Assert.Equal(code, report.Diagnostics[0].Code);
    }

    [Theory]
    [InlineData(ValidationDiagnostics.Maximum, false)]
    [InlineData(ValidationDiagnostics.Maximum + 1, true)]
    public async Task LimitAndOmissionFlagSelectTheFirstSourceLocations(int count, bool truncated)
    {
        var doc = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("scenario.json")))!;
        doc["constraints"]!["allowedActionIds"] = new JsonArray(Enumerable.Range(0, count).Select(_ => (JsonNode)42).ToArray());
        var details = await Check(doc.ToJsonString());
        Assert.Equal(truncated, details.Truncated);
        Assert.Equal(ValidationDiagnostics.Maximum, details.Diagnostics.Count);
        Assert.Equal(Enumerable.Range(0, details.Limit).Select(i => "/constraints/allowedActionIds/" + i),
            details.Diagnostics.Select(d => d.Pointer));
    }

    [Fact]
    public async Task AmbiguousDecisionsKeepIndependentEnvelopeErrors()
    {
        var doc = JsonNode.Parse("""
            {"kind":"plannerDecision","schemaVersion":1,"runId":"","decisionRequestId":"id",
             "basedOnObservationId":"base","decision":{"kind":"wait","durationMilliseconds":-1,"PRIVATE":true}}
            """)!;
        var report = await Check(doc.ToJsonString());
        Assert.Equal(["/runId", "/decision/durationMilliseconds", "/decision"], report.Diagnostics.Select(d => d.Pointer));
        Assert.Equal("UnknownProperty", report.Diagnostics[2].Code);
        doc["decision"] = JsonNode.Parse("""{"kind":"PRIVATE"}""");
        Assert.Equal(["/runId", "/decision/kind"], (await Check(doc.ToJsonString())).Diagnostics.Select(d => d.Pointer));
        doc["decision"] = JsonNode.Parse("""{"kind":"execute"}""");
        Assert.Equal(["/runId", "/decision/mode"], (await Check(doc.ToJsonString())).Diagnostics.Select(d => d.Pointer));
    }

    [Fact]
    public async Task TimedInputErrorsAreIndependentWithinTheSameSegment()
    {
        var doc = JsonNode.Parse("""
            {"kind":"plannerDecision","schemaVersion":1,"runId":"run","decisionRequestId":"id","basedOnObservationId":"base",
             "decision":{"kind":"execute","mode":"timed","segment":{"schemaVersion":1,"durationMilliseconds":1,
             "maxLatenessMilliseconds":0,"executionTimeoutMilliseconds":1000,"cleanupTimeoutMilliseconds":1000,
             "inputs":[{"offsetMilliseconds":2,"kind":2,"operation":1,"target":"Space"},
                       {"offsetMilliseconds":3,"kind":2,"operation":1,"target":"Space"}]}}}
            """)!;
        var inputs = doc["decision"]!["segment"]!["inputs"]!.AsArray();
        const string prefix = "/decision/segment/inputs/";
        var errors = await Check(doc.ToJsonString(), code: "SegmentTimingInvalid");
        Assert.Equal([prefix + "0/offsetMilliseconds", prefix + "1/offsetMilliseconds"], errors.Diagnostics.Select(d => d.Pointer));
        inputs[1]!["offsetMilliseconds"] = 1;
        Assert.Single((await Check(doc.ToJsonString(), code: "SegmentTimingInvalid")).Diagnostics);
        inputs[0]!["offsetMilliseconds"] = 0;
        Assert.Empty((await Check(doc.ToJsonString(), code: "Valid")).Diagnostics);
        foreach (var input in inputs)
        {
            input!["kind"] = 6;
            input["operation"] = 10;
            input["target"] = "";
        }
        var forbidden = await Check(doc.ToJsonString(), code: "ActionForbidden");
        Assert.Equal([prefix + "0/kind", prefix + "1/kind"], forbidden.Diagnostics.Select(d => d.Pointer));
    }

    [Fact]
    public async Task AllCheckpointBoundsUseTheAdmittedRecordingWithoutCascading()
    {
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        await CopyReference("scenario.json");
        await CopyReference("recording.json");
        var points = plan["checkpoints"]!.AsArray();
        points.Add(points[0]!.DeepClone());
        points[0]!["beforeStep"] = 2;
        points[1]!["beforeStep"] = 3;
        var invalid = await Check(plan.ToJsonString(), code: "RecordingRangeInvalid");
        Assert.Equal(["/checkpoints/0/beforeStep", "/checkpoints/1/beforeStep"], invalid.Diagnostics.Select(d => d.Pointer));
        points[1]!["beforeStep"] = 1;
        Assert.Single((await Check(plan.ToJsonString(), code: "RecordingRangeInvalid")).Diagnostics);
        points[0]!["beforeStep"] = 0;
        Assert.Empty((await Check(plan.ToJsonString(), code: "Valid")).Diagnostics);
    }

    [Fact]
    public async Task PinnedReferenceDiagnosticsUseItsOwnBytesAndSafeIdentifier()
    {
        var path = Path.Combine(root.FullName, "PRIVATE.yaml");
        var data = Encoding.UTF8.GetBytes("kind: scenario\r\nname: PRIVATE\r\nschemaVersion: 2");
        await File.WriteAllBytesAsync(path, data);
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        plan["scenario"]!["path"] = "PRIVATE.yaml";
        plan["scenario"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(data));
        var input = Path.Combine(root.FullName, "plan.json");
        await File.WriteAllTextAsync(input, plan.ToJsonString());
        var (result, details) = await Validator.DiagnoseFileAsync(input);
        Assert.Equal("SchemaInvalid", result.Code);
        Assert.All(details.Diagnostics, d => Assert.Equal("entry/scenario", d.DocumentId));
        var version = Assert.Single(details.Diagnostics, d => d.Pointer == "/schemaVersion");
        Assert.Equal(new SourcePosition(3, 16), version.Start);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(details));
        await File.AppendAllTextAsync(path, "\r\n");
        var mismatch = Assert.Single((await Validator.DiagnoseFileAsync(input)).Details.Diagnostics);
        Assert.Equal("entry", mismatch.DocumentId);
        Assert.Equal("HashMismatch", mismatch.Code);
        Assert.Equal("/scenario/sha256", mismatch.Pointer);
    }

    [Fact]
    public async Task RecordingDiagnosticsExcludeSuccessfulNegationsAndOtherTargets()
    {
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        await CopyReference("scenario.json");
        var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("recording.json")))!;
        var step = recording["steps"]![0]!;
        step["action"] = "set_value";
        step["sensitive"] = true;
        var missing = Assert.Single((await Validate()).Diagnostics);
        Assert.Equal("entry/recording", missing.DocumentId);
        Assert.Equal("RequiredProperty", missing.Code);
        Assert.Equal("/steps/0/secretKey", missing.Pointer);
        Assert.DoesNotContain("value", missing.Suggestions);
        step["secretKey"] = "PRIVATE";
        Assert.Empty((await Validate("Valid")).Diagnostics);
        step["value"] = "PRIVATE";
        var forbidden = Assert.Single((await Validate()).Diagnostics);
        Assert.Equal("ForbiddenProperty", forbidden.Code);
        Assert.Equal("/steps/0/value", forbidden.Pointer);
        Assert.NotNull(forbidden.Start);

        step.AsObject().Remove("value");
        step["target"]!["name"] = 9;
        var invalid = Assert.Single((await Validate()).Diagnostics);
        Assert.Equal("/steps/0/target/name", invalid.Pointer);
        Assert.Equal("InvalidType", invalid.Code);

        Task<ValidationDiagnostics> Validate(string expected = "SchemaInvalid") => CheckRecording(recording, plan, expected);
    }

    private async Task<ValidationDiagnostics> CheckRecording(JsonNode recording, JsonNode plan, string expected = "SchemaInvalid")
    {
        var bytes = Encoding.UTF8.GetBytes(recording.ToJsonString());
        await File.WriteAllBytesAsync(Path.Combine(root.FullName, "recording.json"), bytes);
        plan["recording"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var input = Path.Combine(root.FullName, "plan.json");
        await File.WriteAllTextAsync(input, plan.ToJsonString());
        var legacy = await new ContractValidatorAdapter(Validator).ValidateAsync(input, default);
        var (result, details) = await Validator.DiagnoseFileAsync(input);
        Assert.Equal(expected, legacy.Code);
        Assert.Equal(legacy, result);
        Assert.All(details.Diagnostics, d => Assert.Equal("entry/recording", d.DocumentId));
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(details));
        return details;
    }

    [Theory]
    [InlineData(1, "select")]
    [InlineData(1, "press_key")]
    [InlineData(1, "set_checked")]
    [InlineData(2, "select")]
    [InlineData(2, "press_key")]
    [InlineData(2, "set_checked")]
    public async Task SensitiveRecordingNeverSuggestsSupplyingAnInlineValue(int version, string action)
    {
        var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("recording.json")))!;
        recording["schemaVersion"] = version;
        var step = recording["steps"]![0]!;
        step["action"] = action;
        step["sensitive"] = true;
        step["secretKey"] = "PRIVATE";
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        await CopyReference("scenario.json");
        foreach (var value in new JsonNode?[] { null, JsonValue.Create("PRIVATE"), JsonValue.Create(123) })
        {
            if (value is not null) step["value"] = value;
            var diagnostics = (await CheckRecording(recording, plan)).Diagnostics;
            var invalid = Assert.Single(diagnostics, d => d.Pointer == "/steps/0/action");
            Assert.Equal("InvalidChoice", invalid.Code);
            Assert.Equal(["set_value"], invalid.Suggestions);
            Assert.Equal(value is null ? 1 : 2, diagnostics.Count);
            if (value is not null)
            {
                var forbidden = Assert.Single(diagnostics, d => d.Pointer == "/steps/0/value");
                Assert.Equal("ForbiddenProperty", forbidden.Code);
            }
        }
    }

    [Fact]
    public async Task RecordingActionHintsRespectFocusSensitivityAndVersion()
    {
        var recording = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("recording.json")))!;
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        await CopyReference("scenario.json");
        var step = recording["steps"]![0]!.AsObject();
        step["action"] = "press_key";
        step["target"] = new JsonObject { ["currentFocus"] = true };
        var missing = Assert.Single((await CheckRecording(recording, plan)).Diagnostics);
        Assert.Equal("RequiredProperty", missing.Code);
        Assert.Equal("/steps/0/value", missing.Pointer);

        step["secretKey"] = "PRIVATE";
        step["sensitive"] = true;
        var conflict = Assert.Single((await CheckRecording(recording, plan)).Diagnostics);
        Assert.Equal("RecordingActionInvalid", conflict.Code);
        Assert.Equal("/steps/0/action", conflict.Pointer);
        Assert.NotNull(DiagnosticHelp.Explain(conflict.Code));
        step.Remove("target");
        step["action"] = "game_input";
        step["operation"] = "text_input";
        step["arguments"] = new JsonObject();
        var v1 = Assert.Single((await CheckRecording(recording, plan)).Diagnostics);
        Assert.Equal("/steps/0/action", v1.Pointer);
        Assert.DoesNotContain("game_input", v1.Suggestions);
        recording["schemaVersion"] = 2;
        Assert.Empty((await CheckRecording(recording, plan, "Valid")).Diagnostics);
    }

    private async Task<JsonObject> CopyReference(string name)
    {
        var bytes = await File.ReadAllBytesAsync(Fixture(name));
        await File.WriteAllBytesAsync(Path.Combine(root.FullName, name), bytes);
        return new() { ["path"] = name, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)) };
    }

    [Fact]
    public async Task StandaloneRecordingRetainsThePlatformLookupComparer()
    {
        await CopyReference("recording.json");
        var path = Path.Combine(root.FullName, "recording.json");
        var report = await Validator.ValidateRecordingFileAsync(path);
        Assert.True(report.IsValid);
        // A temporary directory can itself be reached through a link (e.g. /var on macOS).
        // Vary only the filename case on the admitted path when checking the comparer.
        var resolved = new AllowedPaths([root.FullName]).Resolve(path, root.FullName);
        var entry = Assert.Single(report.Files);
        Assert.Equal(resolved, entry.Key);
        Assert.Equal(resolved, entry.Value.Path);
        Assert.True(report.Files.ContainsKey(resolved));
        var alternate = Path.Combine(Path.GetDirectoryName(resolved)!, "RECORDING.json");
        Assert.Equal(OperatingSystem.IsWindows(), report.Files.ContainsKey(alternate));
    }

    [Theory]
    [InlineData("adoptionEvidence")]
    [InlineData("run")]
    [InlineData("scenarioRegistry")]
    public async Task IdentityErrorsPointToTheMismatchingDeclaration(string kind)
    {
        var scenario = await CopyReference("scenario.json");
        var environment = await CopyReference("environment.json");
        var entry = kind switch
        {
            "adoptionEvidence" => new JsonObject
            {
                ["kind"] = kind, ["schemaVersion"] = 1, ["plan"] = await CopyReference("plan.json"),
                ["scenario"] = scenario, ["recording"] = await CopyReference("recording.json"),
                ["testRunId"] = "trial", ["completion"] = "afterPlan", ["planCompleted"] = true,
                ["goalVerified"] = true, ["postProcessingComplete"] = true, ["aiUsed"] = false
            },
            "run" => new JsonObject
            {
                ["kind"] = kind, ["schemaVersion"] = 1, ["scenario"] = scenario, ["environment"] = environment,
                ["mode"] = "Explore", ["runId"] = "trial", ["executionState"] = "Created", ["startedAt"] = "2025-01-01T00:00:00Z"
            },
            _ => JsonNode.Parse(await File.ReadAllTextAsync(Fixture("registry.json")))!.AsObject()
        };
        if (kind != "scenarioRegistry")
            entry["identity"] = new JsonObject
            {
                ["scenarioId"] = "shop.purchase", ["definitionVersion"] = "v1", ["buildId"] = "fixture-build-A",
                ["scenarioSha256"] = scenario["sha256"]!.DeepClone(), ["environmentSha256"] = environment["sha256"]!.DeepClone()
            };
        var declaration = entry["identity"] ?? entry["scenarios"]![0]!;
        var pointer = kind == "scenarioRegistry" ? "/scenarios/0/" : "/identity/";
        Assert.Empty((await Check(entry.ToJsonString(), code: "Valid")).Diagnostics);
        foreach (var field in new[] { "scenarioId", "definitionVersion", "scenarioSha256" })
        {
            if (declaration[field] is not { } original) continue;
            var replacement = field == "scenarioSha256" ? new string('a', 64) : "PRIVATE";
            declaration[field] = replacement;
            var text = entry.ToJsonString();
            var d = Assert.Single((await Check(text, code: "IdentityMismatch")).Diagnostics);
            Assert.Equal(pointer + field, d.Pointer);
            AssertBounds(d, 1, text, JsonSerializer.Serialize(replacement));
            declaration[field] = original;
        }
        declaration["scenarioId"] = "other";
        declaration["definitionVersion"] = "v2";
        var both = await Check(entry.ToJsonString(), code: "IdentityMismatch");
        Assert.Equal([pointer + "scenarioId", pointer + "definitionVersion"], both.Diagnostics.Select(d => d.Pointer));
    }

    [Fact]
    public async Task OutsideReferencePreventsReadingItOrAnyLaterDocument()
    {
        var dir = root.CreateSubdirectory("inside");
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Fixture("plan.json")))!;
        plan["scenario"]!["path"] = "../PRIVATE.json";
        await File.WriteAllTextAsync(Path.Combine(root.FullName, "PRIVATE.json"), "invalid");
        var file = Path.Combine(dir.FullName, "plan.json");
        await File.WriteAllTextAsync(file, plan.ToJsonString());
        var calls = new List<string>();
        var validator = new StaticContractValidator([dir.FullName], p => { calls.Add(Path.GetFileName(p)); return p; });
        var (result, details) = await validator.DiagnoseFileAsync(file);
        Assert.Equal("PathOutsideAllowedRoots", result.Code);
        Assert.Equal(["plan.json", "PRIVATE.json"], calls);
        var d = Assert.Single(details.Diagnostics);
        Assert.Equal("/scenario/path", d.Pointer);
        Assert.Equal("entry", d.DocumentId);
        Assert.DoesNotContain("PRIVATE", JsonSerializer.Serialize(details));
    }
}
