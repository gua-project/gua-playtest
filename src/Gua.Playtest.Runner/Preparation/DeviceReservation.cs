using System.Threading;

namespace Gua.Playtest.Runner.Preparation;

/// <summary>A create-only device marker. A crashed owner leaves the device reserved until inspected.</summary>
public sealed class DeviceReservation : IDisposable
{
    private string? path;
    private DeviceReservation(string path) => this.path = path;
    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Gua.Playtest", "device-reservations");

    public static DeviceReservation Acquire(Guid device) => Acquire(device, DirectoryPath);
    internal static DeviceReservation Acquire(Guid device, string directory)
    {
        if (device == Guid.Empty) throw new ArgumentException("InvalidDevice", nameof(device));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, device.ToString("D") + ".lock");
        try { using var marker = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(path)) { throw new PreparationException(PreparationStage.Ownership, PreparationCode.Busy); }
        return new(path);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref path, null) is { } owned) File.Delete(owned);
    }
}
