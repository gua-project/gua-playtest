using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Live;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class InteractiveCliTests : IDisposable
{
    private readonly string root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "menu-" + Guid.NewGuid().ToString("N"))).FullName;
    public void Dispose() => Directory.Delete(root, true);
    private string At(string path) => Path.Combine(root, path);
    private GameRegistry Registry => new(At("registry"));
    private string Document => At("registry/games.json");

    private async Task<(int Exit, string Output, string Errors)> Execute(string[] args, string? input = null, CancellationToken token = default)
    {
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var reader = input is null ? null : new StringReader(input);
        var exit = await CliEntry.ExecuteAsync(args, output, errors, token, reader, Registry);
        if (args.Contains("--json"))
        {
            var json = JsonNode.Parse(output.ToString())!;
            Assert.NotNull(json["code"]);
            Assert.DoesNotContain("何をしますか", errors.ToString());
        }
        return (exit, output.ToString(), errors.ToString());
    }

    private async Task<string[]> Project(string name = "shop", bool ai = false)
    {
        var executable = At(name + ".exe");
        await File.WriteAllTextAsync(executable, "test image");
        var hash = await GameProfile.HashAsync(executable, [root], default);
        var settings = new GuidedProject(name, "Buy a herb", "gold", "10", ai ? ["buy"] : [], 8765, 30,
            ai ? 4 : 0, ai ? "shop" : null);
        await settings.PublishAsync(At(name), hash, default);
        return ["--allow-root", root, "--executable", executable, "--output-root", root,
            "--environment", At(name + "/environment.json"), "--scenario", At(name + "/scenario.json")];
    }

    [Fact]
    public async Task MenuAndHelpNeverWaitOnPipesAndKeepJsonSingleShot()
    {
        var menu = await Execute([], "invalid\n3\n:back\n6\n");
        Assert.Equal(0, menu.Exit);
        Assert.Contains("プレイテストを実行", menu.Errors);
        Assert.Contains("入力を確認", menu.Errors);
        Assert.Empty(menu.Output);
        Assert.Equal(0, (await Execute([], "")).Exit);
        foreach (string[] args in new string[][] { [], ["--json"], ["--non-interactive"], ["--help"] })
        {
            var result = await Execute(args, args.Length == 0 ? null : "1\n");
            Assert.Equal(0, result.Exit);
            Assert.Contains("gua-playtest run", result.Output);
            Assert.DoesNotContain("observe-run", result.Output);
            Assert.Empty(result.Errors);
        }
        Assert.Equal(4, (await Execute(["run"], "")).Exit);
        var batch = await Execute(["run", "--non-interactive"], "1\n");
        Assert.Equal(2, batch.Exit);
        Assert.Contains("GameNotFound", batch.Output);
        Assert.False(File.Exists(Document));
    }

    [Theory]
    [InlineData("observe-run")]
    [InlineData("input-run")]
    [InlineData("click-run")]
    [InlineData("fixed-click-run")]
    [InlineData("scripted-explore-run")]
    [InlineData("explore-run")]
    [InlineData("replay-run")]
    public async Task RemovedShellVerbsCannotExecute(string command)
    {
        var result = await Execute([command, "--json"]);
        Assert.Equal(2, result.Exit);
        Assert.Contains("unsupported-command", result.Output);
    }

    [Fact]
    public async Task GuidedCreationPersistsTheGoalAndSeparateAssertionButDoesNotLaunchOnBack()
    {
        if (!OperatingSystem.IsWindows()) return;
        var image = At("player game.exe");
        await File.WriteAllTextAsync(image, "non-executable");
        var answers = new[] { "shop", "1", "4", image, "", "1", At("game"), "薬草を買う", "2", "gold", " 10 ", "", "", "y", "y", "0" };
        var result = await Execute(["run"], string.Join('\n', answers));
        Assert.True(result.Exit == 4, result.Errors);
        Assert.Contains("制限時間", result.Errors);
        Assert.DoesNotContain("実行中", result.Errors);
        var game = (await Registry.ReadAsync(default)).Find(null);
        var (env, scenario) = await game.InspectAsync(default);
        Assert.Equal("薬草を買う", scenario!.Goal.Objective);
        Assert.Equal(" 10 ", scenario.Goal.Success!["expected"]!["value"]!.GetValue<string>());
        var assertion = PreparedAssertion.Create(scenario.Goal.Success, new(100, 1024));
        Assert.Equal(EvaluationResult.Known(true), assertion.EvaluateJson("""{"type":"string","value":" 10 "}"""));
        Assert.Equal(EvaluationResult.Known(false), assertion.EvaluateJson("""{"type":"string","value":"10"}"""));
        Assert.Equal("sha256-" + game.Value("--executable-sha256"), env.BuildId);
        Assert.Empty(env.Permissions.ActionIds);
        Assert.Empty(scenario.Constraints.AllowedActionIds!);
        Assert.Equal(1L, scenario.Constraints.MaxActions);
        Assert.Empty(Directory.EnumerateFileSystemEntries(At("game/runs")));
        Assert.Equal(0, (await Execute(["validate", At("game/playtest.json"), "--json"])).Exit);
        Assert.Equal(0, (await Execute([], "3\n1\n1\n")).Exit);
        Assert.Equal(0, (await Execute(["validate"], "2\n" + At("game/scenario.json") + "\n")).Exit);
    }

    [Fact]
    public async Task ConfigDirectoryAndBatchSwitchComposeWithoutUsingTheDefaultRegistry()
    {
        var args = await Project();
        var home = At("isolated");
        Assert.Equal(0, (await Execute(["--config-dir", home, "config", "add", "flight", .. args])).Exit);
        var games = await Execute(["--config-dir", home, "--non-interactive", "config", "list", "--json"], "1\n");
        Assert.Equal(0, games.Exit);
        Assert.Contains("flight", games.Output);
        Assert.Equal(0, (await Execute(["--non-interactive", "--config-dir", home, "config", "list"])).Exit);
        Assert.Equal(0, (await Execute(["--config-dir", home, "init", "--non-interactive", "--output", At("new")], "1\n")).Exit);
        Assert.True(File.Exists(At("new/playtest.json")));
        var init = await Execute(["--config-dir", home, "init"], ":q\n");
        Assert.Contains("シナリオを作成", init.Errors);
        var validate = await Execute(["--config-dir", home, "validate"], "1\n1\n");
        Assert.Equal(0, validate.Exit);
        Assert.Contains("flight", validate.Errors);
        Assert.False(File.Exists(Document));
        Assert.Equal(2, (await Execute(["--config-dir", "relative", "validate", At("shop/playtest.json")])).Exit);
    }

    [Theory]
    [InlineData(false, "--setup-click")]
    [InlineData(true, "--attach-setup-click")]
    public async Task DecliningTheExactFixtureBindingNeverStartsTheRun(bool attach, string option)
    {
        var args = await Project(ai: true);
        var scenario = JsonNode.Parse(await File.ReadAllTextAsync(At("shop/scenario.json")))!;
        scenario["setup"] = scenario["goal"]!["success"]!.DeepClone();
        await File.WriteAllTextAsync(At("shop/scenario.json"), scenario.ToJsonString());
        var environment = JsonNode.Parse(await File.ReadAllTextAsync(At("shop/environment.json")))!;
        environment["fixture"] = new JsonObject { ["fixtureId"] = "shop-checkpoint" };
        await File.WriteAllTextAsync(At("shop/environment.json"), environment.ToJsonString());
        if (attach)
        {
            var network = At("network.json");
            await File.WriteAllTextAsync(network, JsonSerializer.Serialize(new
            {
                device = Guid.NewGuid(), endpoint = environment["connection"]!["endpoint"]!.GetValue<string>(),
                trustedIsolatedLan = true, build = environment["buildId"]!.GetValue<string>()
            }));
            args = [.. args[..2], "--network-profile", network, .. args[4..]];
        }
        var add = await Execute(["config", "add", "shop", "--mode", "click", "--target-id", "buy", .. args]);
        Assert.True(add.Exit == 0, add.Output + add.Errors);
        var original = await File.ReadAllTextAsync(Document);
        foreach (var (fixture, answer) in new[] { ("shop-checkpoint", "n"), ("other-save", "") })
        {
            environment["fixture"]!["fixtureId"] = fixture;
            await File.WriteAllTextAsync(At("shop/environment.json"), environment.ToJsonString());
            var result = await Execute(["run", "shop"], $"1\nload\n{answer}\n");
            Assert.Equal(4, result.Exit);
            var mapping = option + " " + fixture + "=load";
            Assert.Contains(mapping, result.Errors);
            Assert.Contains(attach ? "接続中" : "起動時", result.Errors);
            Assert.True(result.Errors.IndexOf(mapping, StringComparison.Ordinal) < result.Errors.LastIndexOf("(y/N)", StringComparison.Ordinal));
            Assert.DoesNotContain("実行中です", result.Errors);
            Assert.Empty(result.Output);
            Assert.Equal(original, await File.ReadAllTextAsync(Document));
        }
    }

    [Fact]
    public async Task SelectionIsExplicitAndRechecksPinnedBuild()
    {
        var args = await Project();
        var saved = await Execute(["config", "add", "shop", .. args, "--json"]);
        Assert.True(saved.Exit == 0, saved.Errors);
        Assert.Equal(2, (await Execute(["config", "add", "shop", .. args])).Exit);
        Assert.Equal(0, (await Execute(["config", "add", "second", .. args])).Exit);
        Assert.Equal("second", (await Registry.ReadAsync(default)).Selected);
        Assert.Equal(0, (await Execute(["config", "use", "shop"])).Exit);
        var list = await Execute(["config", "list", "--json"]);
        Assert.Equal("shop", JsonNode.Parse(list.Output)!["details"]!["selected"]!.GetValue<string>());
        Assert.DoesNotContain(root, list.Output);
        Assert.Equal(0, (await Execute(["config", "remove", "second"])).Exit);
        Assert.Single((await Registry.ReadAsync(default)).Games);
        var replay = await Execute(["replay", "shop", "--json"]);
        Assert.Contains("ReplayProfileRequired", replay.Output);
        var selectedReplay = await Execute(["replay", "--non-interactive", "--json"], "1\n");
        Assert.Equal(2, selectedReplay.Exit);
        Assert.Contains("ReplayProfileRequired", selectedReplay.Output);
        var changed = At("shop.exe");
        await File.AppendAllTextAsync(changed, "new image");
        var update = await Execute(["config", "update", "shop", .. args, "--json"]);
        Assert.Contains("RuntimeBuildIdentityInvalid", update.Output);
        var result = await Execute(["run", "--json"], "1\n");
        Assert.Equal(2, result.Exit);
        Assert.Contains(OperatingSystem.IsWindows() ? "RuntimeBuildHashMismatch" : "WindowsRuntimeRequired", result.Output);
        Assert.DoesNotContain(root, result.Output + result.Errors);
        Assert.Equal(0, (await Execute(["config", "remove", "shop"])).Exit);
        Assert.Null((await Registry.ReadAsync(default)).Selected);
        Assert.True(File.Exists(changed));
    }

    [Fact]
    public async Task ValidationPromptsForTheParentBeforeNormalizingTheFile()
    {
        await Project();
        var project = At("shop/playtest.json");
        var relative = "./" + Path.GetRelativePath(Directory.GetCurrentDirectory(), project);
        var result = await Execute(["validate"], $"playtest.json\n\"scenario.json\"\n\"{relative}\"\n");
        Assert.Contains("親フォルダー", result.Errors);
        Assert.Equal(0, result.Exit);
        Assert.Contains("ProjectValid", result.Output);
        Assert.Equal(0, (await Execute(["validate", relative, "--json"])).Exit);
        Assert.Equal(0, (await Execute(["validate"], $"\"{project}\"\n")).Exit);
        var cancelled = await Execute(["validate"], "scenario.json\n:q\n");
        Assert.Empty(cancelled.Output);
        Assert.Contains("中止しました", cancelled.Errors);
    }

    [Fact]
    public async Task WindowsDriveRelativePathsCannotDeclareAValidationRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        await Project();
        var drive = Path.GetPathRoot(root)![..2];
        foreach (var path in new[] { drive + "scenario.json", drive + @"shop\playtest.json", @"\scenario.json" })
        {
            var batch = await Execute(["validate", path, "--json"]);
            Assert.Equal(2, batch.Exit);
            Assert.Contains("explicit-validation-arguments-required", batch.Output);
            var interactive = await Execute(["validate"], path + "\n" + At("shop/scenario.json") + "\n");
            Assert.Contains("親フォルダー", interactive.Errors);
            Assert.Equal(0, interactive.Exit);
        }
    }

    [Fact]
    public async Task ShortValidationUsesOnlyTheExplicitDirectoryAndDoesNotReadAdjacentProjects()
    {
        await Project();
        var config = At("shop/playtest.json");
        var valid = await Execute(["--config-dir", At("isolated"), "validate", config, "--json"]);
        Assert.Equal(0, valid.Exit);
        var outside = At("other.json");
        File.Copy(At("shop/scenario.json"), outside);
        await File.WriteAllTextAsync(config, """{"schemaVersion":1,"files":["../other.json"]}""");
        var refused = await Execute(["validate", config, "--json"]);
        Assert.Equal(2, refused.Exit);
        Assert.Contains("InvalidAllowedRoots", refused.Output);
        Assert.DoesNotContain(outside, refused.Errors + refused.Output);
        Assert.Equal(0, (await Execute(["validate", outside, "--json"])).Exit);
    }

    [Fact]
    public async Task RemovingTheSelectedGameCannotImplicitlyAuthorizeAnotherGame()
    {
        var args = await Project();
        var home = At("independent");
        foreach (var name in new[] { "a", "b" })
            Assert.Equal(0, (await Execute(["--config-dir", home, "config", "add", name, .. args])).Exit);
        Assert.False(File.Exists(Document));
        Assert.Equal(0, (await Execute(["--config-dir", home, "config", "remove", "b"])).Exit);
        var result = await Execute(["--config-dir", home, "run", "--json"]);
        Assert.Equal(2, result.Exit);
        Assert.Contains("GameNotFound", result.Output);
        Assert.Equal("a", Assert.Single((await new GameRegistry(home).ReadAsync(default)).Games).Name);
    }

    [Fact]
    public async Task GuidedProjectRejectsPastedCredentialsBeforePublishingAnything()
    {
        var project = new GuidedProject("shop", "buy sk-abcdefghijklmnop", "ok", null, ["buy"], 8765, 30, 1);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => project.PublishAsync(At("private"), new string('a', 64), default));
        Assert.Equal("InvalidScenario", error.Message);
        Assert.False(Directory.Exists(At("private")));
    }

    [Fact]
    public async Task UnknownAndDuplicateRegistryFieldsAreRejectedBeforeLaunchingOrPrompting()
    {
        var args = await Project();
        Assert.Equal(0, (await Execute(["config", "add", "shop", .. args])).Exit);
        var content = await File.ReadAllTextAsync(Document);
        foreach (var property in new[] { "\"schemaVersion\":1", "\"allowCandidate\":true", "\"games\":null" })
        {
            await File.WriteAllTextAsync(Document, "{" + property + "," + content[1..]);
            var invalid = await Execute(["run", "shop", "--json"]);
            Assert.Equal(2, invalid.Exit);
            Assert.Contains("InvalidGameSettings", invalid.Output);
            Assert.DoesNotContain("shop", invalid.Output);
        }
    }

    [Fact]
    public async Task PerRunConsentCannotBeSavedOrInjectedFromDisk()
    {
        var args = await Project(ai: true);
        string[] add = ["config", "add", "shop", "--provider", LivePlanner.Model, "--target-id", "buy", .. args];
        foreach (var option in new[] { "--share-video", "--live-key-source", "--allow-external-api", "--accept-charges",
            "--setup-click", "--attach-setup-click", "--secret-env", "--child-env", "--argument", "--record-video", "--allow-candidate" })
        {
            var refusal = await Execute([.. add, option, "private-marker", "--json"]);
            Assert.Equal(2, refusal.Exit);
            Assert.DoesNotContain("private-marker", refusal.Errors + refusal.Output);
            Assert.False(File.Exists(Document));
        }
        var saved = await Execute(add);
        Assert.True(saved.Exit == 0, saved.Errors);
        var refusalWithoutConsent = await Execute(["run", "shop", "--json"]);
        Assert.Contains("LiveConsentRequired", refusalWithoutConsent.Output);
        var declined = await Execute(["run", "shop"], "1\ny\nn\n");
        Assert.Equal(4, declined.Exit);
        Assert.Contains("API 課金", declined.Errors);
        Assert.DoesNotContain("API キー", declined.Errors);
        var content = await File.ReadAllTextAsync(Document);
        Assert.DoesNotContain("--share-video", content);
        var json = JsonNode.Parse(content)!;
        json["games"]![0]!["settings"]!["--share-video"] = new JsonArray("player");
        await File.WriteAllTextAsync(Document, json.ToJsonString());
        var tampered = await Execute(["run", "--json"]);
        Assert.Contains("InvalidGameSettings", tampered.Output);
        Assert.DoesNotContain("LiveConsentRequired", tampered.Output);
    }

    [Fact]
    public async Task CancelledOrInvalidConfigurationsAreNeverPublished()
    {
        var args = await Project();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Equal(4, (await Execute(["config", "add", "shop", .. args, "--json"], token: cancel.Token)).Exit);
        Assert.False(File.Exists(Document));
        Assert.Equal(2, (await Execute(["config", "add", "../shop", .. args])).Exit);
        Assert.False(File.Exists(Document));
        var collision = await Assert.ThrowsAsync<InvalidDataException>(() =>
            new GuidedProject("other", "buy", "ok", null, ["btn"], 8765, 60, 1).PublishAsync(At("shop"), new string('1', 64), default));
        Assert.Equal("ProjectAlreadyExists", collision.Message);
        Assert.Contains("shop", File.ReadAllText(At("shop/scenario.json")));
    }

    [Fact]
    public void CodexRunOverridesOnlyExplicitSettingsWithoutChangingTheProfile()
    {
        var saved = new GameProfile("shop", "ai", new()
        {
            ["--provider"] = ["codex"], ["--codex-executable"] = [At("saved")], ["--codex-model"] = ["saved"]
        });
        var both = saved.Invoke(["--provider", "codex", "--codex-executable", At("once"), "--codex-model", "once"]).Options();
        Assert.Equal(At("once"), Assert.Single(both["--codex-executable"]));
        Assert.Equal("once", Assert.Single(both["--codex-model"]));
        var model = saved.Invoke(["--codex-model", "other", "--argument", "--codex-executable"]).Options();
        Assert.Equal(At("saved"), Assert.Single(model["--codex-executable"]));
        Assert.Equal("other", Assert.Single(model["--codex-model"]));
        var switched = saved.Invoke(["--provider", "scripted"]).Options();
        Assert.False(switched.ContainsKey("--codex-model"));
        Assert.False(switched.ContainsKey("--codex-executable"));
        Assert.Equal("saved", saved.Value("--codex-model"));
        Assert.Equal(At("saved"), saved.Value("--codex-executable"));
        Assert.Throws<InvalidDataException>(() => saved.Invoke(["--codex-model", "first", "--codex-model", "second"]).Options());
    }

    [Fact]
    public async Task ProviderSelectionAndAdmissionCannotBeSmuggledThroughArguments()
    {
        Assert.Equal("observe", RunInvocation.Parse(["--argument", "--provider"]).Mode);
        Assert.Equal("observe", RunInvocation.Parse(["--argument", "--planner-script"]).Mode);
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteWithRunAdmissionAsync(["run", "shop", "--json"],
            output, TextWriter.Null, (_, _) => throw new InvalidOperationException()));
        Assert.Contains("RuntimeCommandRequired", output.ToString());
        var args = await Project(ai: true);
        var saved = await Execute(["config", "add", "shop", "--mode", "scripted", "--target-id", "buy", .. args]);
        Assert.True(saved.Exit == 0, saved.Errors);
        var oneOff = await Execute(["run", "shop", "--provider", "codex", "--codex-executable", At("codex"), "--json"]);
        Assert.Contains("CodexConsentRequired", oneOff.Output);
        Assert.Equal("scripted", (await Registry.ReadAsync(default)).Find("shop").Mode);
        var interactive = await Execute(["run", "shop", "--provider", LivePlanner.Model], "1\nn\n");
        Assert.Equal(4, interactive.Exit);
        Assert.Contains("Player の映像", interactive.Errors);
        Assert.DoesNotContain("API キー", interactive.Errors);
        Assert.Equal("scripted", (await Registry.ReadAsync(default)).Find("shop").Mode);
    }
}

