using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Cloud.Client;
using Gua.Playtest.Cli;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class CloudCredentialTests
{
    [Fact]
    public async Task StoreIsAbsentFromHelpAndCannotWrite()
    {
        using var help = new StringWriter();
        Assert.Equal(0, await CliApplication.ExecuteAsync(["--help-all", "--json"], help));
        using var result = JsonDocument.Parse(help.ToString());
        var commands = result.RootElement.GetProperty("help").GetString();
        Assert.Contains("gua-playtest cloud-auth forget", commands);
        Assert.DoesNotContain("cloud-auth store", commands);
        using var response = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(
            ["cloud-auth", "store", "--origin", "https://example.test", "--project", "test", "--json"], response));
        Assert.Contains("CloudAuthArgumentsInvalid", response.ToString());
    }

    [Theory]
    [InlineData("http://example.test")]
    [InlineData("https://marker-secret@example.test")]
    [InlineData("https://example.test/?token=marker-secret")]
    public async Task InvalidOriginIsRejectedBeforeInputAndNeverEchoed(string origin)
    {
        using var output = new StringWriter();
        var exit = await CliApplication.ExecuteAsync(["cloud-auth", "forget", "--origin", origin, "--project", "test", "--json"], output);
        Assert.Equal(2, exit);
        Assert.Contains("CloudAuthArgumentsInvalid", output.ToString());
        Assert.DoesNotContain(origin, output.ToString());
    }

    [Theory]
    [InlineData("https://example.test")]
    [InlineData("https://[::1]:8443")]
    public async Task QaUsesTheLegacyTargetAndPlaytestForgetsOnlyThatRegistration(string origin)
    {
        var project = Guid.NewGuid().ToString("N");
        var target = "Gua.Playtest/CloudRunner/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(origin + "/" + project)));
        Assert.True(CloudCredentialCommand.TryEndpoint(origin + "/", project, out var endpoint));
        Assert.Equal(target, endpoint.CredentialTarget);
        var other = new RunnerEndpoint(origin, project + "2");
        Assert.NotEqual(target, other.CredentialTarget);
        Assert.NotEqual(target, new RunnerEndpoint("https://other.test", project).CredentialTarget);

        using var output = new StringWriter();
        Task<int> Forget(string name) => CliApplication.ExecuteAsync(
            ["cloud-auth", "forget", "--origin", origin, "--project", name, "--json"], output);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(2, await Forget(project));
            Assert.Contains("CloudCredentialStoreUnavailable", output.ToString());
            return;
        }

        var store = new WindowsRunnerCredentials();
        Assert.False(store.Exists(endpoint));
        Assert.False(store.Exists(other));
        try
        {
            store.Store(endpoint, "marker-first"u8);
            store.Store(other, "marker-other"u8);
            Assert.Equal("marker-first", Read(target));
            store.Store(endpoint, "marker-second"u8);
            Assert.Equal("marker-second", Read(target));
            Assert.Equal(0, await Forget(project));
            Assert.Null(Read(target));
            Assert.Equal(0, await Forget(project));
            Assert.True(store.Exists(other));
            Assert.DoesNotContain("marker-", output.ToString());
        }
        finally { store.Forget(endpoint); store.Forget(other); }
    }

    [Fact]
    public async Task ForgettingCloudCredentialsPreservesTheSeparateLanKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        var id = Guid.NewGuid();
        var device = new RuntimeNetworkProfile(id, "wss://device.example:8765", false, "test");
        var endpoint = new RunnerEndpoint("https://device.example:8765", id.ToString("N"));
        var key = Encoding.ASCII.GetBytes(RandomNumberGenerator.GetHexString(64, lowercase: true));
        Assert.StartsWith("Gua.Playtest/RuntimeNetwork/", device.CredentialTarget);
        Assert.NotEqual(endpoint.CredentialTarget, device.CredentialTarget);
        var credentials = new WindowsRunnerCredentials();
        Assert.False(credentials.Exists(endpoint));
        Assert.Null(Read(device.CredentialTarget));
        try
        {
            credentials.Store(endpoint, "registration"u8);
            Assert.Throws<InvalidDataException>(() => WindowsRuntimeKeys.Read(device));
            Assert.True(WindowsRuntimeKeys.Store(device, key, key.Length));
            Assert.Equal("registration", Read(endpoint.CredentialTarget));
            Assert.Equal(0, await CliApplication.ExecuteAsync(
                ["cloud-auth", "forget", "--origin", "https://device.example:8765", "--project", id.ToString("N")], TextWriter.Null));
            Assert.False(credentials.Exists(endpoint));
            Assert.Equal(key, WindowsRuntimeKeys.Read(device));
        }
        finally
        {
            credentials.Forget(endpoint);
            CredDelete(device.CredentialTarget, 1, 0);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    [Fact]
    public async Task WindowsRuntimeKeyPipeIsCancellableEvenBeforeTheFirstByte()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = Guid.NewGuid().ToString("N");
        using var writer = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.Out);
        using var reader = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.In);
        var connected = writer.WaitForConnectionAsync();
        await reader.ConnectAsync(3000);
        await connected;
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var pending = WindowsRuntimeKeys.ReadPipeAsync(reader.SafePipeHandle, reader, new byte[67], stop.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    // Inspect only the randomly named test entry, independently of the QA writer.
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

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode)]
    private static extern bool CredDelete(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr pointer);
}
