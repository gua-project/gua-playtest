using System.Text.Json;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class ProfileCommandTests
{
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
