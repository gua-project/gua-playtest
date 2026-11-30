using System.Text.Json;
using Gua.Playtest.GuaIntegration;
using Xunit;

namespace Gua.Playtest.Bridge.Tests;

public sealed class RuntimeNetworkBuildTests
{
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
