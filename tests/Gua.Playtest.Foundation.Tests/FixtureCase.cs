using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Runner.Preparation;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

// The test driver fixes inputs before starting a process. Only the private game
// directory is given to the child. The public CLI has no fault-plan option.
internal sealed class FixtureCase
{
    internal static readonly string Repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
    internal readonly string Id, DirectoryPath, Variant, Executable, ImageHash, Payload, ConfigHash, CatalogHash, Marker;
    private readonly string[] components;
    internal readonly string RunId = Guid.NewGuid().ToString("N");
    internal readonly int Port;
    internal string Endpoint => "ws://127.0.0.1:" + Port;
    internal readonly string[] Arguments;
    internal string FilePath(string name) => Path.Combine(DirectoryPath, name);
    internal static string Hash(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
    internal static string NewSuite() => Directory.CreateDirectory(Path.Combine(Repository, "artifacts/tests/fixture-runs",
        Guid.NewGuid().ToString("N"))).FullName;

    internal FixtureCase(string suite, string id, string? label = null)
    {
        Id = id;
        DirectoryPath = Directory.CreateDirectory(Path.Combine(suite, label ?? id)).FullName;
        var config = Environment.GetEnvironmentVariable("PLAYTEST_FIXTURE_DESCRIPTOR");
        string engineLog = FilePath("engine.log");
        string? project = null;
        var linux = OperatingSystem.IsLinux();
        if (string.IsNullOrEmpty(config))
        {
            Variant = "realBridge";
            Executable = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
                "../../..", linux ? "dotnet" : "dotnet.exe"));
            Payload = Path.Combine(Repository, "tests/Gua.Playtest.ProcessProbe/bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name,
                "net10.0/Gua.Playtest.ProcessProbe.dll");
            Arguments = [Payload, "playtest-fixture"];
        }
        else
        {
            var descriptor = JsonNode.Parse(File.ReadAllText(config))!;
            Variant = descriptor["variant"]!.GetValue<string>();
            Executable = descriptor["executable"]!.GetValue<string>();
            project = descriptor["project"]!.GetValue<string>();
            Assert.StartsWith(Path.GetFullPath(Path.Combine(Repository, "artifacts/fixture-engines")) + Path.DirectorySeparatorChar,
                Path.GetFullPath(project), linux ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
            (Arguments, Payload) = Variant switch
            {
                "godot" => (new[] { "--headless", "--path", project, "--log-file", engineLog },
                    Path.Combine(project, ".godot/mono/temp/bin/Debug/FixtureRoom.dll")),
                "unity" => (new[] { "-batchmode", "-nographics", "-logFile", engineLog },
                    Path.Combine(project, "Player/FixtureRoom_Data/Managed/FixtureGame.dll")),
                _ => throw new InvalidDataException("Unknown fixture variant")
            };
        }
        string bin = Path.GetDirectoryName(Payload)!;
        string native = Variant switch
        {
            "unity" => Path.GetFullPath(Path.Combine(bin, "../Plugins/x86_64")),
            "realBridge" => Path.Combine(bin, linux ? "runtimes/linux-x64/native" : "runtimes/win-x64/native"),
            _ => bin
        };
        components = [Path.Combine(bin, "Gua.Core.dll"), Path.Combine(bin, "Gua.Runtime.dll"),
            Path.Combine(native, linux ? "libgua.so" : "gua.dll"), Path.Combine(native, linux ? "libgua_runtime.so" : "gua_runtime.dll"),
            .. Variant switch
            {
                "godot" => new[] { Path.Combine(project!, "project.godot"), Path.Combine(project!, "Room.tscn") },
                "unity" => new[] { Path.Combine(bin, "Assembly-CSharp.dll"), Path.Combine(Path.GetDirectoryName(Executable)!, "UnityPlayer.dll") },
                _ => Array.Empty<string>()
            }];
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        ImageHash = Hash(Executable);
        var catalogFile = FilePath("cases.json");
        File.Copy(Path.Combine(Repository, "tests/fixtures/playtest/cases.json"), catalogFile);
        CatalogHash = Hash(catalogFile);
        var catalog = JsonNode.Parse(File.ReadAllBytes(catalogFile))!;
        var definition = catalog["cases"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == Id)!;
        Marker = "fixture-private-" + Guid.NewGuid().ToString("N");
        Write("run-config.json", new
        {
            schemaVersion = 1, runId = RunId, caseId = Id, variant = Variant, catalogSha256 = CatalogHash,
            fixtureVersion = catalog["fixtureVersion"], buildId = "sha256-" + ImageHash, gameAssemblySha256 = Hash(Payload),
            componentSha256 = components.ToDictionary(path => Path.GetFileName(path), Hash),
            seed = definition["seed"], clock = definition["clock"], fault = definition["fault"],
            positionTolerance = definition["positionTolerance"]?.GetValue<double>() ?? 0,
            latenessToleranceTicks = 0, privateMarker = Marker
        });
        ConfigHash = Hash(FilePath("run-config.json"));
        File.WriteAllText(FilePath("run-config.sha256"), ConfigHash);
        var identity = JsonNode.Parse(File.ReadAllBytes(FilePath("run-config.json")))!.AsObject();
        Assert.True(identity.Remove("privateMarker"));
        Write("identity.json", new { identity, configSha256 = ConfigHash });
    }

