using System.Text;
using System.Text.Json.Nodes;
using Gua.Playtest.Analysis;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Contracts;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class FormattingTests : AnalysisFixture
{
    [Theory]
    [InlineData("json")]
    [InlineData("yaml")]
    [InlineData("yml")]
    public async Task CheckIsReadOnlyAndExplicitWritePreservesTheWholeModelAndIsIdempotent(string extension)
    {
        var source = extension == "json"
            ? Scenario.ToJsonString().Replace("Purchase one item\"", "PRIVATE 購入 #1\"").Replace(":50", ":5.0e1") + "\r\n"
            : Fixture("authoring/shop.scenario.yaml")
                .Replace("購入テスト", "'PRIVATE #1 🤖'    # 末尾のコメント")
                .Replace("name: purchaseCount", "name:     'true'")
                .Replace("value: 1", "value: 1.0e0")
                .Replace("  objective:", "  objective:    ")
                .Replace("[click]", "[  click ,  '001'  ]   # PRIVATE [x, y]");
        var file = FileIn("PRIVATE." + extension);
        File.WriteAllText(file, source.ReplaceLineEndings("\r\n"), new UTF8Encoding(true));
        var before = File.ReadAllBytes(file);
        var validator = new StaticContractValidator([Root]);
        var model = (await validator.ValidateFileAsync(file)).Files.Values.Single().CopyJson();
        var stamp = File.GetLastWriteTimeUtc(file);
        string[] check = ["format", "--check", "--allow-root", Root, file];
        string[] write = ["format", "--write", "--allow-root", Root, file];
        await Check(2, "FormatRequired", check);
        await Check(4, "format-interrupted", write, new CancellationToken(true));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Single(Directory.GetFiles(Root));
        await Check(0, "Formatted", write);
        var after = File.ReadAllBytes(file);
        Assert.False(before.SequenceEqual(after));
        Assert.True(after.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        var text = File.ReadAllText(file);
        Assert.EndsWith("\r\n", text);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        if (extension == "json")
        {
            Assert.Contains("\r\n  \"kind\": \"scenario\",", text);
            Assert.Contains("\"maxActions\": 5.0e1", text);
        }
        else
        {
            Assert.Contains("'PRIVATE #1 🤖'  # 末尾のコメント", text);
            Assert.Contains("  # ゲームが公開する操作だけを許可する。", text);
            Assert.Contains("name: 'true'", text);
            Assert.Contains("value: 1.0e0", text);
            Assert.Contains("[click, '001']  # PRIVATE [x, y]", text);
        }
        var revised = await validator.ValidateFileAsync(file);
        Assert.True(revised.IsValid, revised.Code);
        Assert.True(JsonNode.DeepEquals(model, revised.Files.Values.Single().CopyJson()));
        stamp = File.GetLastWriteTimeUtc(file);
        await Check(0, "FormatClean", write);
        await Check(0, "FormatClean", check);
        Assert.Equal(after, File.ReadAllBytes(file));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(file));
        Assert.Single(Directory.GetFiles(Root));
    }

    [Fact]
    public async Task YamlBlockIndentationAndLiteralHashesArePreservedWithoutRetyping()
    {
        var file = Save("scenario.yaml", Fixture("authoring/shop.scenario.yaml")
            .Replace("  ", "    ").Replace("[click]", "\n        -   click\n        -   'no'  # yes")
            .Replace("購入テスト", "\"a:  1 # PRIVATE\""));
        await Check(0, "Formatted", ["format", "--allow-root", Root, file, "--write"]);
        var text = File.ReadAllText(file);
        Assert.Contains("  allowedActionIds:\n    - click\n    - 'no'  # yes", text);
        Assert.Contains("name: \"a:  1 # PRIVATE\"", text);
        await Check(0, "FormatClean", ["format", "--allow-root", Root, file, "--check"]);
    }

    [Fact]
    public async Task RefusesInvalidUnsupportedAndNonAuthoringFilesAndNeverRewritesPins()
    {
        var scenario = Save("scenario.json", Scenario);
        var recording = Save("recording.json", Fixture("contracts/recording.json"));
        var doc = JsonNode.Parse(Fixture("contracts/plan.json"))!;
        doc["scenario"] = Reference(scenario);
        doc["recording"] = Reference(recording);
        var plan = Save("plan.json", doc);
        var registry = Save("saved.json", "{\"kind\":\"run\", \"PRIVATE\":1}");
        var duplicate = Save("dup.json", "{\"kind\":\"PRIVATE\",\"kind\":2}");
        var block = Save("block.yaml", Fixture("authoring/shop.scenario.yaml").Replace("購入テスト", "|-\n  PRIVATE\n  # literal"));
        var managed = Directory.CreateDirectory(FileIn("plans"));
        Save("plans/.plan-authority", "PRIVATE");
        managed.CreateSubdirectory("candidate");
        var copy = Save("plans/candidate/scenario.json", Scenario);
        var originals = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).ToDictionary(p => p, File.ReadAllBytes);
        string[] args = ["format", "--allow-root", Root];
        await Check(2, "FormatArgumentsRequired", [.. args, scenario]);
        await Check(2, "FormatArgumentsRequired", [.. args, "--check", "--write", scenario]);
        await Check(2, "FormatArgumentsRequired", [.. args, "--write", "--write", scenario]);
        await Check(2, "FormatUnsupportedDocument", [.. args, "--write", plan]);
        await Check(2, "DuplicateKey", [.. args, "--write", duplicate]);
        await Check(2, "FormatUnsupportedSyntax", [.. args, "--write", block]);
        await Check(2, "FormatWriteRejected", [.. args, "--write", copy]);
        Assert.Equal(2, (await Invoke([.. args, "--write", registry])).Exit);
        await Check(0, "Formatted", [.. args, "--write", scenario]);
        await Check(2, "HashMismatch", ["validate", "--allow-root", Root, plan]);
        foreach (var (path, bytes) in originals.Where(pair => pair.Key != scenario))
            Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(".owner", false)]
    [InlineData(".owner", true)]
    [InlineData(".plan-authority", false)]
    [InlineData(".plan-authority", true)]
    public async Task ExplicitNestedRootsCannotEditSavedInputs(string marker, bool lint)
    {
        Save(marker, "PRIVATE");
        var sub = Directory.CreateDirectory(FileIn("entry/inputs"));
        var doc = Scenario;
        doc["constraints"]!["allowedActionIds"] = new JsonArray("click", "click");
        var file = Save("entry/inputs/scenario.json", doc);
        var original = File.ReadAllBytes(file);
        if (lint) await Check(2, "LintFixRejected", ["lint", "--fix", "--allow-root", sub.FullName, file]);
        else await Check(2, "FormatWriteRejected", ["format", "--write", "--allow-root", sub.FullName, file]);
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.Single(sub.GetFiles());
    }

    [Fact]
    public async Task RejectsLinksOutsideRootsAndStaleWrites()
    {
        var directory = Directory.CreateDirectory(FileIn("sub"));
        var path = Save("sub/environment.json", EnvironmentFile);
        var alias = FileIn("link");
        await CliEntryTests.CreateDirectoryLink(alias, directory.FullName);
        try
        {
            var original = File.ReadAllBytes(path);
            await Check(2, "FormatWriteRejected", ["format", "--write", "--allow-root", Root, Path.Combine(alias, "environment.json")]);
            await Check(2, "InvalidAllowedRoots", ["format", "--write", "--allow-root", directory.FullName, Save("outside.json", Scenario)]);
            Assert.Equal(original, File.ReadAllBytes(path));
            var source = (await new StaticContractValidator([Root]).ValidateFileAsync(path)).Files.Values.Single();
            var proposal = DocumentFormatter.Propose(source)!;
            File.AppendAllText(path, "\n");
            await Assert.ThrowsAsync<InvalidDataException>(() => AuthoringFiles.ReplaceAsync(
                path, Root, source, proposal, _ => true, CancellationToken.None));
            Assert.Equal(original.Append((byte)'\n'), File.ReadAllBytes(path));
            Assert.Single(directory.GetFiles());
            await Check(0, "Formatted", ["format", "--write", "--allow-root", Root, path]);
            await Check(0, "FormatClean", ["format", "--check", "--allow-root", Root, path]);
        }
        finally { Directory.Delete(alias); }
    }
}
