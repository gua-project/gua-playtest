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
