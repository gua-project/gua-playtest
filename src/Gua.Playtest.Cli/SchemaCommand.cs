using System.Text.Json;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal static class SchemaCommand
{
    private const string Workspace = "playtest.code-workspace";

    public static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token)
    {
        bool init = args[0] == "init";
        var (directory, editor, ai, codex) = Parse(args);
        if (string.IsNullOrWhiteSpace(directory))
            return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", init ? "InvalidInitArguments" : "SchemaOutputRequired", 2);

        try
        {
            token.ThrowIfCancellationRequested();
            var root = ArtifactPathAuthority.LocalStorageRoot(directory);
            var schemas = ContractSchemas.ReadEditorSchemas();
            var manifest = new
            {
                cliVersion = CliApplication.Version,
                schemaVersion = schemas["scenario.schema.json"]["properties"]!["schemaVersion"]!["const"]!.GetValue<int>(),
                schemas = schemas.Keys.ToArray(),
                guaSchemaVersion = "1.1.1",
                license = "Gua.LICENSE",
                // Keep the base manifest stable when adding optional files on a later init.
                workspace = init ? null : Workspace
            };
            var files = schemas.ToDictionary(p => p.Key, p => Encode(p.Value), StringComparer.Ordinal);
            files.Add("manifest.json", Encode(manifest));
            files.Add("Gua.LICENSE", Resource("Authoring.Gua.LICENSE"));
            if (editor) files.Add(Workspace, Resource("Authoring." + Workspace));
            if (init)
            {
                files.Add("scenario.json", Resource("Authoring.scenario.json"));
                files.Add("environment.json", Resource("Authoring.environment.json"));
                files.Add("PLAYTEST.md", Resource("Init.PLAYTEST.md"));
                if (ai) files.Add("AGENTS.md", Resource("Init.AGENTS.md"));
                files.Add("playtest.json", Encode(new PlaytestProject(1, ["scenario.json", "environment.json"])));
                if (codex)
                {
                    // Publish the discoverable entry only after its supporting files.
                    const string skill = ".agents/skills/gua-playtest-scenario/";
                    foreach (var file in new[] { "assets/weapon-shop.definitions.json", "assets/weapon-shop.typo.json",
                        "assets/weapon-shop.scenario.json", "assets/treasure.yaml", "references/repair.md", "SKILL.md" })
                        files.Add(skill + file, Resource("Init.Codex." + Path.GetFileName(file)));
                }
            }
            else
            {
                // Preserve the exact pinned Scenario/Recording bytes.
                foreach (var name in typeof(SchemaCommand).Assembly.GetManifestResourceNames()
                    .Where(n => n.StartsWith("Authoring.", StringComparison.Ordinal)))
                {
                    var file = name["Authoring.".Length..];
                    if (file is not ("Gua.LICENSE" or Workspace))
                        files.Add(Path.Combine("examples", file), Resource(name));
                }
            }

            // Check the entire set before creating anything. A regeneration fills missing
            // files, never opens an existing file for writing, and leaves other files alone.
            var missing = new List<(string Path, byte[] Contents)>();
            foreach (var (name, contents) in files)
            {
                token.ThrowIfCancellationRequested();
                var path = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(root, name));
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    // An existing file can also block one of the nested skill directories.
                    if (codex && HasFileParent(path))
                        return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "InitOutputConflict", 2);
                    missing.Add((path, contents));
                }
                else if (!Matches(root, path, contents))
                    return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", init ? "InitOutputConflict" : "SchemaOutputConflict", 2);
            }
            foreach (var (path, contents) in missing)
            {
                token.ThrowIfCancellationRequested();
                AuthoringFiles.Publish(path, contents, token);
            }
            if (init)
                return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "ProjectInitialized", 0,
                    new { project = "playtest.json", editor, ai, created = missing.Count, manifest });
            return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "SchemasExported", 0, manifest);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", init ? "InitInterrupted" : "SchemaExportInterrupted", 4); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", init ? "InitFailed" : "SchemaExportFailed", 2); }
    }

    private static bool HasFileParent(string path)
    {
        for (var parent = Path.GetDirectoryName(path); parent is not null && !Directory.Exists(parent);
            parent = Path.GetDirectoryName(parent))
            if (File.Exists(parent)) return true;
        return false;
    }

    private static (string? Directory, bool Editor, bool Ai, bool Codex) Parse(string[] args)
    {
        if (args is ["schema", "export", "--output", var path]) return (path, true, false, false);
        if (args[0] != "init") return default;
        string? directory = null;
        bool editor = false, ai = false, codex = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--editor" when !editor: editor = true; break;
                case "--ai" when !ai: ai = true; break;
                case "--agent" when !codex && i + 1 < args.Length && args[i + 1] == "codex":
                    codex = true;
                    i++;
                    break;
                case "--output" when directory is null && i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal):
                    directory = args[++i];
                    break;
                default: return default;
            }
        }
        return (directory ?? ".", editor, ai, codex);
    }

    private static byte[] Resource(string name)
    {
        using var stream = typeof(SchemaCommand).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static byte[] Encode(object value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, NewLine = "\n" });

    private static bool Matches(string root, string path, byte[] contents)
    {
        if (Directory.Exists(path)) return false;
        // Reject non-regular entries (including Unix FIFOs) before a blocking read.
        using var file = File.OpenRead(ArtifactPathAuthority.AuthorizeFile(path, [root], "SchemaOutputConflict"));
        if (file.Length != contents.Length) return false;
        var bytes = new byte[contents.Length];
        file.ReadExactly(bytes);
        return file.ReadByte() < 0 && bytes.AsSpan().SequenceEqual(contents);
    }
}
