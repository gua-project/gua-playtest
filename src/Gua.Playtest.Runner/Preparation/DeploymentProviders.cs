using Gua.Playtest.Core;

namespace Gua.Playtest.Runner.Preparation;

/// <summary>Creates a fresh #8 preparation owner for each trusted Run.</summary>
public interface IDeploymentProvider
{
    HostPreparation CreatePreparation(PreparationPolicy policy, IClock clock, IPreparationTrace trace);
}

internal interface IDeviceDeployment
{
    IReservedDevice Reserve();
}

internal interface IReservedDevice
{
    bool Release();
    Task InstallAndLaunchAsync(CancellationToken token);
}

public sealed class DesktopDeploymentProvider(IProcessLauncher launcher, IPreparationConnector connector) : IDeploymentProvider
{
    public HostPreparation CreatePreparation(PreparationPolicy policy, IClock clock, IPreparationTrace trace)
        => new(policy, clock, launcher, connector, trace);
}

/// <summary>The #72 adapter authenticates the peer bound to the approved CoreDevice ID and endpoint.
/// A missing device binding, missing credential or failed authentication must reject the connection.</summary>
public interface IAuthenticatedDeviceConnector
{
    ValueTask<IPreparationConnection> ConnectAsync(Guid device, Uri endpoint, CancellationToken token);
}

public sealed class IosDeploymentProvider(IosDeviceDeployment device, IAuthenticatedDeviceConnector connector) : IDeploymentProvider
{
    private sealed class BoundConnector(Guid id, IAuthenticatedDeviceConnector connector) : IPreparationConnector
    {
        public ValueTask<IPreparationConnection> ConnectAsync(Uri endpoint, CancellationToken token)
            => connector.ConnectAsync(id, endpoint, token);
    }

    public HostPreparation CreatePreparation(PreparationPolicy policy, IClock clock, IPreparationTrace trace)
    {
        ArgumentNullException.ThrowIfNull(connector);
        if (policy.HostMode != HostMode.Attach || !policy.RequireBuildAttestation)
            throw new ArgumentException("AttestedAttachRequired", nameof(policy));
        return new(policy, clock, new SystemProcessLauncher(), new BoundConnector(device.Id, connector), trace, device);
    }
}
