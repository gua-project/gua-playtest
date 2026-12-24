using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public abstract class AnalysisFixture : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateDirectory(
        Path.Combine(FixtureCase.Repository, "TestResults", Guid.NewGuid().ToString("N")));
    protected string Root => directory.FullName;
    protected string FileIn(string name) => Path.Combine(Root, name);
    public void Dispose() => directory.Delete(true);

    protected static string Fixture(string file) =>
        File.ReadAllText(Path.Combine(FixtureCase.Repository, "fixtures", file));
    protected static JsonNode Shop => JsonNode.Parse(Fixture("authoring/shop.definitions.json"))!;
    protected static JsonNode EnvironmentFile => JsonNode.Parse(Fixture("contracts/environment.json"))!;
    protected static JsonNode Scenario => JsonNode.Parse(Fixture("contracts/scenario.json"))!;

    protected string Save(string name, string text)
    {
        var path = FileIn(name);
        File.WriteAllText(path, text);
        return path;
    }

    protected string Save(string name, JsonNode document) => Save(name, document.ToJsonString());

    protected static JsonObject Reference(string path) => new()
    {
        ["path"] = Path.GetFileName(path), ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))
    };

    protected static async Task<(int Exit, string Output, string Error)> Invoke(string[] args, CancellationToken token = default)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(args, output, error, token);
        return (exit, output.ToString(), error.ToString());
    }

    protected async Task<JsonNode> Check(int exit, string code, string[] args, CancellationToken token = default)
    {
        var call = await Invoke([.. args, "--json"], token);
        Assert.DoesNotContain("PRIVATE", call.Output + call.Error);
        Assert.DoesNotContain(Root, call.Output + call.Error);
        var result = JsonNode.Parse(call.Output)!;
        Assert.Equal(code, result["code"]!.ToString());
        Assert.Equal(exit, call.Exit);
        Assert.Equal(exit == 0 ? "" : code + Environment.NewLine, call.Error);
        return result["details"]!;
    }

    protected static JsonNode Diagnostic(JsonNode details, string code) =>
        Assert.Single(details["diagnostics"]!.AsArray(), item => item!["code"]!.ToString() == code)!;

    protected async Task<JsonNode> Catalog(string path, string catalog, string code, int exit = 2,
        string[]? target = null) =>
        await Check(exit, code, ["validate", "--allow-root", Root, "--catalog", catalog,
            .. target ?? ["--build-id", "sample-shop"], path]);
}
