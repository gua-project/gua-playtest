using System.Security.Cryptography;
using System.Text.Json;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

internal static class InspectCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token, Func<RuntimeNetworkProfile, CancellationToken, Task<byte[]>>? readKey = null)
    {
        Task<int> Failure(string code) => CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", code, 2);
        bool offline = args is ["inspect", "--catalog", _];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            token.ThrowIfCancellationRequested();
            if (offline)
            {
                var file = StaticPathAuthority.ExplicitLocalFile(args[2]);
                var saved = await AuthoringFiles.ReadAsync<PublicCatalog>(file, PublicCatalog.MaxBytes, token);
                saved.Validate();
                token.ThrowIfCancellationRequested();
                return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "CatalogRead", 0, saved);
            }
            if (args is not ["inspect", "--network-profile", var input, "--export", var destination] ||
                string.IsNullOrWhiteSpace(destination) || destination.StartsWith("--", StringComparison.Ordinal))
                return await Failure("InvalidInspectArguments");
            var path = ArtifactPathAuthority.LocalStorageRoot(destination);
            if (File.Exists(path) || Directory.Exists(path)) return await Failure("CatalogOutputConflict");
            if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return await Failure("RuntimeKeyStoreUnavailable");

            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var ct = timeout.Token;
            var profile = await RuntimeNetworkCommand.LoadProfileAsync(StaticPathAuthority.ExplicitLocalFile(input), ct);
            using var lease = DeviceReservation.Acquire(profile.Device);
            var key = await (readKey ?? ReadKeyAsync)(profile, ct);
            PublicCatalog catalog;
            try { catalog = await Task.Run(() => CatalogInspection.Capture(profile, key, ct), ct); }
            finally { CryptographicOperations.ZeroMemory(key); }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog, AuthoringFiles.StrictJson);
            if (bytes.Length > PublicCatalog.MaxBytes) return await Failure("CatalogTooLarge");
            AuthoringFiles.Publish(path, bytes, ct);
            return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "CatalogExported", 0, catalog);
        }
        catch (Exception) when (token.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "InspectInterrupted", 4); }
        catch (Exception) when (timeout.IsCancellationRequested) { return await Failure("InspectTimeout"); }
        catch (PreparationException ex) when (ex.Code == PreparationCode.Busy) { return await Failure("DeviceBusy"); }
        catch (InvalidDataException ex) when (ex.Message == "RuntimeBuildMismatch") { return await Failure("RuntimeBuildMismatch"); }
        catch (Exception) { return await Failure(offline ? "InvalidCatalog" : "InspectFailed"); }
    }

    private static Task<byte[]> ReadKeyAsync(RuntimeNetworkProfile profile, CancellationToken token) =>
        OperatingSystem.IsMacOS() ? RuntimeKeychain.ReadAsync(profile.CredentialTarget, token)
            : Task.FromResult(WindowsRuntimeKeys.Read(profile));
}
