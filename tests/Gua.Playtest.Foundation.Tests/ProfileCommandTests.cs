using System.Text.Json;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class ProfileCommandTests
{
    [Theory]
    [InlineData(".game")]
    [InlineData(".game.git")]
    public async Task RejectsRepositoriesThatTheQaBuildCannotFetchBeforeRegistration(string name)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var repository = "https://github.com/owner/" + name;
            var source = new PipelineCommand.Source(repository, "refs/heads/main", new string('a', 40), directory.FullName);
            // The legacy named checkout has a wider URL grammar than QA GitBuild.
            Assert.True(GitSourceCommand.ValidSource(repository, source.TrustedRef, source.Sha, source.Root));
            Assert.False(PipelineCommand.Matches(source, new("owner/.game", source.TrustedRef, source.Sha)));
            if (!OperatingSystem.IsWindows()) return;
            var file = Path.Combine(directory.FullName, "pipeline.json");
            File.WriteAllBytes(file, JsonSerializer.SerializeToUtf8Bytes(new { mode = "build-test", source,
                buildConfig = Path.Combine(directory.FullName, "missing.json"), product = "game.exe",
                run = new[] { "observe-run" } }, JsonSerializerOptions.Web));
            foreach (var automatic in new[] { false, true })
            {
                string[] args = ["profile", "add", "smoke", "--pipeline", file, "--origin", "https://cloud.test",
                    "--project", "project", "--device", "lab"];
                using var output = new StringWriter();
                Assert.Equal(2, await CliApplication.ExecuteAsync(automatic ? [.. args, "--github-source", "--json"] : [.. args, "--json"], output));
                Assert.Contains("ProfileBuildSourceInvalid", output.ToString());
            }
            using var local = new StringWriter();
            Assert.Equal(2, await CliApplication.ExecuteAsync(["pipeline", "--config", file, "--json"], local));
            Assert.Contains("PipelineSourceFailed", local.ToString());
        }
        finally { directory.Delete(true); }
    }

    [Theory]
    [InlineData("../bad", "https://cloud.test", "lab", "ProfileNameInvalid")]
    [InlineData("smoke", "http://cloud.test", "lab", "ProfileOriginOrProjectInvalid")]
    [InlineData("smoke", "https://cloud.test", "device/token", "ProfileDeviceInvalid")]
    public async Task InvalidPublicationArgumentsIdentifyFieldWithoutEchoingInput(string name, string origin,
        string device, string expected)
    {
        using var output = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(["profile", "add", name, "--pipeline", "private-path",
            "--origin", origin, "--project", "project", "--device", device, "--json"], output);
        Assert.Equal(2, exit);
        using var result = JsonDocument.Parse(output.ToString());
        Assert.Equal(expected, result.RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("private-path", output.ToString());
    }
}
