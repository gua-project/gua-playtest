using System.Text.Json;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class PipelineTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData("observe-run", "--working-directory", false)]
    [InlineData("click-run", "--executable", false)]
    [InlineData("replay-run", "--network-profile", false)]
    [InlineData("observe-run", "--working-directory", true)]
    [InlineData("replay-run", "--executable", true)]
    public async Task OnlyRunOptionsCanOverrideTheBuiltTarget(string command, string name, bool overwrite)
    {
        if (!OperatingSystem.IsWindows()) return;
        var run = new List<string> { command };
        if (command == "replay-run") run.Add("--allow-candidate");
        run.AddRange(overwrite ? [name, "override"] : ["--argument", name]);
        var profile = Path.Combine(root, "profile.json");
        File.WriteAllText(profile, JsonSerializer.Serialize(new { mode = "build-test", buildConfig = Path.Combine(root, "missing.json"),
            product = "game.exe", run }));
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["pipeline", "--config", profile, "--json"], output));
        Assert.Contains(overwrite ? "PipelineProfileInvalid" : "PipelineBuildFailed", output.ToString());
    }
    [Theory]
    [InlineData(17, "PipelineBuildFailed")]
    [InlineData(0, "PipelineBuildFailed")]
    public async Task FailedOrEmptyBuildNeverUsesAnOlderProduct(int buildExit, string expected)
    {
        if (!OperatingSystem.IsWindows()) return;
        var stale = Directory.CreateDirectory(Path.Combine(root, "older", "output"));
        File.WriteAllText(Path.Combine(stale.FullName, "game.exe"), "older");
        var config = Path.Combine(root, "build.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new { provider = "custom",
            executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), projectDirectory = Directory.CreateDirectory(Path.Combine(root, "checkout")).FullName,
            stateDirectory = root, timeoutSeconds = 10, arguments = new[] { "/d", "/c", $"exit /b {buildExit}" } }));
        var file = Path.Combine(root, "pipeline.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new { mode = "build-deploy-test", buildConfig = config,
            product = "game.exe", run = new[] { "observe-run" } }));
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["pipeline", "--config", file, "--json"], output));
        using var doc = JsonDocument.Parse(output.ToString());
        Assert.Equal(expected, doc.RootElement.GetProperty("code").GetString());
        Assert.Empty(Directory.GetDirectories(root, "deployed", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(0, true, 12, "Failed")]
    [InlineData(7, true, 7, "Failed")]
    [InlineData(11, false, 11, "Skipped")]
    public async Task UploadFailurePreservesTheSavedRun(int runExit, bool complete, int expectedExit, string expectedDelivery)
    {
        var run = JsonSerializer.Serialize(new { status = runExit == 7 ? "Failed" : "Passed", details = new {
            postProcessingComplete = complete, runId = "known-run", artifactDirectory = root } });
        using var output = new StringWriter();
        var exit = await PipelineUpload.CompleteAsync(Path.Combine(root, "missing-uploader"), run, runExit,
            output, TextWriter.Null, true, default);
        Assert.Equal(expectedExit, exit);
        using var doc = JsonDocument.Parse(output.ToString());
        Assert.Equal(run, doc.RootElement.GetProperty("run").GetRawText());
        Assert.Equal(runExit, doc.RootElement.GetProperty("runExit").GetInt32());
        Assert.Equal(expectedDelivery, doc.RootElement.GetProperty("upload").GetString());
    }
}