    internal void Write(string name, object document) => File.WriteAllBytes(FilePath(name), JsonSerializer.SerializeToUtf8Bytes(document));
    internal void VerifySeals()
    {
        Assert.Equal(CatalogHash, Hash(FilePath("cases.json")));
        Assert.Equal(ConfigHash, Hash(FilePath("run-config.json")));
        var config = JsonNode.Parse(File.ReadAllBytes(FilePath("run-config.json")))!;
        Assert.Equal(config["gameAssemblySha256"]!.GetValue<string>(), Hash(Payload));
        foreach (var path in components) Assert.Equal(config["componentSha256"]![Path.GetFileName(path)]!.GetValue<string>(), Hash(path));
        Assert.Equal(ImageHash, Hash(Executable));
    }

    internal JsonObject[] Facts()
    {
        using var file = new FileStream(FilePath("facts.jsonl"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(file);
        var rows = reader.ReadToEnd().Split('\n');
        // The game can still be flushing its last receipt. Only consume whole lines.
        return rows.SkipLast(1).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
    }

    internal async Task<Process> StartExternalAsync(CancellationToken token, string? networkKey = null)
    {
        var start = new ProcessStartInfo(Executable) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Repository };
        SystemProcessLauncher.RemovePlannerCredentials(start);
        foreach (var arg in Arguments) start.ArgumentList.Add(arg);
        start.Environment["FACTORY_SAVE_DIR"] = DirectoryPath;
        start.Environment["GUA_BRIDGE_PORT"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["GUA_OBSERVATION_PROFILE"] = "player";
        if (networkKey is not null) start.Environment["PLAYTEST_FIXTURE_NETWORK_KEY"] = networkKey;
        var game = Process.Start(start)!;
        try
        {
            while (!game.HasExited && (!File.Exists(FilePath("facts.jsonl")) || !Facts().Any(f => f["kind"]!.GetValue<string>() == "started")))
                await Task.Delay(25, token);
            Assert.False(game.HasExited, DirectoryPath);
            return game;
        }
        catch { Stop(game); game.Dispose(); throw; }
    }

    internal static void Stop(Process game)
    {
        if (!game.HasExited) game.Kill(entireProcessTree: true);
        Assert.True(game.WaitForExit(5000));
    }

    internal void AssertPrivateDataAbsent(string directory)
    {
        var markers = new[] { Marker, "drop-purchase-response", "reject-before-purchase", "AfterPurchaseCommitBeforeResponse" };
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            var data = File.ReadAllBytes(path);
            foreach (var marker in markers)
                Assert.False(data.AsSpan().IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0 ||
                    data.AsSpan().IndexOf(Encoding.Unicode.GetBytes(marker)) >= 0, "Private fixture data in " + path);
        }
    }
}
