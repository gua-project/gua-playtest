using System.Text.Json;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class BuildCommandTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    string Config(string windows, string unix, int seconds = 20)
    {
        var win = OperatingSystem.IsWindows();
        var project = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName;
        if (win) File.WriteAllText(Path.Combine(project, "probe.cmd"), "@echo off\r\n" + windows);
        var config = new
        {
            provider = "custom",
            executable = win ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
            arguments = win ? new[] { "/d", "/c", "probe.cmd" } : ["-c", unix],
            projectDirectory = project, stateDirectory = root, timeoutSeconds = seconds
        };
        var file = Path.Combine(root, "config.json");
        File.WriteAllText(file, JsonSerializer.Serialize(config));
        return file;
    }

    static async Task<(int Exit, string Code, JsonElement Details)> Build(string file, CancellationToken ct = default)
    {
        using var output = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(["build", "--config", file, "--json"], output, ct);
        using var doc = JsonDocument.Parse(output.ToString());
        return (exit, doc.RootElement.GetProperty("code").GetString()!, doc.RootElement.GetProperty("details").Clone());
    }

    [Fact]
    public async Task CustomBuildReusesIntermediateAndKeepsSeparateAttempts()
    {
        var file = Config("echo game > \"%GUA_BUILD_OUTPUT%\\game.exe\"\r\nif exist \"%GUA_BUILD_CACHE%\\item\" (echo warm) else (echo cold & echo data > \"%GUA_BUILD_CACHE%\\item\")",
            "echo game > \"$GUA_BUILD_OUTPUT/game.exe\"; if test -f \"$GUA_BUILD_CACHE/item\"; then echo warm; else echo cold; touch \"$GUA_BUILD_CACHE/item\"; fi");
        foreach (var expected in new[] { "cold", "warm" })
        {
            var result = await Build(file);
            Assert.Equal((0, "BuildSucceeded"), (result.Exit, result.Code));
            var log = Path.Combine(root, result.Details.GetProperty("attempt").GetString()!, "stdout.log");
            Assert.Equal(expected, File.ReadAllText(log).Trim());
        }
    }

    [Fact]
    public async Task CustomEntryPointIsVerifiedAcrossPortableRelativePaths()
    {
        var file = Config("mkdir \"%GUA_BUILD_OUTPUT%\\bin\"\r\necho data > \"%GUA_BUILD_OUTPUT%\\bin\\app\"",
            "mkdir \"$GUA_BUILD_OUTPUT/bin\"; echo data > \"$GUA_BUILD_OUTPUT/bin/app\"");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        config["entryPoint"] = "bin/app";
        File.WriteAllText(file, config.ToJsonString());
        var result = await Build(file);
        Assert.Equal((0, "BuildSucceeded"), (result.Exit, result.Code));
        Assert.True(File.Exists(Path.Combine(root, result.Details.GetProperty("attempt").GetString()!, "output", "bin", "app")));
        config["entryPoint"] = "bin/../app";
        File.WriteAllText(file, config.ToJsonString());
        Assert.Equal("InvalidBuildConfig", (await Build(file)).Code);
        config["entryPoint"] = "bin/app";
        config["stateDirectory"] = Path.Combine(root, "checkout");
        File.WriteAllText(file, config.ToJsonString());
        Assert.Equal("InvalidBuildConfig", (await Build(file)).Code);
    }

    [Fact]
    public async Task ReadsWindowsUtf8Bom()
    {
        var file = Config("echo game > \"%GUA_BUILD_OUTPUT%\\game.exe\"", "echo game > \"$GUA_BUILD_OUTPUT/game.exe\"");
        File.WriteAllText(file, File.ReadAllText(file), new System.Text.UTF8Encoding(true));
        Assert.Equal("BuildSucceeded", (await Build(file)).Code);
    }

    [Theory]
    [InlineData("custom", false)]
    [InlineData("custom", true)]
    [InlineData("godot-windows", false)]
    public async Task LocalBuildRejectsCheckoutConfigurationBeforeStarting(string provider, bool pipeline)
    {
        if ((pipeline || provider == "godot-windows") && !OperatingSystem.IsWindows()) return;
        var file = Config("echo game > \"%GUA_BUILD_OUTPUT%\\game.exe\"", "echo game > \"$GUA_BUILD_OUTPUT/game.exe\"");
        var checkout = Path.Combine(root, "checkout");
        if (provider == "godot-windows")
        {
            var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            config["provider"] = provider;
            config["preset"] = "Windows Desktop";
            config.Remove("arguments");
            File.WriteAllText(Path.Combine(checkout, "project.godot"), "");
            File.WriteAllText(file, config.ToJsonString());
        }
        var untrusted = Path.Combine(checkout, "config.json");
        File.Copy(file, untrusted);
        if (pipeline)
        {
            var profile = Path.Combine(root, "pipeline.json");
            File.WriteAllText(profile, JsonSerializer.Serialize(new { mode = "build-test", buildConfig = untrusted,
                product = "game.exe", run = new[] { "observe-run" } }));
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["pipeline", "--config", profile, "--json"], output));
            using var doc = JsonDocument.Parse(output.ToString());
            Assert.Equal("PipelineBuildFailed", doc.RootElement.GetProperty("code").GetString());
        }
        else
        {
            var result = await Build(untrusted);
            Assert.Equal((2, "InvalidBuildConfig"), (result.Exit, result.Code));
            Assert.Equal(JsonValueKind.Null, result.Details.GetProperty("attempt").ValueKind);
        }
        Assert.False(File.Exists(Path.Combine(root, "build.lock")));
        Assert.Empty(Directory.GetFiles(root, "product.json", SearchOption.AllDirectories));
        Assert.Equal(provider, (await BuildCommand.ReadAsync(file, null, true, default)).Config.Provider);
    }

    [Theory]
    [InlineData("custom")]
    [InlineData("godot-windows")]
    public async Task RejectsTruncatedNativeArgumentsBeforeLaunch(string provider)
    {
        if (provider == "godot-windows" && !OperatingSystem.IsWindows()) return;
        var file = Config("exit /b 0", "exit 0");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        config["provider"] = provider;
        if (provider == "custom") config["arguments"]!.AsArray().Add("before\0after");
        else
        {
            File.WriteAllText(Path.Combine(root, "checkout", "project.godot"), "");
            config.Remove("arguments");
            config["preset"] = "before\0after";
        }
        File.WriteAllText(file, config.ToJsonString());
        var result = await Build(file);
        Assert.Equal((2, "InvalidBuildConfig"), (result.Exit, result.Code));
        Assert.Equal(JsonValueKind.Null, result.Details.GetProperty("attempt").ValueKind);
    }

    [Fact]
    public async Task FailedBuildRetainsExitAndDiagnostics()
    {
        var result = await Build(Config("echo failed 1>&2 & exit /b 17", "echo failed >&2; exit 17"));
        Assert.Equal((2, "BuildFailed"), (result.Exit, result.Code));
        Assert.Equal(17, result.Details.GetProperty("processExit").GetInt32());
        Assert.Equal("failed", File.ReadAllText(Path.Combine(root, result.Details.GetProperty("attempt").GetString()!, "stderr.log")).Trim());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(true, true)]
    public async Task StopsActiveCommand(bool cancel, bool pipeline = false)
    {
        // The grandchild reports its own PID, so this observes tree termination independently of its parent.
        var marker = Path.Combine(root, "child.pid");
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var probe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../Gua.Playtest.ProcessProbe/bin",
            configuration, "net10.0", OperatingSystem.IsWindows() ? "Gua.Playtest.ProcessProbe.exe" : "Gua.Playtest.ProcessProbe"));
        var file = Config($"\"{probe}\" build-child \"{marker}\"", $"\"{probe}\" build-child \"{marker}\"; exit 0", cancel ? 30 : 6);
        using var stop = new CancellationTokenSource();
        if (pipeline && !OperatingSystem.IsWindows()) return;
        async Task<(int Exit, string Code, JsonElement Details)> Execute()
        {
            if (!pipeline) return await Build(file, stop.Token);
            var profile = Path.Combine(root, "pipeline.json");
            File.WriteAllText(profile, JsonSerializer.Serialize(new { mode = "build-deploy-test",
                buildConfig = file, product = "game.exe", run = new[] { "observe-run" } }));
            using var output = new StringWriter();
            var exit = await CliApplication.ExecuteAsync(["pipeline", "--config", profile, "--json"], output, stop.Token);
            using var document = JsonDocument.Parse(output.ToString());
            return (exit, document.RootElement.GetProperty("code").GetString()!, default);
        }
        var task = Execute();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        System.Diagnostics.Process? child = null;
        try
        {
            while (!File.Exists(marker))
            {
                Assert.False(task.IsCompleted, "Build ended before its child reported readiness.");
                await Task.Delay(20, limit.Token);
            }
            child = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(marker)));
            if (cancel) stop.Cancel();
            var result = await task.WaitAsync(limit.Token);
            Assert.Equal(cancel ? (4, pipeline ? "PipelineBuildInterrupted" : "BuildInterrupted") : (2, "BuildTimedOut"), (result.Exit, result.Code));
            Assert.True(child.WaitForExit(1500), "The build returned while its child was still running.");
        }
        finally
        {
            stop.Cancel();
            await task;
            if (child is { HasExited: false })
            {
                child.Kill();
                child.WaitForExit();
            }
            child?.Dispose();
        }
    }

    [Fact]
    public async Task GodotRejectsCustomArgumentsAndMissingOutput()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Config("exit /b 0", "exit 0");
        File.WriteAllText(Path.Combine(root, "checkout", "project.godot"), "");
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        config["provider"] = "godot-windows";
        config["preset"] = "Desktop";
        File.WriteAllText(file, config.ToJsonString());
        Assert.Equal("InvalidBuildConfig", (await Build(file)).Code);
        config.Remove("arguments");
        File.WriteAllText(file, config.ToJsonString());
        Assert.Equal("BuildFailed", (await Build(file)).Code);
        Assert.Empty(Directory.EnumerateFiles(root, "game.exe", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CustomBuildRequiresTheDeclaredEntryAndPublishesTheVerifiedDigest()
    {
        var file = Config("echo new > \"%GUA_BUILD_OUTPUT%\\run.bin\"", "echo new > \"$GUA_BUILD_OUTPUT/run.bin\"");
        Assert.Equal("BuildFailed", (await Build(file)).Code);
        var config = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        config["entryPoint"] = "run.bin";
        File.WriteAllText(file, config.ToJsonString());
        var result = await Build(file);
        Assert.Equal("BuildSucceeded", result.Code);
        var run = Path.Combine(root, result.Details.GetProperty("attempt").GetString()!);
        using var receipt = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(run, "product.json")));
        var product = receipt.RootElement.GetProperty("product");
        Assert.Equal(JsonValueKind.Null, product.GetProperty("commitSha").ValueKind);
        var bytes = File.ReadAllBytes(Path.Combine(run, "output", "run.bin"));
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)), product.GetProperty("sha256").GetString());
    }
}
