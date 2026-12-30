using System.Security.Cryptography;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

/// <summary>One allow-root for a validation pass. Only watch retains dependency fingerprints.</summary>
internal sealed class ValidationInputs(string root)
{
    private readonly record struct Dependency(string Path, bool Directory);
    private readonly record struct Stamp(FileIdentity Identity, long? Length, string? Digest);
    private readonly Dictionary<Dependency, Stamp?> observed = new();
    private FileIdentity? pinned;

    internal static ValidationInputs Watch(string directory, params string?[] entries)
    {
        var full = Path.TrimEndingDirectorySeparator(ArtifactPathAuthority.LocalStorageRoot(directory));
        var inputs = new ValidationInputs(full) { pinned = FileIdentity.ReadDirectory(full) };
        foreach (var entry in entries)
            if (entry is not null) inputs.Local(entry);
        return inputs;
    }

    internal string File(string input, string refusal) => pinned is null
        ? StaticPathAuthority.File(input, [root], refusal) : Track(input, false, refusal);

    internal StaticContractValidator Validator() => pinned is null
        ? StaticPathAuthority.Validator([root])
        : new([root], path => File(path, "ReferenceOutsideAllowedRoots"),
            path => Track(path, true, "ReferenceOutsideAllowedRoots"));

    private string Local(string path)
    {
        var full = ArtifactPathAuthority.LocalPath(path, "InvalidPath");
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (full == root || full.StartsWith(prefix, StringComparison.Ordinal)) return full;
        // Never probe a child through an untrusted spelling. Rebase only a case
        // alias of the pinned directory, after rejecting links in its parents.
        if (!(full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) ||
            FileIdentity.ReadDirectory(ArtifactPathAuthority.LocalStorageRoot(full[..root.Length])) != pinned)
            throw new InvalidDataException("ReferenceOutsideAllowedRoots");
        return root + full[root.Length..];
    }

    private void RequireRoot()
    {
        if (FileIdentity.ReadDirectory(ArtifactPathAuthority.LocalStorageRoot(root)) != pinned)
            throw new InvalidDataException("WatchRootUnavailable");
    }

    private string Track(string input, bool directory, string refusal)
    {
        var entry = new Dependency(Local(input), directory);
        if (!observed.TryGetValue(entry, out var stamp))
            observed.Add(entry, stamp = Probe(entry));
        if (stamp is null) throw new InvalidDataException(refusal);
        // Do not use a previous observation as authority for the next read.
        RequireRoot();
        try
        {
            return directory ? ArtifactPathAuthority.AuthorizeDirectory(entry.Path, [root], refusal)
                : ArtifactPathAuthority.AuthorizeFile(entry.Path, [root], refusal);
        }
        catch
        {
            // The editor may have held or renamed the file only during this read.
            // A subsequent successful probe must invalidate the failure even when
            // the original bytes, file ID and timestamp have all been restored.
            observed[entry] = null;
            throw;
        }
    }

    private Stamp? Probe(Dependency entry)
    {
        RequireRoot();
        try
        {
            const string refusal = "InvalidAllowedRoots";
            if (entry.Directory)
            {
                var path = ArtifactPathAuthority.AuthorizeDirectory(entry.Path, [root], refusal);
                return new(FileIdentity.ReadDirectory(path), 0, null);
            }
            var file = ArtifactPathAuthority.AuthorizeFile(entry.Path, [root], refusal);
            var (stream, identity) = FileIdentity.OpenRegular(file);
            using (stream)
            {
                // Unix identity checks use a nonblocking native descriptor, which
                // does not observe .NET sharing locks. Check the validator's actual
                // read mode too. A held lock is distinct from a missing name.
                using var shared = OperatingSystem.IsWindows() ? null : SharedRead(file);
                if (!OperatingSystem.IsWindows() && shared is null) return new(identity, null, null);
                if (shared is not null && FileIdentity.Read(shared.SafeFileHandle) != identity) return null;
                var length = stream.Length;
                // No valid static input exceeds 4 MiB. Never stream an unbounded growing file.
                if (length > 4 * 1024 * 1024) return new(identity, length, null);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                Span<byte> buffer = stackalloc byte[8192];
                for (long remaining = length; remaining > 0;)
                {
                    var block = buffer[..(int)Math.Min(remaining, buffer.Length)];
                    stream.ReadExactly(block);
                    hash.AppendData(block);
                    remaining -= block.Length;
                }
                if (stream.ReadByte() != -1) return null;
                return new(identity, length, Convert.ToHexString(hash.GetHashAndReset()));
            }
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        { return null; } // Retain missing/refused local names so recreation can repair the owner.
    }

    private static FileStream? SharedRead(string file)
    {
        try { return System.IO.File.OpenRead(file); }
        catch (IOException) { return null; }
    }

    internal void BeginPass()
    {
        RequireRoot();
        observed.Clear();
    }

    internal bool Changed(CancellationToken token)
    {
        RequireRoot();
        foreach (var (entry, stamp) in observed)
        {
            token.ThrowIfCancellationRequested();
            if (stamp != Probe(entry)) return true;
        }
        return false;
    }
}
