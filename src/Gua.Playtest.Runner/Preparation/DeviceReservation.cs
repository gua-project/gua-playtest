namespace Gua.Playtest.Runner.Preparation;

// Keep the shared lock location and map a QA reservation conflict to the Playtest Busy cause.
internal static class DeviceReservation
{
    internal static string DirectoryPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Gua.Playtest", "device-reservations");

    internal static Gua.Execution.DeviceReservation Acquire(Guid device, string? directory = null)
    {
        var root = directory ?? DirectoryPath;
        try { return Gua.Execution.DeviceReservation.Acquire(root, device); }
        catch (IOException) when (File.Exists(Path.Combine(root, device.ToString("D") + ".lock")))
        { throw new PreparationException(PreparationStage.Ownership, PreparationCode.Busy); }
    }
}
