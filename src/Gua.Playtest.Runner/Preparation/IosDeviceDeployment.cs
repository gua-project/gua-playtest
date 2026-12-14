using System.Text.RegularExpressions;

namespace Gua.Playtest.Runner.Preparation;

/// <summary>Approved local signed .app and CoreDevice identifier. USB or paired wireless device
/// services are selected by Xcode. Runtime traffic is handled separately by the authenticated connector.</summary>
public sealed class IosDeviceDeployment : IDeviceDeployment
{
    public Guid Id { get; }
    private readonly string app, bundle, reservations;
    private readonly Func<string, string[], CancellationToken, Task> run;
    private readonly Func<CancellationToken, Task<bool>>? install;

    public IosDeviceDeployment(Guid device, string app, string bundle)
        : this(device, app, bundle, DeviceReservation.DirectoryPath, LocalToolProcess.RunAsync)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("MacXcodeRequired");
    }

    internal IosDeviceDeployment(Guid device, string app, string bundle, string reservations,
        Func<string, string[], CancellationToken, Task> run, Func<CancellationToken, Task<bool>>? install = null)
    {
        if (device == Guid.Empty || !Path.IsPathFullyQualified(app) || !app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(app) || bundle.Length > 255 || !Regex.IsMatch(bundle, @"\A[A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9][A-Za-z0-9-]*)+\z"))
            throw new ArgumentException("InvalidIosDeployment");
        Id = device;
        this.app = Path.GetFullPath(app);
        this.bundle = bundle;
        this.reservations = reservations;
        this.run = run;
        this.install = install;
    }

    IReservedDevice IDeviceDeployment.Reserve() => Reserve();

    internal IReservedDevice Reserve() => new Reservation(this, DeviceReservation.Acquire(Id, reservations));

    private sealed class Reservation(IosDeviceDeployment device, Gua.Execution.DeviceReservation marker) : IReservedDevice
    {
        private bool uncertain;

        public bool Release()
        {
            if (uncertain) return false;
            marker.Dispose();
            return true;
        }

        public async Task InstallAndLaunchAsync(CancellationToken token)
        {
            var id = device.Id.ToString("D");
            var bundle = device.bundle;
            token.ThrowIfCancellationRequested();
            // For a registered or explicitly profiled device QA verifies and installs the
            // signed product. A bare CoreDevice UUID has no runtime profile to give IosDevice.
            if (device.install is { } install)
            {
                bool installed;
                try { installed = await install(token); }
                catch { uncertain = true; throw; }
                if (!installed)
                {
                    token.ThrowIfCancellationRequested();
                    throw new IOException("IosVerificationFailed");
                }
            }
            else
            {
                await device.run("/usr/bin/codesign", ["--verify", "--strict", "-R",
                    $"=identifier \"{bundle}\" and info[CFBundleIdentifier] = \"{bundle}\"", device.app], token);
                token.ThrowIfCancellationRequested();
            }
            try
            {
                if (device.install == null)
                    await device.run("/usr/bin/xcrun", ["devicectl", "device", "install", "app", "--device", id, device.app], token);
                token.ThrowIfCancellationRequested();
                // Playtest attaches through its Gua connector. Never terminate an app by bundle or by PID.
                await device.run("/usr/bin/xcrun", ["devicectl", "device", "process", "launch", "--device", id, bundle], token);
            }
            catch
            {
                // A failed or interrupted tool may have lost a reply after dispatch.
                uncertain = true;
                throw;
            }
        }
    }
    // Launch-only entry point. A Run reserves the same device for its entire ownership lifetime.
    public async Task DeployAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var reservation = Reserve();
        try { await reservation.InstallAndLaunchAsync(token); }
        finally { reservation.Release(); }
    }
}
