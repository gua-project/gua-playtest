using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Execution;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

// QA's Xcode provider inherits its host's output handles. Keep Xcode output out of JSON,
// and deliver only the device binding and local app metadata to that host (no keys).
internal static class IosProductInstaller
{
    private sealed record Install(RuntimeDevice Device, string Bundle, string Root, Product Product);

    internal static IosDeviceDeployment Create(RuntimeDevice device, string app, string bundle, VerifiedProduct? built = null)
    {
        var deployment = new IosDeviceDeployment(device.DeviceId, app, bundle, Gua.Playtest.Runner.Preparation.DeviceReservation.DirectoryPath,
            LocalToolProcess.RunAsync, async token =>
            {
                Product product;
                try { product = await DescribeAsync(app, built, token); }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                    or OperationCanceledException or Win32Exception) { return false; }
                var request = new Install(device, bundle, Path.GetDirectoryName(app)!, product);
                int exit = await QaToolHost.RunAsync(QaToolHost.Create("--qa-ios-install-host"), request,
                    Stream.Null, Stream.Null, token);
                return exit switch { 0 => true, 3 => false, _ => throw new IOException("InstallUnconfirmed") };
            });
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("MacXcodeRequired");
        return deployment;
    }

    internal static async Task<Product> DescribeAsync(string app, VerifiedProduct? built, CancellationToken token)
    {
        var name = Path.GetFileName(app);
        var executable = built?.EntryPoint;
        if (executable == null)
        {
            // Accept a binary or XML Info.plist. QA also checks this exact value in the signature.
            var path = Path.GetTempFileName();
            try
            {
                await LocalToolProcess.RunAsync("/usr/bin/plutil",
                    ["-extract", "CFBundleExecutable", "raw", "-o", path, Path.Combine(app, "Info.plist")], token);
                if (new FileInfo(path).Length > 1024) throw new InvalidDataException();
                var file = (await File.ReadAllTextAsync(path, token)).TrimEnd('\n', '\r');
                if (file.Length == 0 || Path.GetFileName(file) != file || file is "." or "..") throw new InvalidDataException();
                executable = Path.Combine(app, file);
            }
            finally { File.Delete(path); }
        }
        if (Path.GetDirectoryName(executable) != app || File.GetAttributes(app).HasFlag(FileAttributes.ReparsePoint)
            || File.GetAttributes(executable).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
        using var input = File.OpenRead(executable);
        var hash = built?.Sha256 ?? Convert.ToHexString(await SHA256.HashDataAsync(input, token));
        return new(name, Path.Combine(name, Path.GetFileName(executable)), hash, built?.CommitSha);
    }

    internal static async Task<int> RunAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS()) return 3;
        try
        {
            var request = await JsonSerializer.DeserializeAsync<Install>(Console.OpenStandardInput(), cancellationToken: token);
            if (request == null) return 3;
            var verified = await request.Product.VerifyAsync(request.Root, token);
            var session = new IosDevice(request.Device, request.Bundle, new MacRuntimeKeyStore()).Open();
            try { await session.DeployAsync(verified, token); }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException
                or UnauthorizedAccessException or OperationCanceledException or Win32Exception)
            {
                // Only a verified pre-install failure can release the reservation.
                try { await session.DisposeAsync(); }
                catch (IOException) { return 2; }
                return 3;
            }
            await session.DisposeAsync();
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException
            or JsonException or OperationCanceledException or Win32Exception) { return 3; }
    }
}
