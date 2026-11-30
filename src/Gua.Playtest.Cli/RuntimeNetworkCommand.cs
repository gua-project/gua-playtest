using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.GuaIntegration;

namespace Gua.Playtest.Cli;

internal static class RuntimeNetworkCommand
{
    private sealed record Profile(Guid Device, string Endpoint, bool TrustedIsolatedLan, string Build);
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false
    };

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken ct)
    {
        Task<int> Result(int exit, string code) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);
        if (args is not ["runtime-network", var action, "--profile", var file] || action is not ("observe" or "store-key") ||
            !Path.IsPathFullyQualified(file)) return await Result(2, "InvalidRuntimeNetworkArguments");
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return await Result(2, "RuntimeKeyStoreUnavailable");
        try
        {
            var profile = await LoadProfileAsync(file, ct);
            if (action == "store-key")
            {
                var buffer = new byte[67];
                try
                {
                    int count = OperatingSystem.IsMacOS() ? await RuntimeKeychain.ReadInputAsync(buffer, ct) : await CloudCredentialCommand.ReadStandardInputAsync(buffer, ct);
                    if (count < 0) return await Result(2, "RedirectedKeyPipeRequired");
                    if (count > 0 && buffer[count - 1] == 10)
                    {
                        count--;
                        if (count > 0 && buffer[count - 1] == 13) count--;
                    }
                    if (!RuntimeNetworkObservation.ValidKey(buffer.AsSpan(0, count))) return await Result(2, "InvalidRuntimeKey");
                    ct.ThrowIfCancellationRequested();
                    return (OperatingSystem.IsMacOS() ? RuntimeKeychain.Store(profile.CredentialTarget, buffer, count) : CloudCredentialCommand.Store(profile.CredentialTarget, buffer, count))
                        ? await Result(0, "RuntimeKeyStored") : await Result(2, "RuntimeKeyStoreUnavailable");
                }
                finally { CryptographicOperations.ZeroMemory(buffer); }
            }

            using var lease = ReserveDevice(profile.Device);
            if (lease is null) return await Result(2, "DeviceBusy");

            var key = OperatingSystem.IsMacOS() ? RuntimeKeychain.Read(profile.CredentialTarget) : CloudCredentialCommand.ReadSecretBytes(profile.CredentialTarget);
            try { await RuntimeNetworkObservation.ObserveAsync(profile, key, ct); }
            finally { CryptographicOperations.ZeroMemory(key); }
            return await Result(0, "RuntimeBuildObserved");
        }
        catch (OperationCanceledException) { return ct.IsCancellationRequested ? await Result(4, "Interrupted") : await Result(2, "RuntimeTimeout"); }
        catch (InvalidDataException ex) when (ex.Message == "RuntimeBuildMismatch") { return await Result(2, "RuntimeBuildMismatch"); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or WebSocketException or HttpRequestException or KeyNotFoundException or FormatException)
        { return await Result(2, "RuntimeNetworkUnavailable"); }
    }

    internal static async Task<RuntimeNetworkProfile> LoadProfileAsync(string file, CancellationToken ct)
    {
        using var input = File.OpenRead(file);
        if (input.Length > 4096) throw new InvalidDataException("InvalidRuntimeProfile");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, ct);
        var settings = JsonSerializer.Deserialize<Profile>(bytes, Json) ?? throw new JsonException();
        return new RuntimeNetworkProfile(settings.Device, settings.Endpoint, settings.TrustedIsolatedLan, settings.Build);
    }

    internal static FileStream? ReserveDevice(Guid device)
    {
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gua.Playtest", "device-reservations");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, device.ToString("D") + ".lock");
        try { return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException) when (File.Exists(path)) { return null; }
    }
}
