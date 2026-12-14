using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Gua.Playtest.GuaIntegration;
using Microsoft.Win32.SafeHandles;

namespace Gua.Playtest.Cli;

// A runtime key is scoped to a device and endpoint. Never accept an arbitrary credential target here.
internal static class WindowsRuntimeKeys
{
    internal static bool Store(RuntimeNetworkProfile profile, byte[] bytes, int count)
    {
        var pinned = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var credential = new Credential { Type = 1, TargetName = profile.CredentialTarget, BlobSize = (uint)count,
                Blob = pinned.AddrOfPinnedObject(), Persist = 2 };
            return CredWrite(ref credential, 0);
        }
        finally { pinned.Free(); }
    }

    internal static byte[] Read(RuntimeNetworkProfile profile)
    {
        if (!CredRead(profile.CredentialTarget, 1, 0, out var pointer)) throw new InvalidDataException();
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.BlobSize != 64) throw new InvalidDataException();
            var bytes = new byte[credential.BlobSize];
            try
            {
                Marshal.Copy(credential.Blob, bytes, 0, bytes.Length);
                if (!RuntimeNetworkObservation.ValidKey(bytes)) throw new InvalidDataException();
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
}
