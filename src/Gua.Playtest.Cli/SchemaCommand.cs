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
        if (args is not ["schema", "export", "--output", var directory] || string.IsNullOrWhiteSpace(directory))
            return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "SchemaOutputRequired", 2);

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
                workspace = Workspace
            };
            var files = schemas.ToDictionary(p => p.Key, p => Encode(p.Value), StringComparer.Ordinal);
            files.Add("manifest.json", Encode(manifest));
            var assembly = typeof(SchemaCommand).Assembly;
            const string prefix = "Authoring.";
            foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal)))
            {
                var name = resource[prefix.Length..];
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                // Preserve the exact pinned Scenario/Recording bytes and the upstream notice.
                files.Add(name is "Gua.LICENSE" or Workspace ? name : Path.Combine("examples", name), buffer.ToArray());
            }

            // Check the entire set before creating anything. A regeneration fills missing
            // files, never opens an existing file for writing, and leaves other files alone.
            var missing = new List<(string Path, byte[] Contents)>();
            foreach (var (name, contents) in files)
            {
                token.ThrowIfCancellationRequested();
                var path = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(root, name));
                if (!File.Exists(path) && !Directory.Exists(path)) missing.Add((path, contents));
                else if (!Matches(root, path, contents))
                    return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "SchemaOutputConflict", 2);
            }
            foreach (var (path, contents) in missing)
            {
                token.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var file = new FileStream(ArtifactPathAuthority.LocalStorageRoot(path), FileMode.CreateNew, FileAccess.Write);
                file.Write(contents);
            }
            return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "SchemasExported", 0, manifest);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "SchemaExportInterrupted", 4); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException or NotSupportedException)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "SchemaExportFailed", 2); }
    }

    private static byte[] Encode(object value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });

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
