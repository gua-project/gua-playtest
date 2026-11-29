using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Gua.Playtest.Runner.Preparation;

/// <summary>Approved local signed .app and CoreDevice identifier. USB or paired wireless device
/// services are selected by Xcode. Runtime traffic is handled separately by the authenticated connector.</summary>
public sealed class IosDeviceDeployment : IDeviceDeployment
{
    public Guid Id { get; }
    private readonly string app, bundle, reservations;
    private readonly Func<string, string[], CancellationToken, Task> run;

    public IosDeviceDeployment(Guid device, string app, string bundle)
        : this(device, app, bundle, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Gua.Playtest", "device-reservations"), RunToolAsync)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("MacXcodeRequired");
    }

    internal IosDeviceDeployment(Guid device, string app, string bundle, string reservations,
        Func<string, string[], CancellationToken, Task> run)
    {
        if (device == Guid.Empty || !Path.IsPathFullyQualified(app) || !app.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
            || !Directory.Exists(app) || bundle.Length > 255 || !Regex.IsMatch(bundle, @"\A[A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9][A-Za-z0-9-]*)+\z"))
            throw new ArgumentException("InvalidIosDeployment");
        Id = device;
        this.app = Path.GetFullPath(app);
        this.bundle = bundle;
        this.reservations = reservations;
        this.run = run;
    }

    IReservedDevice IDeviceDeployment.Reserve() => Reserve();


    internal IReservedDevice Reserve()
    {
        Directory.CreateDirectory(reservations);
        var path = Path.Combine(reservations, Id.ToString("D") + ".lock");
        try { using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(path))
        { throw new PreparationException(PreparationStage.Ownership, PreparationCode.Busy); }
        return new Reservation(this, path);
    }

    private sealed class Reservation(IosDeviceDeployment device, string path) : IReservedDevice
    {
        private bool uncertain;

        public bool Release()
        {
            if (uncertain) return false;
            File.Delete(path);
            return true;
        }

        public async Task InstallAndLaunchAsync(CancellationToken token)
        {
            var id = device.Id.ToString("D");
            var bundle = device.bundle;
            token.ThrowIfCancellationRequested();
            await device.run("/usr/bin/codesign", ["--verify", "--strict", "-R",
                $"=identifier \"{bundle}\" and info[CFBundleIdentifier] = \"{bundle}\"", device.app], token);
            token.ThrowIfCancellationRequested();
            try
            {
                await device.run("/usr/bin/xcrun", ["devicectl", "device", "install", "app", "--device", id, device.app], token);
                token.ThrowIfCancellationRequested();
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

    internal static async Task RunToolAsync(string tool, string[] arguments, CancellationToken token)
    {
        var info = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("DeviceToolUnavailable");
        process.StandardInput.Close();
        // Drain without buffering output or forwarding device details to logs.
        var output = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, token));
        try
        {
            await process.WaitForExitAsync(token);
            await output.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await output; } catch (OperationCanceledException) { }
            throw;
        }
        if (process.ExitCode != 0) throw new IOException("DeviceToolFailed");
    }
}
