using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CloudCredentialTests
{
    [Theory]
    [InlineData("http://example.test")]
    [InlineData("https://marker-secret@example.test")]
    [InlineData("https://example.test/?token=marker-secret")]
    public async Task InvalidOriginIsRejectedBeforeInputAndNeverEchoed(string origin)
    {
        using var output = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(["cloud-auth", "store", "--origin", origin, "--project", "test", "--json"], output);
        Assert.Equal(2, exit);
        Assert.Contains("CloudAuthArgumentsInvalid", output.ToString());
        Assert.DoesNotContain(origin, output.ToString());
    }

    [Theory]
    [InlineData("https://example.test")]
    [InlineData("https://[::1]:8443")]
    public async Task ScopedCredentialCanBeReplacedAndForgotten(string origin)
    {
        var project = Guid.NewGuid().ToString("N");
        var target = "Gua.Playtest/CloudRunner/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin + "/" + project)));
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        Task<int> Run(string action, string token = "") => CloudCredentialCommand.ExecuteAsync(
            ["cloud-auth", action, "--origin", origin, "--project", project], output, diagnostics, true, default,
            (bytes, ct) => new MemoryStream(Encoding.ASCII.GetBytes(token)).ReadAtLeastAsync(bytes, bytes.Length, false, ct).AsTask());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(2, await Run("store", "marker-first"));
            Assert.Contains("CloudCredentialStoreUnavailable", output.ToString());
            return;
        }
        try
        {
            Assert.Equal(0, await Run("store", "marker-first\r\n"));
            Assert.Equal("marker-first", Read(target));
            Assert.Equal(0, await Run("store", "marker-second"));
            Assert.Equal(2, await Run("store", "marker-invalid\nextra"));
            Assert.Equal(2, await Run("store", new string('x', 2561)));
            using var writer = new System.IO.Pipes.NamedPipeServerStream(project, System.IO.Pipes.PipeDirection.Out);
            using var reader = new System.IO.Pipes.NamedPipeClientStream(".", project, System.IO.Pipes.PipeDirection.In);
            var connected = writer.WaitForConnectionAsync();
            await reader.ConnectAsync(3000);
            await connected;
            using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var pending = CloudCredentialCommand.ExecuteAsync(["cloud-auth", "store", "--origin", origin, "--project", project],
                output, diagnostics, true, stop.Token, (bytes, ct) => CloudCredentialCommand.ReadPipeAsync(reader.SafePipeHandle, reader, bytes, ct));
            Assert.Equal(4, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("marker-second", Read(target));
        }
        finally { Assert.Equal(0, await Run("forget")); }
        Assert.Null(Read(target));
        Assert.Equal(0, await Run("forget"));
        Assert.DoesNotContain("marker-", output.ToString() + diagnostics);
    }

    // Inspect only the randomly named test entry, independently of the production writer.
    private static string? Read(string target)
    {
        if (!CredRead(target, 1, 0, out var pointer))
        {
            Assert.Equal(1168, Marshal.GetLastWin32Error());
            return null;
        }
        try
        {
            var entry = Marshal.PtrToStructure<CredentialPrefix>(pointer);
            return Marshal.PtrToStringAnsi(entry.Blob, entry.Size);
        }
        finally { CredFree(pointer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CredentialPrefix
    {
        public uint Flags, Type;
        public IntPtr Target, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME Written;
        public int Size;
        public IntPtr Blob;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr pointer);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr pointer);
}
