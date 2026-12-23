using System.Text;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Json.Pointer;
using Json.Schema;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class AuthoringCliTests : IDisposable
{
    private static readonly string Repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
    private static readonly string Fixtures = Path.Combine(Repository, "fixtures/contracts");
    private readonly DirectoryInfo root = Directory.CreateDirectory(Path.Combine(Repository, "TestResults", Guid.NewGuid().ToString("N")));
    public void Dispose() => root.Delete(true);

    private static async Task<(int Exit, string Output, string Error)> Invoke(string[] args, CancellationToken token = default)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(args, output, error, token);
        return (exit, output.ToString(), error.ToString());
    }

    [Theory]
    [InlineData("scenario.json", "Valid", 0)]
    [InlineData("scenario.yaml", "Valid", 0)]
    [InlineData("unknown-goal-field.json", "SchemaInvalid", 2)]
    [InlineData("type-mismatch.json", "TypeMismatch", 2)]
    [InlineData("duplicate.json", "DuplicateKey", 2)]
    [InlineData("bad-hash.json", "HashMismatch", 2)]
    public async Task DiagnosticsAreOptInAndPreserveStreams(string file, string code, int exit)
    {
        string[] args = ["validate", "--allow-root", Fixtures, Path.Combine(Fixtures, file)];
        var status = exit == 0 ? "Valid" : "Invalid";
        var legacy = await Invoke(["--json", .. args]);
        Assert.Equal(exit, legacy.Exit);
        Assert.Equal($$"""{"status":"{{status}}","code":"{{code}}","details":null}""" + Environment.NewLine, legacy.Output);
        Assert.Equal(exit == 0 ? "" : code + Environment.NewLine, legacy.Error);
        var detailed = await Invoke([.. args, "--json", "--diagnostics"]);
        Assert.Equal(legacy.Exit, detailed.Exit);
        Assert.Equal(legacy.Error, detailed.Error);
        var doc = JsonNode.Parse(detailed.Output)!;
        Assert.Equal(status, doc["status"]!.GetValue<string>());
        Assert.Equal(code, doc["code"]!.GetValue<string>());
        var details = doc["details"]!;
        Assert.Equal(1, details["version"]!.GetValue<int>());
        Assert.False(details["truncated"]!.GetValue<bool>());
        Assert.Equal(exit == 0, details["diagnostics"]!.AsArray().Count == 0);
        Assert.DoesNotContain(Fixtures, detailed.Output);
    }

    [Fact]
    public async Task TextPointsToBothMistakesAndExplainNeverEchoesArguments()
    {
        var path = Path.Combine(root.FullName, "PRIVATE-input.yaml");
        await File.WriteAllTextAsync(path, "kind: scenario\nschemaVersion: 1\nscenarioId: id\ndefinitionVersion: v1\nname: 購入\ngoal: {PRIVATE_key: PRIVATE_value}\nconstraints: {maxDurationMilliseconds: 1, maxActions: -1}");
        var text = await Invoke(["validate", "--allow-root", root.FullName, path]);
        Assert.Equal(2, text.Exit);
        Assert.Equal("Invalid: SchemaInvalid" + Environment.NewLine, text.Output);
        Assert.Contains("entry:6:", text.Error);
        Assert.Contains("/goal/objective", text.Error);
        Assert.Contains("/constraints/maxActions", text.Error);
        Assert.Contains("explain", text.Error);
        Assert.DoesNotContain("PRIVATE", text.Error);
        Assert.DoesNotContain(root.FullName, text.Error);
        var explanation = await Invoke(["explain", "RequiredProperty", "--json"]);
        Assert.Equal(0, explanation.Exit);
        Assert.Empty(explanation.Error);
        var details = JsonNode.Parse(explanation.Output)!["details"]!;
        Assert.Contains("objective", details["example"]!.GetValue<string>());
        Assert.NotEmpty(details["message"]!.GetValue<string>());
        var bad = await Invoke(["explain", "PRIVATE_CODE"]);
        Assert.Equal(2, bad.Exit);
        Assert.DoesNotContain("PRIVATE", bad.Output + bad.Error);
    }

    [Fact]
    public async Task DiagnosticsDoNotChangeInterruptionsProviderRefusalsOrArgumentHandling()
    {
        var file = Path.Combine(root.FullName, "input.json");
        var plan = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(Fixtures, "plan.json")))!;
        plan["scenario"]!["path"] = Path.Combine(Fixtures, "scenario.json");
        await File.WriteAllTextAsync(file, plan.ToJsonString());
        string[] command = ["validate", "--json", "--allow-root", root.FullName, file];
        var old = await Invoke(command);
        var refused = await Invoke([.. command, "--diagnostics"]);
        Assert.Equal(2, old.Exit);
        Assert.Equal(old.Exit, refused.Exit);
        Assert.Equal(old.Error, refused.Error);
        var failure = JsonNode.Parse(refused.Output)!;
        Assert.Equal(JsonNode.Parse(old.Output)!["code"]!.ToString(), failure["code"]!.ToString());
        Assert.Equal("/scenario/path", Assert.Single(failure["details"]!["diagnostics"]!.AsArray())!["pointer"]!.ToString());
        Assert.DoesNotContain(Repository, refused.Output + refused.Error);
        var interrupted = await Invoke([.. command, "--diagnostics"], new CancellationToken(true));
        Assert.Equal(4, interrupted.Exit);
        Assert.Equal("validation-interrupted" + Environment.NewLine, interrupted.Error);
        var document = JsonNode.Parse(interrupted.Output)!;
        Assert.Equal("Interrupted", document["status"]!.ToString());
        Assert.Null(Assert.Single(document["details"]!["diagnostics"]!.AsArray())!["start"]);
        Assert.Equal(2, (await Invoke(["validate", "--diagnostics", file])).Exit);
        Assert.Equal(2, (await Invoke([.. command, "--diagnostics", "--diagnostics"])).Exit);
        Assert.Equal(2, (await Invoke([.. command, "--json"])).Exit);
    }

    [Theory]
    [InlineData("json", "enumType")]
    [InlineData("yaml", "elementType")]
    public async Task DiagnosticsPreserveEarlierFailureWhenLaterDecimalConversionFails(string extension, string field)
    {
        var file = Path.Combine(root.FullName, "PRIVATE." + extension);
        const string document = """
            {"kind":"scenario", "schemaVersion":1.1,
             "goal":{"success":{"kind":"assertion","expected":{"type":"integer","value":2,"FIELD":1e308}}}}
            """;
        await File.WriteAllTextAsync(file, document.Replace("FIELD", field));
        string[] args = ["validate", "--json", "--allow-root", root.FullName, file];
        var legacy = await Invoke(args);
        var detailed = await Invoke([.. args, "--diagnostics"]);
        Assert.Equal(2, legacy.Exit);
        Assert.Equal("IntegerRange" + Environment.NewLine, legacy.Error);
        Assert.Equal((legacy.Exit, legacy.Error), (detailed.Exit, detailed.Error));
        var result = JsonNode.Parse(detailed.Output)!;
        Assert.Equal("Invalid", result["status"]!.ToString());
        Assert.Equal("IntegerRange", result["code"]!.ToString());
        Assert.Equal("/schemaVersion", Assert.Single(result["details"]!["diagnostics"]!.AsArray())!["pointer"]!.ToString());
        Assert.DoesNotContain("PRIVATE", detailed.Output + detailed.Error);
        Assert.DoesNotContain("1e308", detailed.Output + detailed.Error);
    }

    [Fact]
    public async Task CheckpointErrorsRetainTheLegacyJsonUnlessDetailsAreRequested()
    {
        var file = Path.Combine(root.FullName, "PRIVATE.yaml");
        var scenario = await File.ReadAllTextAsync(Path.Combine(Fixtures, "treasure.yaml"));
        await File.WriteAllTextAsync(file, scenario.Replace("chest-C", "PRIVATE").Replace("type: string, value: C", "type: bool, value: true"));
        string[] args = ["validate", "--json", "--allow-root", root.FullName, file];
        var legacy = await Invoke(args);
        Assert.Equal(2, legacy.Exit);
        Assert.Equal("TypeMismatch" + Environment.NewLine, legacy.Error);
        Assert.Equal("""
            {"status":"Invalid","code":"TypeMismatch","details":{"pointer":"/checkpoints/2/condition","message":"Match the checkpoint operator and expected value to the declared read type."}}
            """ + Environment.NewLine, legacy.Output);
        var detailed = await Invoke([.. args, "--diagnostics"]);
        Assert.Equal((legacy.Exit, legacy.Error), (detailed.Exit, detailed.Error));
        Assert.DoesNotContain("PRIVATE", detailed.Output);
        var response = JsonNode.Parse(detailed.Output)!;
        Assert.Equal("TypeMismatch", response["code"]!.GetValue<string>());
        var d = Assert.Single(response["details"]!["diagnostics"]!.AsArray())!;
        Assert.Equal("/checkpoints/2/condition/expected", d["pointer"]!.GetValue<string>());
        Assert.NotNull(d["start"]);
    }

    private async Task<JsonNode> Export()
    {
        var response = await Invoke(["schema", "export", "--json", "--output", root.FullName]);
        Assert.Equal(0, response.Exit);
        Assert.Empty(response.Error);
        var doc = JsonNode.Parse(response.Output)!;
        Assert.Equal("SchemasExported", doc["code"]!.ToString());
        var manifest = JsonNode.Parse(await File.ReadAllBytesAsync(Path.Combine(root.FullName, "manifest.json")))!;
        Assert.True(JsonNode.DeepEquals(manifest, doc["details"]));
        return manifest;
    }

    [Fact]
    public async Task ExportClosesEveryRefLocallyAndPreservesUpstreamNotice()
    {
        var manifest = await Export();
        var version = JsonNode.Parse((await Invoke(["--version", "--json"])).Output)!;
        Assert.Equal(version["version"]!.ToString(), manifest["cliVersion"]!.ToString());
        Assert.Equal(1, manifest["schemaVersion"]!.GetValue<int>());
        Assert.Equal("1.1.1", manifest["guaSchemaVersion"]!.ToString());
        Assert.Equal(File.ReadAllBytes(Path.Combine(Repository, "docs/schemas/gua-1.1.1/LICENSE")),
            File.ReadAllBytes(Path.Combine(root.FullName, "Gua.LICENSE")));
        var files = manifest["schemas"]!.AsArray().ToDictionary(
            n => n!.ToString(), n => JsonNode.Parse(File.ReadAllBytes(Path.Combine(root.FullName, n!.ToString())))!);
        foreach (var name in new[] { "scenario", "environment", "replay-plan" })
        {
            var schema = files[name + ".schema.json"];
            Assert.Equal(1, schema["properties"]!["schemaVersion"]!["const"]!.GetValue<int>());
            Assert.False(schema["additionalProperties"]!.GetValue<bool>());
        }
        foreach (var file in files.Values) Check(file, file);

        void Check(JsonNode? node, JsonNode owner)
        {
            if (node is JsonObject map)
            {
                Assert.False(map.ContainsKey("$id"));
                if (map["$ref"] is { } reference)
                {
                    var parts = reference.ToString().Split('#');
                    Assert.DoesNotContain(":", parts[0]);
                    Assert.Equal(Path.GetFileName(parts[0]), parts[0]);
                    var target = parts[0] == "" ? owner : files[parts[0]];
                    if (parts.Length == 2) Assert.True(JsonPointer.Parse(parts[1]).TryEvaluate(target, out _));
                }
                foreach (var field in map) Check(field.Value, owner);
            }
            if (node is JsonArray list) foreach (var item in list) Check(item, owner);
        }
    }

    [Fact]
    public async Task ExportedExamplesAgreeOnShapeAndLeaveSemanticsAndHashesToValidate()
    {
        var manifest = await Export();
        var options = new EvaluationOptions { RequireFormatValidation = true };
        options.SchemaRegistry.Fetch = _ => throw new InvalidOperationException("Unexpected external reference");
        var schemas = new Dictionary<string, JsonSchema>();
        foreach (var name in manifest["schemas"]!.AsArray().Select(s => s!.ToString()))
        {
            var path = Path.Combine(root.FullName, name);
            // A Windows drive path used directly as a Uri treats '#' in relative
            // refs as part of the filename. Register an explicit file: base URI.
            var schema = JsonSchema.FromText(await File.ReadAllTextAsync(path));
            schemas.Add(name, schema);
            options.SchemaRegistry.Register(new Uri(new Uri(path).AbsoluteUri), schema);
        }
        var examples = Path.Combine(root.FullName, "examples");
        foreach (var name in new[] { "scenario.json", "scenario.yaml", "typo.scenario.json", "typo.scenario.yaml", "environment.json", "plan.json" })
        {
            var path = Path.Combine(examples, name);
            var (_, doc) = ContractJson.Inspect(await File.ReadAllBytesAsync(path), Path.GetExtension(path));
            Assert.NotNull(doc);
            Assert.False(doc.ContainsKey("$schema"));
            var schema = schemas[(name switch { "environment.json" => "environment", "plan.json" => "replay-plan", _ => "scenario" }) + ".schema.json"];
            var valid = !name.StartsWith("typo.", StringComparison.Ordinal);
            Assert.Equal(valid, schema.Evaluate(doc, options).IsValid);
            var result = await Validate(path, valid ? "Valid" : "SchemaInvalid");
            if (valid) Assert.Empty(result);
            else
            {
                Assert.Equal(3, result.Count);
                Assert.Contains(result, d => d!["pointer"]!.ToString() == "/goal/objective");
                var choice = Assert.Single(result, d => d!["code"]!.ToString() == "InvalidChoice")!;
                Assert.Equal("/goal/success/operator", choice["pointer"]!.ToString());
                Assert.Contains(choice["suggestions"]!.AsArray(), s => s!.ToString() == "exists");
            }
        }
        var mismatch = Path.Combine(Fixtures, "type-mismatch.json");
        Assert.True(schemas["scenario.schema.json"].Evaluate(JsonNode.Parse(File.ReadAllBytes(mismatch)), options).IsValid);
        await Validate(mismatch, "TypeMismatch");
        var duplicate = Path.Combine(Fixtures, "duplicate-checkpoint.json");
        Assert.True(schemas["scenario.schema.json"].Evaluate(JsonNode.Parse(File.ReadAllBytes(duplicate)), options).IsValid);
        var duplicateId = Assert.Single(await Validate(duplicate, "DuplicateCheckpointId"))!;
        Assert.Equal("/checkpoints/1/id", duplicateId["pointer"]!.ToString());
        var hash = Path.Combine(examples, "plan.json");
        await File.AppendAllTextAsync(Path.Combine(examples, "scenario.json"), " ");
        Assert.True(schemas["replay-plan.schema.json"].Evaluate(JsonNode.Parse(File.ReadAllBytes(hash)), options).IsValid);
        await Validate(hash, "HashMismatch");

        async Task<JsonArray> Validate(string file, string expected)
        {
            var result = await Invoke(["validate", "--diagnostics", "--json", "--allow-root", Path.GetDirectoryName(file)!, file]);
            var doc = JsonNode.Parse(result.Output)!;
            Assert.Equal(expected, doc["code"]!.ToString());
            Assert.Equal(expected == "Valid" ? 0 : 2, result.Exit);
            return doc["details"]!["diagnostics"]!.AsArray();
        }
    }

    [Fact]
    public async Task RegenerationIsCreateOnlyAndChecksAllConflictsBeforeWriting()
    {
        await Export();
        var schema = Path.Combine(root.FullName, "common.schema.json");
        var original = await File.ReadAllBytesAsync(schema);
        var stamp = File.GetLastWriteTimeUtc(schema);
        await Export();
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(schema));
        File.Delete(schema);
        await Export();
        Assert.Equal(original, await File.ReadAllBytesAsync(schema));
        var edited = Path.Combine(root.FullName, "examples/scenario.yaml");
        await File.WriteAllTextAsync(edited, "PRIVATE change");
        File.Delete(schema);
        var conflict = await Invoke(["schema", "export", "--output", root.FullName, "--json"]);
        Assert.Equal(2, conflict.Exit);
        Assert.Equal("SchemaOutputConflict", JsonNode.Parse(conflict.Output)!["code"]!.ToString());
        Assert.DoesNotContain("PRIVATE", conflict.Output + conflict.Error);
        Assert.False(File.Exists(schema));
        Assert.Equal("PRIVATE change", await File.ReadAllTextAsync(edited));
    }
}
