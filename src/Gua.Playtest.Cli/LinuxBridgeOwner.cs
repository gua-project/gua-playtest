using System.Security.Cryptography;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

// The launched native Player must own the sole IPv4 loopback listener.
// Do not accept wildcard or dual-stack alternatives, even for the same process.
internal sealed class LinuxBridgeOwner
{
    private int verifiedPid;

    internal void Require(int port, IOwnedProcessIdentity process, string imageSha256)
    {
        if (process.HasExited) throw new InvalidOperationException("OwnedProcessExited");
        var pid = process.ProcessId;
        var listeners = Listeners("/proc/net/tcp", port).Concat(Listeners("/proc/net/tcp6", port)).Take(2).ToArray();
        if (listeners.Length == 0) throw new ConnectionNotReadyException();
        if (listeners.Length != 1 || listeners[0].Address != "0100007F" || listeners[0].Inode == "0" ||
            !Directory.EnumerateFiles($"/proc/{pid}/fd").Any(path =>
                new FileInfo(path).LinkTarget == $"socket:[{listeners[0].Inode}]"))
            throw new InvalidOperationException("ListenerOwnerMismatch");
        if (Volatile.Read(ref verifiedPid) != pid)
        {
            using var image = File.OpenRead($"/proc/{pid}/exe");
            if (Convert.ToHexStringLower(SHA256.HashData(image)) != imageSha256)
                throw new InvalidOperationException("RuntimeBuildHashMismatch");
            Volatile.Write(ref verifiedPid, pid);
        }
        if (process.HasExited) throw new InvalidOperationException("OwnedProcessExited");
    }

    private static IEnumerable<(string Address, string Inode)> Listeners(string table, int port)
    {
        var suffix = $":{port:X4}";
        foreach (var line in File.ReadLines(table).Skip(1))
        {
            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields[3] == "0A" && fields[1].EndsWith(suffix, StringComparison.Ordinal))
                yield return (fields[1][..^5], fields[9]);
        }
    }
}
