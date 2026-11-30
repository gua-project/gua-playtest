using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Core;
using Gua.Runtime;
using Gua.Testing;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

public sealed class RuntimeNetworkBuildTests
{
    [Fact]
    public void GuardedNetworkClickRechecksTheGameBuildBeforeDispatch()
    {
        using var runtime = new GuaRuntime();
        void Frame(string build)
        {
            runtime.BeginFrame("fixture");
            runtime.RegisterNode(new("play", "button", "Play", new(0, 0, 10, 10)));
            runtime.RegisterNode(new("playtest-build." + build, "text", "Build", new(0, 0, 10, 10)));
            runtime.EndFrame();
        }
        Frame("approved");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var key = RandomNumberGenerator.GetHexString(64, lowercase: true);
        Assert.True(runtime.StartNetworkInspectorBridge(IPAddress.Loopback, key, port));
        var url = $"ws://127.0.0.1:{port}";
        var profile = new RuntimeNetworkProfile(Guid.NewGuid(), url, true, "approved");
        using var observations = new BridgeObservations(url, GuaObservationProfile.Debug, TimeSpan.FromSeconds(3),
            100, 65536, new GuaNetworkBridgeEndpoint(url, key), profile);
        using var click = observations.CreateGuardedUiClick();
        Frame("different");
        var dispatches = 0;
        var error = Assert.Throws<InvalidDataException>(() => click.Click("play", () => dispatches++, default));
        Assert.Equal("RuntimeBuildMismatch", error.Message);
        Assert.Equal(0, dispatches);
        Assert.False(runtime.TryConsumeAction(GuaActionType.Click, "play", out _));
    }

    [Fact]
    public void CancellationAfterTreeReceiptPreventsSuccess()
    {
        using var tree = JsonDocument.Parse("""
            {"schemaVersion":2,"frameSequence":1,"revision":1,"screen":"fixture","nodes":[
                {"id":"playtest-build.approved","role":"text","visible":true,"enabled":true,"bounds":{},"actions":[]}]}
            """);
        var profile = new RuntimeNetworkProfile(Guid.NewGuid(), "ws://localhost:8080", true, "approved");
        RuntimeNetworkObservation.ConfirmBuild(tree.RootElement, profile, CancellationToken.None);
        Assert.Throws<OperationCanceledException>(() =>
            RuntimeNetworkObservation.ConfirmBuild(tree.RootElement, profile, new CancellationToken(canceled: true)));
    }
}
