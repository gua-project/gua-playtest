using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class ProjectAuthoringTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateDirectory(Path.Combine(FixtureCase.Repository, "TestResults", Guid.NewGuid().ToString("N")));
    private string PathIn(string name) => Path.Combine(root.FullName, name);
    public void Dispose() => root.Delete(true);

    private async Task<JsonNode> Check(int exit, string code, string[] args, CancellationToken token = default)
    {
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        Assert.Equal(exit, await CliApplication.ExecuteAsync([.. args, "--json"], output, diagnostics, token));
        Assert.DoesNotContain("PRIVATE", output.ToString() + diagnostics);
        Assert.DoesNotContain(root.FullName, output.ToString() + diagnostics);
        var result = JsonNode.Parse(output.ToString())!;
        Assert.Equal(code, result["code"]!.ToString());
        Assert.Equal(exit == 0 ? "" : code + Environment.NewLine, diagnostics.ToString());
        return result;
    }

    [Fact]
    public async Task GeneratedProjectIsOfflineAndSettingsAreOptInAndCreateOnly()
    {
        string[] init = ["init", "--output", root.FullName];
        await Check(0, "ProjectInitialized", init);
        Assert.True(File.Exists(PathIn("Gua.LICENSE")));
        Assert.True(File.Exists(PathIn("environment.schema.json")));
        Assert.True(File.Exists(PathIn("scenario.schema.json")));
        Assert.False(File.Exists(PathIn("AGENTS.md")));
        Assert.False(File.Exists(PathIn("playtest.code-workspace")));
        Assert.False(Directory.Exists(PathIn(".vscode")));
        var scenario = PathIn("scenario.json");
        await Check(0, "Valid", ["validate", "--allow-root", root.FullName, scenario]);
        var valid = await Check(0, "ProjectValid", ["validate", "--allow-root", root.FullName, "--project", PathIn("playtest.json")]);
        Assert.Equal(2, valid["details"]!["results"]!.AsArray().Count);
        var stamp = File.GetLastWriteTimeUtc(scenario);
        var rerun = await Check(0, "ProjectInitialized", init);
        Assert.Equal(0, rerun["details"]!["created"]!.GetValue<int>());
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(scenario));

        await Check(0, "ProjectInitialized", [.. init, "--editor"]);
        Assert.True(File.Exists(PathIn("playtest.code-workspace")));
        Assert.False(File.Exists(PathIn("AGENTS.md")));
        await Check(0, "ProjectInitialized", [.. init, "--ai"]);
        Assert.Contains("validate", File.ReadAllText(PathIn("AGENTS.md")));
        File.Delete(scenario);
        File.WriteAllText(PathIn("AGENTS.md"), "PRIVATE edit");
        await Check(2, "InitOutputConflict", [.. init, "--ai"]);
        Assert.False(File.Exists(scenario));
        await Check(0, "ProjectInitialized", init);
        Assert.True(File.Exists(scenario));
        Assert.Equal("PRIVATE edit", File.ReadAllText(PathIn("AGENTS.md")));
        File.WriteAllText(PathIn("playtest.code-workspace"), "PRIVATE editor");
        await Check(2, "InitOutputConflict", [.. init, "--editor"]);
        Assert.Equal("PRIVATE editor", File.ReadAllText(PathIn("playtest.code-workspace")));
        await Check(2, "InvalidInitArguments", [.. init, "--ai", "--ai"]);
    }

    [Fact]
    public async Task InterruptedAndContendedPublicationPreserveCompletedFiles()
    {
        string[] init = ["init", "--output", root.FullName];
        await Check(4, "InitInterrupted", init, new CancellationToken(true));
        Assert.Empty(root.GetFileSystemInfos());
        // Simulate an earlier completed file followed by a competing writer
        // winning the next destination after preflight.
        var first = PathIn("scenario.json");
        AuthoringFiles.Publish(first, File.ReadAllBytes(Path.Combine(FixtureCase.Repository, "fixtures/contracts/scenario.json")), default);
        var other = PathIn("environment.json");
        File.WriteAllText(other, "PRIVATE");
        Assert.Throws<IOException>(() => AuthoringFiles.Publish(other, [1], default));
        Assert.Equal("PRIVATE", File.ReadAllText(other));
        Assert.Equal(2, root.GetFiles().Length);
        await Check(2, "InitOutputConflict", init);
        Assert.False(File.Exists(PathIn("playtest.json")));
        File.Delete(other);
        await Check(0, "ProjectInitialized", init);
        Assert.True(File.Exists(PathIn("playtest.json")));
    }

    [Fact]
    public async Task ProjectValidationDoesNotGrantAuthorityToConfigOrTargetsOrReferences()
    {
        var sub = Directory.CreateDirectory(PathIn("local")).FullName;
        var config = Path.Combine(sub, "playtest.json");
        string[] check = ["validate", "--diagnostics", "--allow-root", sub, "--project", config];
        await Check(0, "ProjectInitialized", ["init", "--output", sub]);
        File.Copy(config, PathIn("outside.json"));
        await Check(2, "InvalidProject", ["validate", "--allow-root", sub, "--project", PathIn("outside.json")]);
        await Check(2, "explicit-validation-arguments-required", ["validate", "--project", config]);
        File.WriteAllText(config, """{"schemaVersion":1,"files":[]}""");
        await Check(2, "NoValidationTargets", check);
        File.WriteAllText(config, """{"schemaVersion":1,"files":[],"allowRoot":"PRIVATE"}""");
        await Check(2, "InvalidProject", check);
        File.WriteAllText(config, """{"schemaVersion":1,"files":[],"files":["scenario.json"]}""");
        await Check(2, "InvalidProject", check);
        File.WriteAllText(config, """{"schemaVersion":1,"files":["scenario.json","./scenario.json"]}""");
        await Check(2, "InvalidProject", check);

        var fixtures = Path.Combine(FixtureCase.Repository, "fixtures/contracts");
        File.Copy(Path.Combine(fixtures, "scenario.json"), PathIn("PRIVATE.json"));
        var plan = JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixtures, "plan.json")))!;
        plan["scenario"]!["path"] = "../PRIVATE.json";
        File.WriteAllText(Path.Combine(sub, "plan.json"), plan.ToJsonString());
        File.Copy(Path.Combine(fixtures, "type-mismatch.json"), Path.Combine(sub, "bad.json"));
        File.WriteAllText(config, """{"schemaVersion":1,"files":["../PRIVATE.json","plan.json","bad.json","scenario.json"]}""");
        var invalid = await Check(2, "ProjectInvalid", check);
        var results = invalid["details"]!["results"]!.AsArray();
        Assert.Equal(3, invalid["details"]!["failed"]!.GetValue<int>());
        Assert.Equal("InvalidAllowedRoots", results[0]!["code"]!.ToString());
        Assert.Equal("/scenario/path", results[1]!["details"]!["diagnostics"]![0]!["pointer"]!.ToString());
        Assert.Equal("TypeMismatch", results[2]!["code"]!.ToString());
        Assert.Equal("Valid", results[3]!["code"]!.ToString());
        await Check(4, "validation-interrupted", check, new CancellationToken(true));
    }

    [Fact]
    public async Task DirectoryLinksCannotRedirectInitializationOrCatalogPublication()
    {
        var outside = Directory.CreateDirectory(PathIn("outside"));
        var link = PathIn("link");
        await CliEntryTests.CreateDirectoryLink(link, outside.FullName);
        try
        {
            await Check(2, "InitFailed", ["init", "--output", Path.Combine(link, "new")]);
            await Check(2, "InspectFailed", ["inspect", "--network-profile", "PRIVATE", "--export", Path.Combine(link, "new.json")]);
            Assert.Empty(outside.GetFileSystemInfos());
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task OfflineCatalogRejectsFalseCompletenessDuplicateIdsAndCurrentValues()
    {
        var path = PathIn("sample.json");
        var original = File.ReadAllText(Path.Combine(FixtureCase.Repository, "fixtures/authoring/shop.catalog.json"));
        string[] read = ["inspect", "--catalog", path];
        File.WriteAllText(path, original);
        await Check(0, "CatalogRead", read);
        await Check(2, "InvalidInspectArguments", [.. read, "--network-profile", "PRIVATE"]);
        await Check(2, "CatalogOutputConflict", ["inspect", "--network-profile", "PRIVATE", "--export", path]);
        Assert.Equal(original, File.ReadAllText(path));
        foreach (var mutation in new Action<JsonNode>[]
        {
            c => c["completeness"] = "complete", c => c["schemaVersion"] = 2, c => c["profile"] = "debug",
            c => c["observedStates"]![0]!["value"] = "PRIVATE",
            c => c["observedStates"]![0]!["elementType"] = "integer",
            c => c["declaredActions"]!.AsArray().Add(c["declaredActions"]![0]!.DeepClone()),
            c => c["observedStates"]!.AsArray().Add(null),
            c => c["observedUi"]![0]!["actions"] = new JsonArray("PRIVATE"),
            c => c["declaredActions"]![0]!["argumentType"] = "PRIVATE",
            c => c["declaredActions"] = null
        })
        {
            var doc = JsonNode.Parse(original)!;
            mutation(doc);
            File.WriteAllText(path, doc.ToJsonString());
            await Check(2, "InvalidCatalog", read);
        }
    }
}
