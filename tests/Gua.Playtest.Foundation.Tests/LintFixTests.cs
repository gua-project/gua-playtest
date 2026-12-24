using System.Text;
using System.Text.Json.Nodes;
using Gua.Playtest.Analysis;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class LintFixTests : AnalysisFixture
{
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    [InlineData("yml")]
    public async Task OnlyTheDuplicateSetEntryChangesAndASecondFixDoesNotWrite(string extension)
    {
        var yaml = Fixture("authoring/shop.scenario.yaml");
        var source = extension switch
        {
            "yaml" => yaml.Replace("[click]", "[click, guard, 'click', guard] # PRIVATE"),
            "yml" => yaml.Replace("[click]", "\n    - click\n    - guard\n    - click # PRIVATE\n    - guard # 保持"),
            _ => Fixture("contracts/scenario.json").Replace("\"maxActions\": 50",
                "\"maxActions\": 50, \"allowedActionIds\": [\"click\",\n      \"guard\",\n      \"click\", \"guard\"]")
        };
        source = source.ReplaceLineEndings("\r\n");
        var expected = extension switch
        {
            "yaml" => source.Replace(", 'click', guard", ""),
            "yml" => source.Replace("- click # PRIVATE", " # PRIVATE").Replace("- guard # 保持", " # 保持"),
            _ => source.Replace(",\r\n      \"click\", \"guard\"]", "]")
        };
        var file = FileIn("PRIVATE." + extension);
        var bom = new UTF8Encoding(true);
        File.WriteAllText(file, source, bom);
        var bytes = File.ReadAllBytes(file);
        var validator = new StaticContractValidator([Root]);
        async Task<ScenarioDocument> Read() => Assert.IsType<ScenarioDocument>((await validator.ValidateFileAsync(file)).Document);
        var before = await Read();
        var env = Assert.IsType<EnvironmentDocument>((await validator.ValidateFileAsync(
            Save("environment.json", Fixture("contracts/environment.json").Replace("\"purchase\"", "\"click\", \"guard\"")))).Document);
        string[] args = ["lint", "--allow-root", Root, file];
        var preview = await Check(0, "LintWarnings", args);
        Assert.Equal(2, (int)preview["count"]!);
        Assert.Equal(["/constraints/allowedActionIds/3", "/constraints/allowedActionIds/2"],
            preview["fixes"]!.AsArray().Select(e => (string)e!["path"]!).ToArray());
        Assert.All(preview["fixes"]!.AsArray(), e =>
        {
            Assert.Equal("remove", (string?)e!["op"]);
            Assert.NotNull(e["start"]);
            Assert.NotNull(e["end"]);
        });
        var text = await Invoke(args);
        Assert.Contains("--fix remove /constraints/allowedActionIds/3", text.Error);
        Assert.DoesNotContain("PRIVATE", text.Output + text.Error);
        await Check(2, "LintFailed", [.. args, "--fail-on-warning"]);
        await Check(0, "LintClean", [.. args, "--fix", "--suppress", "DuplicateActionId"]);
        await Check(4, "validation-interrupted", [.. args, "--fix"], new CancellationToken(true));
        Assert.Equal(bytes, File.ReadAllBytes(file));
        var applied = await Check(0, "LintFixed", [.. args, "--fix", "--fail-on-warning"]);
        Assert.Equal(2, (int)applied["applied"]!);
        Assert.Empty(applied["diagnostics"]!.AsArray());
        Assert.Equal(bom.GetPreamble().Concat(bom.GetBytes(expected)), File.ReadAllBytes(file));
        var after = await Read();
        Assert.Equal(new[] { "click", "guard" }, after.Constraints.AllowedActionIds);
        Assert.Equal(EffectiveExecution.Resolve(before, env).ActionIds, EffectiveExecution.Resolve(after, env).ActionIds);
        Assert.True(JsonNode.DeepEquals(before.Goal.Success, after.Goal.Success));
        Assert.Equal(before.Goal.Objective, after.Goal.Objective);
        var stamp = File.GetLastWriteTimeUtc(file);
        await Check(0, "LintClean", [.. args, "--fix"]);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Equal(bom.GetPreamble().Concat(bom.GetBytes(expected)), File.ReadAllBytes(file));
    }

    [Fact]
    public async Task ACommaInAYamlCommentIsNeverAnEditBoundary()
    {
        var source = Fixture("authoring/shop.scenario.yaml")
            .Replace("[click]", "[click, # keep this comma,\n    click\n  ]");
        var file = Save("comment.yaml", source);
        string[] args = ["lint", "--allow-root", Root, file];
        foreach (var options in new[] { args, [.. args, "--fix"] })
        {
            var report = await Check(0, "LintWarnings", options);
            Assert.Equal("DuplicateActionId", (string?)report["diagnostics"]![0]!["code"]);
            Assert.Empty(report["fixes"]!.AsArray());
            Assert.Equal(source, File.ReadAllText(file));
        }
    }

    [Fact]
    public async Task InvalidChangedAndUnapprovedCandidatesCannotReplaceOriginalBytes()
    {
        var original = Fixture("authoring/shop.scenario.yaml").Replace("[click]", "[click, click]");
        var path = Save("source.yaml", original);
        var validator = new StaticContractValidator([Root]);
        var source = (await validator.ValidateFileAsync(path)).Files.Values.Single();
        var analysis = ScenarioLint.Analyze(source);
        var proposal = analysis.CopyProposal()!;
        Assert.NotNull(proposal);
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(proposal).Replace("value: 1", "value: 2"));
        Assert.True((await validator.ValidateFileAsync(Save("other.yaml", Encoding.UTF8.GetString(changed)))).IsValid);
        var suppress = new HashSet<string>();
        Task Apply(byte[] candidate) => LintPublication.ApplyAsync(path, Root, source, null, suppress,
            analysis, candidate, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply("not: ["u8.ToArray()));
        Assert.Equal(original, File.ReadAllText(path));
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(changed));
        Assert.Equal(original, File.ReadAllText(path));
        File.AppendAllText(path, "# PRIVATE");
        await Assert.ThrowsAsync<InvalidDataException>(() => Apply(proposal));
        Assert.Equal(original + "# PRIVATE", File.ReadAllText(path));
        Assert.Equal(2, Directory.GetFiles(Root).Length);
    }

    [Fact]
    public async Task MalformedAndLinkedInputsNeverPublish()
    {
        var source = Fixture("authoring/shop.scenario.yaml").Replace("[click]", "[click, click]");
        var invalid = source + "\nkind: scenario";
        var file = Save("invalid.yaml", invalid);
        await Check(2, "DuplicateKey", ["lint", "--allow-root", Root, file, "--fix"]);
        Assert.Equal(invalid, File.ReadAllText(file));
        var directory = Directory.CreateDirectory(FileIn("real"));
        var original = Save("real/source.yaml", source);
        var link = FileIn("alias");
        await CliEntryTests.CreateDirectoryLink(link, directory.FullName);
        try
        {
            await Check(2, "LintFixRejected", ["lint", "--allow-root", Root, Path.Combine(link, "source.yaml"), "--fix"]);
            Assert.Equal(source, File.ReadAllText(original));
            Assert.NotNull(new DirectoryInfo(link).LinkTarget);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task TruncationCannotHideAWarnAsErrorOrCauseAPartialRepair()
    {
        var doc = Scenario;
        doc["constraints"]!["allowedActionIds"] = new JsonArray(Enumerable.Range(0, 26)
            .Select(_ => (JsonNode?)JsonValue.Create("guard")).ToArray());
        var path = Save("many.json", doc);
        string[] args = ["lint", "--allow-root", Root, path, "--fail-on-warning"];
        var report = await Check(2, "LintFailed", args);
        Assert.Equal(25, (int)report["count"]!);
        Assert.Equal(20, report["diagnostics"]!.AsArray().Count);
        Assert.True((bool)report["truncated"]!);
        Assert.Equal(25, report["fixes"]!.AsArray().Count);
        var fixedReport = await Check(0, "LintFixed", [.. args, "--fix"]);
        Assert.Equal(25, (int)fixedReport["applied"]!);
        await Check(0, "LintClean", args);
    }
}
