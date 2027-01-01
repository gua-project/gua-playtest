using Xunit;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Gua.Playtest.Cli;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Foundation.Tests;

public sealed class LinuxBridgeOwnerTests
{
    private sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "Linux procfs only";
        }
    }

    private sealed record Identity(int ProcessId, bool HasExited = false) : IOwnedProcessIdentity
    {
        public ValueTask WaitForExitAsync(CancellationToken token) => throw new NotSupportedException();
        public ValueTask<bool> ShutdownAsync(CancellationToken token) => throw new NotSupportedException();
    }

    [LinuxFact]
    public void OnlyTheAcquiredImageCanOwnTheLoopbackListener()
    {
        using var image = File.OpenRead("/proc/self/exe");
        var hash = Convert.ToHexStringLower(SHA256.HashData(image));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var self = new Identity(Environment.ProcessId);
        var owner = new LinuxBridgeOwner();
        owner.Require(port, self, hash);
        Assert.Throws<InvalidOperationException>(() => owner.Require(port, self with { HasExited = true }, hash));
        Assert.Throws<InvalidOperationException>(() => new LinuxBridgeOwner().Require(port, self, new string('0', 64)));
        listener.Stop();
        Assert.Throws<ConnectionNotReadyException>(() => owner.Require(port, self, hash));
    }

    [LinuxFact]
    public void RejectEvenAnOwnedWildcardListener()
    {
        using var listener = new TcpListener(IPAddress.Any, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Assert.Equal("ListenerOwnerMismatch", Assert.Throws<InvalidOperationException>(() =>
            new LinuxBridgeOwner().Require(port, new Identity(Environment.ProcessId), "")).Message);
    }
}