public sealed partial class ObservationRuntimeTests
{
    [Fact]
    public async Task InteractiveCliStoredGameRunsRealProbeAndReadsResultOffline()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var args = await Inputs("success", Port());
        var registry = new GameRegistry(Path.Combine(root, "profiles"));
        int split = Array.IndexOf(args, "--argument");
        var added = await GameProfile.CreateAsync("shop", RunInvocation.Parse(["--mode", "observe", .. args[4..split]]), stop.Token);
        await registry.ChangeAsync("add", "shop", added, stop.Token);
        using var output = new StringWriter();
        using var errors = new StringWriter();
        using var terminal = new StringReader("6\n");
        var exit = await CliEntry.ExecuteAsync(["run", "shop", "--non-interactive", "--json", .. args[split..]],
            output, errors, stop.Token, terminal, registry);
        Assert.True(exit == 0, output.ToString() + errors);
        var result = JsonNode.Parse(output.ToString())!;
        Assert.Equal("Passed", result["status"]!.GetValue<string>());
        var run = result["details"]!["artifactDirectory"]!.GetValue<string>();
        Assert.True(IsExited(result["details"]!["ownedProcessId"]!.GetValue<int>()));
        using var report = new StringWriter();
        Assert.Equal(0, await CliEntry.ExecuteAsync(["report", run, "--json"], report, errors, stop.Token, registry: registry));
        Assert.Contains("SavedRunRead", report.ToString());
        Assert.Equal("6", terminal.ReadLine());
    }
}
