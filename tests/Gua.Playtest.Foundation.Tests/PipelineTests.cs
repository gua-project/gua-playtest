using System.Text.Json;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class PipelineTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData("--max-actions", "1")]
    [InlineData("--max-duration-ms", "2000")]
    [InlineData("--deny-action", "click")]
    public async Task PipelineRejectsDirectReplayRestrictionsButPreservesChildArguments(string option, string value)
    {
        var file = Path.Combine(root, "pipeline.json");
        string[] child = ["replay-run", "--allow-candidate", "--argument", option];
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(new { mode = "test-only", run = child }));
        Assert.Equal(child, (await PipelineCommand.ReadAsync(file, default)).Profile.Run);

        foreach (var mode in new[] { "test-only", "build-test", "build-deploy-test" })
        {
            string[] run = [.. child, option, value];
            File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(new
            {
                mode, run,
                buildConfig = mode == "test-only" ? null : Path.Combine(root, "missing.json"),
                product = mode == "test-only" ? null : "game.exe"
            }));
            using var output = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["pipeline", "--config", file, "--json"], output));
            using var response = JsonDocument.Parse(output.ToString());
            Assert.Equal("PipelineProfileInvalid", response.RootElement.GetProperty("code").GetString());
            await Assert.ThrowsAsync<InvalidDataException>(() => PipelineCommand.ReadAsync(file, default));
        }
    }

    [Theory]
    [InlineData("test-only", "observe-run", false)]
    [InlineData("test-only", "click-run", true)]
    [InlineData("test-only", "scripted-explore-run", true)]
    [InlineData("build-test", "observe-run", false)]
    [InlineData("build-deploy-test", "fixed-click-run", true)]
    public async Task PipelineRejectsVideoBeforeBuildingLaunchingOrHandingOffTheRun(string mode, string command, bool upload)
    {
        var file = Path.Combine(root, "pipeline.json");
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(new
        {
            mode,
            run = new[] { command, "--argument", "--record-video", "--record-video", Path.Combine(root, "ffmpeg.exe") },
            buildConfig = mode == "test-only" ? null : Path.Combine(root, "missing.json"),
            product = mode == "test-only" ? null : "game.exe",
            uploadProvider = upload ? Path.Combine(root, "missing-uploader") : null
        }));
        using var output = new StringWriter();
        string[] flags = upload ? ["--upload"] : [];
        Assert.Equal(2, await CliApplication.ExecuteAsync(["pipeline", "--config", file, .. flags, "--json"], output));
        using var response = JsonDocument.Parse(output.ToString());
        Assert.False(response.RootElement.TryGetProperty("run", out _), "Entered the upload path");
        Assert.Equal("PipelineProfileInvalid", response.RootElement.GetProperty("code").GetString());
        await Assert.ThrowsAsync<InvalidDataException>(() => PipelineCommand.ReadAsync(file, default));
        if (!OperatingSystem.IsWindows()) return;
        using var registration = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["profile", "add", "sample", "--pipeline", file,
            "--origin", "https://cloud.test", "--project", "project", "--device", "lab", "--json"], registration));
        using var result = JsonDocument.Parse(registration.ToString());
        Assert.Equal("ProfilePipelineInvalid", result.RootElement.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("observe-run")]
    [InlineData("fixed-click-run")]
    [InlineData("replay-run")]
    public async Task ChildVideoArgumentIsNotARecordingRequest(string command)
    {
        var file = Path.Combine(root, "pipeline.json");
        string[] flags = command == "replay-run" ? ["--allow-candidate"] : [];
        string[] run = [command, .. flags, "--argument", "--record-video"];
        File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(new { mode = "test-only", run }));
        Assert.Equal(run, (await PipelineCommand.ReadAsync(file, default)).Profile.Run);
    }

    [Theory]
    [InlineData("observe-run", "--record-video", false)]
    [InlineData("observe-run", "--record-video", true)]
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
