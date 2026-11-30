using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Gua.Playtest.Cli;

internal static class CloudCredentialCommand
{
    internal const int MaxTokenBytes = 2560; // CRED_MAX_CREDENTIAL_BLOB_SIZE

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken cancellation, Func<byte[], CancellationToken, Task<int>> readInput)
    {
        Task<int> Result(int exit, string code) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);

        if (args is not ["cloud-auth", var action, "--origin", var origin, "--project", var project]
            || action is not ("store" or "forget")
            || !TryTarget(origin, project, out var target))
            return await Result(2, "CloudAuthArgumentsInvalid");
        if (!OperatingSystem.IsWindows()) return await Result(2, "CloudCredentialStoreUnavailable");

        var bytes = new byte[MaxTokenBytes + 3]; // CRLF and one overflow sentinel.
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (action == "forget")
            {
                if (!CredDelete(target, 1, 0) && Marshal.GetLastWin32Error() != 1168)
                    return await Result(2, "CloudCredentialStoreUnavailable");
                return await Result(0, "LocalCloudCredentialForgotten");
            }

            var count = await readInput(bytes, cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (count < 0) return await Result(2, "RedirectedTokenPipeRequired");
            if (count > 0 && bytes[count - 1] == 10)
            {
                count--;
                if (count > 0 && bytes[count - 1] == 13) count--;
            }
            if (count is < 1 or > MaxTokenBytes || bytes.AsSpan(0, count).ContainsAnyExceptInRange((byte)33, (byte)126))
                return await Result(2, "CloudTokenInputInvalid");

            cancellation.ThrowIfCancellationRequested();
            if (!Store(target, bytes, count)) return await Result(2, "CloudCredentialStoreUnavailable");
            return await Result(0, "LocalCloudCredentialStored");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return await Result(4, "CloudAuthInterrupted"); }
        catch (IOException) { return await Result(2, "CloudTokenInputUnavailable"); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool Store(string target, byte[] bytes, int count)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var credential = new Credential { Type = 1, TargetName = target, BlobSize = (uint)count,
                Blob = pinned.AddrOfPinnedObject(), Persist = 2 };
            return CredWrite(ref credential, 0);
        }
        finally { pinned.Free(); }
    }

    internal static bool TryTarget(string origin, string project, out string target)
    {
        target = string.Empty;
        if (origin.Length > 512 || !Regex.IsMatch(origin, @"\Ahttps://(?:[A-Za-z0-9.\-]+|\[[A-Fa-f0-9:.]+\])(:[0-9]+)?/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri) || uri.Port is < 1 or > 65535
            || !Regex.IsMatch(project, @"\A[A-Za-z0-9_-]{1,128}\z"))
            return false;
        var scope = uri.GetLeftPart(UriPartial.Authority) + "/" + project;
        target = "Gua.Playtest/CloudRunner/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        return true;
    }

    internal static string ReadToken(string target)
    {
        var bytes = ReadSecretBytes(target);
        try { return Encoding.ASCII.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static byte[] ReadSecretBytes(string target)
    {
        if (!CredRead(target, 1, 0, out var pointer)) throw new InvalidDataException();
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.BlobSize is 0 or > MaxTokenBytes) throw new InvalidDataException();
            var bytes = new byte[credential.BlobSize];
            try
            {
                Marshal.Copy(credential.Blob, bytes, 0, bytes.Length);
                if (bytes.AsSpan().ContainsAnyExceptInRange((byte)33, (byte)126)) throw new InvalidDataException();
                return bytes;
            }
            catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        }
        finally { CredFree(pointer); }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr pointer);
    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr pointer);

    // A synchronous Windows stdin pipe can ignore ReadAsync cancellation while empty.
    // Read only available bytes and observe cancellation between polls.
    private static readonly SemaphoreSlim StdinReader = new(1, 1);

    internal static async Task<int> ReadStandardInputAsync(byte[] bytes, CancellationToken cancellation)
    {
        if (!Console.IsInputRedirected || !StdinReader.Wait(0)) return -1;
        try
        {
            using var handle = new SafeFileHandle(GetStdHandle(-10), ownsHandle: false);
            if (handle.IsInvalid || GetFileType(handle) != 3) return -1;
            using var input = Console.OpenStandardInput();
            return await ReadPipeAsync(handle, input, bytes, cancellation);
        }
        finally { StdinReader.Release(); }
    }

    internal static async Task<int> ReadPipeAsync(SafeHandle handle, Stream input, byte[] bytes, CancellationToken cancellation)
    {
        var count = 0;
        while (count < bytes.Length)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!PeekNamedPipe(handle, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
            {
                if (Marshal.GetLastWin32Error() == 109) break; // ERROR_BROKEN_PIPE: writer closed.
                throw new IOException();
            }
            if (available == 0)
            {
                await Task.Delay(25, cancellation);
                continue;
            }
            var length = (int)Math.Min(available, (uint)(bytes.Length - count));
            var read = input.Read(bytes, count, length);
            if (read == 0) break;
            count += read;
        }
        return count;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetStdHandle(int stdHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafeHandle handle, IntPtr buffer, uint size, IntPtr read, out uint available, IntPtr left);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWrite(ref Credential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDelete(string target, uint type, uint flags);
}
