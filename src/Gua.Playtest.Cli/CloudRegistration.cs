namespace Gua.Playtest.Cli;

// These locks coordinate local profile publication and standalone outbox delivery.
// RunnerCloudClient owns the separate token exchange lock.
internal static class CloudRegistration
{
    static FileStream OpenLock(string target, string purpose)
    {
        var directory = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gua.Playtest", "registration-locks"));
        var path = Path.Combine(directory.FullName, target.Split('/')[^1] + purpose + ".lock");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal static FileStream? TryLock(string target, string purpose)
    {
        try { return OpenLock(target, purpose); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 || !OperatingSystem.IsWindows() && (e.HResult & 0xffff) is 11 or 35) { return null; }
    }

    internal static async Task<FileStream> LockAsync(string target, CancellationToken ct, string purpose)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryLock(target, purpose) is { } owner) return owner;
            await Task.Delay(50, ct);
        }
    }
}
