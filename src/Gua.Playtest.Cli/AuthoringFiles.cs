using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal static class AuthoringFiles
{
    internal static readonly JsonSerializerOptions StrictJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        MaxDepth = 16
    };

    internal static async Task<T> ReadAsync<T>(string authorizedPath, int limit, CancellationToken token)
    {
        var bytes = await ReadBytesAsync(authorizedPath, limit, token);
        return JsonSerializer.Deserialize<T>(bytes, StrictJson) ?? throw new JsonException();
    }

    internal static async Task<byte[]> ReadBytesAsync(string authorizedPath, int limit, CancellationToken token)
    {
        using var file = File.OpenRead(authorizedPath);
        long length = file.Length;
        if (length > limit) throw new InvalidDataException();
        var bytes = new byte[(int)length];
        await file.ReadExactlyAsync(bytes, token);
        if (file.ReadByte() != -1) throw new InvalidDataException();
        return bytes;
    }

    internal static async Task<object> ReadCatalogAsync(string authorizedPath, CancellationToken token)
    {
        var root = await ReadAsync<JsonElement>(authorizedPath, PublicCatalog.MaxBytes, token);
        switch (root.GetProperty("schemaVersion").GetInt32())
        {
            case 1:
                var snapshot = root.Deserialize<PublicCatalog>(StrictJson)!;
                snapshot.Validate();
                return snapshot;
            case 2:
                var definitions = root.Deserialize<PublicDefinitions>(StrictJson)!;
                definitions.Validate();
                return definitions;
            default: throw new InvalidDataException();
        }
    }

    // Publish only complete files. A failed batch can be safely resumed by init.
    internal static void Publish(string path, byte[] contents, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(ArtifactPathAuthority.LocalStorageRoot(path))!;
        Directory.CreateDirectory(parent);
        var temporary = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(parent, Path.GetRandomFileName()));
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            using (stream) stream.Write(contents);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, ArtifactPathAuthority.LocalStorageRoot(path), overwrite: false);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }
    }
}

internal sealed record PlaytestProject(int SchemaVersion, string[] Files);
