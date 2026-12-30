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

    // A caller can select an inputs subdirectory as its own allowed root. Ownership
    // markers cover descendants too. Inspect names only, never open the authority key.
    private static bool IsManaged(string path)
    {
        for (var directory = Path.GetDirectoryName(path); directory is not null; directory = Path.GetDirectoryName(directory))
            if (Path.Exists(Path.Combine(directory, ".owner")) ||
                Path.Exists(Path.Combine(directory, ".plan-authority"))) return true;
        return false;
    }

    // Validate a same-directory proposal before replacing an unchanged authoring file.
    internal static async Task<T> ReplaceAsync<T>(string input, string root, ValidatedFile source, byte[] proposal,
        Func<ValidatedFile, T> verify, CancellationToken token)
    {
        string Destination()
        {
            var path = ArtifactPathAuthority.LocalStorageRoot(input);
            if (StaticPathAuthority.File(path, [root], "EditRejected") != source.Path ||
                IsManaged(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                throw new InvalidDataException();
            return path;
        }

        token.ThrowIfCancellationRequested();
        var path = Destination();
        var temporary = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(Path.GetDirectoryName(path)!,
            Path.GetRandomFileName() + Path.GetExtension(path)));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temporary, options);
        bool published = false;
        try
        {
            await using (stream) await stream.WriteAsync(proposal, token);
            var validator = StaticPathAuthority.Validator([root]);
            var candidate = await validator.ValidateFileAsync(temporary, token);
            token.ThrowIfCancellationRequested();
            if (candidate.Document is not (ScenarioDocument or EnvironmentDocument)) throw new InvalidDataException();
            var revised = candidate.Files.Values.Single();
            var result = verify(revised);

            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temporary, File.GetUnixFileMode(path));
            var pending = await AuthoringFiles.ReadBytesAsync(ArtifactPathAuthority.LocalStorageRoot(temporary), revised.ByteLength, token);
            if (!proposal.AsSpan().SequenceEqual(revised.CopyBytes()) || !pending.AsSpan().SequenceEqual(proposal)) throw new InvalidDataException();
            var current = await AuthoringFiles.ReadBytesAsync(Destination(), source.ByteLength, token);
            if (!current.AsSpan().SequenceEqual(source.CopyBytes())) throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            File.Replace(temporary, path, null);
            published = true;
            return result;
        }
        finally { if (!published) File.Delete(temporary); }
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
