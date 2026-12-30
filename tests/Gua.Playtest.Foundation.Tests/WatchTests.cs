using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class WatchTests : AnalysisFixture
{
    private sealed class Events : TextWriter
    {
        private readonly Channel<string> lines = Channel.CreateUnbounded<string>();
        public override Encoding Encoding => Encoding.UTF8;
        public override Task WriteLineAsync(string? value) => lines.Writer.WriteAsync(value!).AsTask();
        public Task<string> Next() => lines.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));
    }

    private async Task Monitor(string[] args, Func<Func<string, Task<JsonNode>>, Task> edit)
    {
        var lines = new Events();
        using var error = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var watching = CliApplication.ExecuteAsync(["validate", "--watch", "--jsonl", "--allow-root", Root, .. args],
            lines, error, stop.Token);
        int sequence = 0;
        async Task<JsonNode> Read(string code)
        {
            var line = await lines.Next();
            Assert.DoesNotContain("PRIVATE", line);
            Assert.DoesNotContain(Root, line);
            var item = JsonNode.Parse(line)!;
            Assert.Equal(1, (int)item["version"]!);
            Assert.Equal(++sequence, (int)item["sequence"]!);
            Assert.Equal(code == "validation-interrupted" ? "stopped" : "snapshot", (string?)item["event"]);
            Assert.Equal(code, (string?)item["result"]!["code"]);
            return item["result"]!["details"]!;
        }
        try { await edit(Read); }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(4, await watching.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        await Read("validation-interrupted");
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task RechecksOwnersOnEqualLengthEditsRenameDeletionRecreationAndRemovesOldDiagnostics()
    {
        var scenario = Save("PRIVATE.json", Scenario);
        Save("recording.json", Fixture("contracts/recording.json"));
        var plan = JsonNode.Parse(Fixture("contracts/plan.json"))!;
        plan["scenario"] = Reference(scenario);
        var owner = Save("plan.json", plan);
        var project = Save("playtest.json", """{"schemaVersion":1,"files":["PRIVATE.json","plan.json"]}""");
        var original = File.ReadAllText(scenario);
        var pinned = File.ReadAllBytes(owner);
        await Monitor(["--project", project], async read =>
        {
            Assert.Equal(2, (int)(await read("ProjectValid"))["count"]!);
            var stamp = File.GetLastWriteTimeUtc(scenario);
            File.WriteAllText(scenario, original.Replace("Purchase", "purchase"));
            File.SetLastWriteTimeUtc(scenario, stamp);
            var invalid = await read("ProjectInvalid");
            Assert.Equal("Valid", (string?)invalid["results"]![0]!["code"]);
            Assert.Equal("HashMismatch", (string?)invalid["results"]![1]!["code"]);
            var diagnostics = invalid["results"]![1]!["details"]!["diagnostics"]!.AsArray();
            Assert.Equal("/scenario/sha256", (string?)Assert.Single(diagnostics)!["pointer"]);
            File.Move(scenario, FileIn("renamed.json"));
            Assert.Equal(2, (int)(await read("ProjectInvalid"))["failed"]!);
            File.WriteAllText(scenario, original);
            var valid = await read("ProjectValid");
            Assert.All(valid["results"]!.AsArray(), row => Assert.Empty(row!["details"]!["diagnostics"]!.AsArray()));
            File.Delete(owner);
            Assert.Equal(1, (int)(await read("ProjectInvalid"))["failed"]!);
            File.WriteAllText(project, """{"schemaVersion":1,"files":["PRIVATE.json"]}""");
            Assert.Single((await read("ProjectValid"))["results"]!.AsArray());
            File.WriteAllBytes(owner, pinned);
            File.WriteAllText(scenario, "{");
            File.WriteAllText(scenario, """{"PRIVATE":3}""");
            File.WriteAllText(scenario, original.Replace("Purchase", "purchase"));
            Assert.Single((await read("ProjectValid"))["results"]!.AsArray());
        });
        Assert.Equal(pinned, File.ReadAllBytes(owner));
    }

    [Fact]
    public async Task AReferenceNotListedAsATargetCanBreakAndRecover()
    {
        var scenario = Save("scenario.json", Fixture("contracts/scenario.json"));
        Save("recording.json", Fixture("contracts/recording.json"));
        var plan = Save("plan.json", Fixture("contracts/plan.json"));
        await Monitor([plan], async read =>
        {
            await read("Valid");
            File.AppendAllText(scenario, "\n");
            await read("HashMismatch");
            File.Delete(scenario);
            var missing = await read("validation-provider-failed");
            Assert.NotEmpty(missing["diagnostics"]!.AsArray());
            File.WriteAllText(scenario, Fixture("contracts/scenario.json"));
            Assert.Empty((await read("Valid"))["diagnostics"]!.AsArray());
        });
    }

    [Fact]
    public async Task WatchesOnlyLocalCatalogAndCanRecoverFromMalformedInputs()
    {
        var file = Save("shop.yaml", Fixture("authoring/shop.scenario.yaml"));
        var catalog = Save("catalog.json", Shop);
        await Monitor(["--catalog", catalog, "--build-id", "sample-shop", file], async read =>
        {
            await read("CatalogMatched");
            File.WriteAllText(catalog, "PRIVATE");
            await read("InvalidCatalog");
            File.WriteAllText(catalog, Shop.ToJsonString());
            await read("CatalogMatched");
            File.WriteAllText(file, "kind: [PRIVATE");
            await read("MalformedDocument");
            File.WriteAllText(file, Fixture("authoring/shop.scenario.yaml"));
            await read("CatalogMatched");
        });
    }

    [Fact]
    public async Task TextModeReportsFreshSnapshotsAndCancelsWithoutWritingTheDocument()
    {
        var file = Save("PRIVATE.json", "not valid");
        var lines = new Events();
        using var error = new StringWriter();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var watching = CliApplication.ExecuteAsync(["validate", "--watch", "--allow-root", Root, file],
            lines, error, stop.Token);
        try
        {
            Assert.Equal("[snapshot 1] Invalid: MalformedDocument", await lines.Next());
            var text = Scenario.ToJsonString();
            File.WriteAllText(file, text);
            Assert.Equal("[snapshot 2] Valid: Valid", await lines.Next());
            Assert.Equal(text, File.ReadAllText(file));
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(4, await watching.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Equal("Interrupted: validation-interrupted", await lines.Next());
        Assert.Contains("MalformedDocument", error.ToString());
        Assert.DoesNotContain("PRIVATE", error.ToString());
        Assert.DoesNotContain(Root, error.ToString());
    }

    [Fact]
    public async Task RefusesLinkedAndOutsideProjectTargetsAndRechecksTheLocalName()
    {
        var outside = Directory.CreateDirectory(FileIn("elsewhere"));
        Save("elsewhere/doc.json", Scenario);
        var root = Directory.CreateDirectory(FileIn("project"));
        var project = Save("project/playtest.json", """{"schemaVersion":1,"files":["alias/doc.json","../elsewhere/doc.json"]}""");
        var link = Path.Combine(root.FullName, "alias");
        await CliEntryTests.CreateDirectoryLink(link, outside.FullName);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var lines = new Events();
        var work = CliApplication.ExecuteAsync(["validate", "--watch", "--jsonl", "--allow-root", root.FullName, "--project", project], lines, stop.Token);
        try
        {
            Assert.Equal(2, (int)JsonNode.Parse(await lines.Next())!["result"]!["details"]!["failed"]!);
            Directory.Delete(link);
            root.CreateSubdirectory("alias");
            Save("project/alias/doc.json", Scenario);
            Assert.Equal(1, (int)JsonNode.Parse(await lines.Next())!["result"]!["details"]!["failed"]!);
        }
        finally
        {
            await stop.CancelAsync();
            Assert.Equal(4, await work.WaitAsync(TimeSpan.FromSeconds(10)));
            if (new DirectoryInfo(link).LinkTarget is not null) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task AcceptsOnlyAliasesOfThePinnedRootAndTracksTheRebasedName()
    {
        var root = Directory.CreateDirectory(FileIn("docs"));
        var file = Save("docs/doc.json", Scenario);
        var same = Directory.Exists(FileIn("DOCS"));
        if (!same)
        {
            Directory.CreateDirectory(FileIn("DOCS"));
            Save("DOCS/doc.json", Scenario);
        }
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var lines = new Events();
        var work = CliApplication.ExecuteAsync(["validate", "--watch", "--jsonl", "--allow-root", root.FullName,
            FileIn("DOCS/doc.json")], lines, stop.Token);
        try
        {
            var first = JsonNode.Parse(await lines.Next())!;
            Assert.Equal(same ? "Valid" : "InvalidAllowedRoots", (string?)first["result"]!["code"]);
            if (!same)
            {
                Assert.Equal("stopped", (string?)first["event"]);
                Assert.Equal(2, await work);
                return;
            }
            File.WriteAllText(file, "{");
            Assert.Equal("MalformedDocument", (string?)JsonNode.Parse(await lines.Next())!["result"]!["code"]);
        }
        finally { await stop.CancelAsync(); await work.WaitAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact]
    public async Task ReleasingAnExclusiveSaveLockClearsTheDiagnosticWithoutChangingTheBytes()
    {
        var file = Save("scenario.json", Scenario);
        using var save = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
        await Monitor([file], async read =>
        {
            // Opening a locked file can fail in admission (Windows) or in the
            // shared reader after admission (Unix).
            await read(OperatingSystem.IsWindows() ? "InvalidAllowedRoots" : "ReferenceUnreadable");
            save.Dispose();
            Assert.Empty((await read("Valid"))["diagnostics"]!.AsArray());
        });
    }

    [Fact]
    public async Task ATransientReadRefusalDuringAdmissionInvalidatesTheOriginalObservation()
    {
        var path = Save("scenario.json", Scenario);
        var inputs = ValidationInputs.Watch(Root, path);
        inputs.BeginPass();
        var file = inputs.File(path, "InvalidAllowedRoots");
        var validator = inputs.Validator();
        // Hold the name only during the validator's second admission. The original
        // file, including its filesystem identity and timestamp, is unchanged.
        var hidden = FileIn("hidden.json");
        File.Move(path, hidden);
        try { Assert.NotEqual("Valid", (await validator.DiagnoseFileAsync(file)).Result.Code); }
        finally { File.Move(hidden, path); }
        Assert.True(inputs.Changed(default));
        inputs.BeginPass();
        Assert.Equal("Valid", (await validator.DiagnoseFileAsync(file)).Result.Code);
        Assert.False(inputs.Changed(default));
    }

    [Fact]
    public async Task NoOutsideAccessAfterDirectoryReplacementAndNoWritingOrNetworkOptions()
    {
        var dir = Directory.CreateDirectory(FileIn("in"));
        var file = Save("in/doc.json", Scenario);
        var outside = Directory.CreateDirectory(FileIn("outside"));
        var unrelated = Save("outside/doc.json", Scenario);
        string[] args = ["validate", "--watch", "--allow-root", dir.FullName, file];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Check(2, "WatchJsonRequiresJsonLines", args, stop.Token);
        foreach (var more in new[] { new[] { "--fix" }, ["--network-profile", "PRIVATE"], ["--watch"], ["--gua-schema", "x"] })
            Assert.Equal(2, (await Invoke([.. args, .. more], stop.Token)).Exit);
        Assert.Equal(2, (await Invoke(["validate", "--watch", "--allow-root", dir.FullName, unrelated], stop.Token)).Exit);
        var lines = new Events();
        var work = CliApplication.ExecuteAsync([.. args, "--jsonl"], lines, stop.Token);
        await lines.Next();
        Directory.Move(dir.FullName, FileIn("old"));
        await CliEntryTests.CreateDirectoryLink(dir.FullName, outside.FullName);
        try
        {
            Assert.Equal(2, await work.WaitAsync(TimeSpan.FromSeconds(8)));
            var refused = JsonNode.Parse(await lines.Next())!;
            Assert.Equal("WatchRootUnavailable", (string?)refused["result"]!["code"]);
            Assert.Equal("stopped", (string?)refused["event"]);
        }
        finally { Directory.Delete(dir.FullName); }
    }
}
