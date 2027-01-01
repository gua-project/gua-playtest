using Gua.Execution;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;

namespace Gua.Playtest.Cli;

internal sealed record IosDeviceSettings(Guid Device, string Endpoint, bool TrustedIsolatedLan, string Build,
    string EnvironmentFile, string OutputRoot, string AllowedRoot, Guid Generation)
{
    internal RuntimeNetworkProfile Profile => new(Device, Endpoint, TrustedIsolatedLan, Build);
    internal string Account => Profile.CredentialTarget + "/" + Generation.ToString("N");

    internal async Task ValidateAsync(CancellationToken token)
    {
        var profile = Profile;
        if (!Path.IsPathFullyQualified(AllowedRoot) || !Path.IsPathFullyQualified(EnvironmentFile) ||
            !Path.IsPathFullyQualified(OutputRoot)) throw new InvalidDataException("InvalidDevicePaths");
        var path = StaticPathAuthority.File(EnvironmentFile, [AllowedRoot], "InvalidDevicePaths");
        StaticPathAuthority.Directory(OutputRoot, [AllowedRoot], "InvalidDevicePaths");
        var report = await StaticPathAuthority.Validator([AllowedRoot]).ValidateFileAsync(path, token);
        token.ThrowIfCancellationRequested();
        if (!report.IsValid || report.Document is not EnvironmentDocument env || !ObservationRunCommand.SupportsEnvironment(env, singleClick: false) ||
            env.TimeControl is { Mode: not GameTimeSettings.Real } ||
            env.BuildId != profile.Build || new Uri(env.Connection.Endpoint) != profile.Endpoint)
            throw new InvalidDataException("DeviceEnvironmentMismatch");
    }
}

internal sealed class IosDeviceRegistry(string directory)
{
    internal static IosDeviceRegistry Local => new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Gua.Playtest", "ios-devices"));

    internal static bool ValidName(string name) => Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9_-]{0,47}\z") && !Guid.TryParse(name, out _);

    private string PathFor(string name)
    {
        if (!ValidName(name)) throw new InvalidDataException("InvalidDeviceName");
        return Path.Combine(directory, name + ".json");
    }

    private string Registrations => Path.Combine(directory, "registered-devices");
    private string Binding(Guid generation) => Path.Combine(directory, generation.ToString("N") + ".binding");
    private sealed record RunPaths(string EnvironmentFile, string OutputRoot, string AllowedRoot);

    private static readonly JsonSerializerOptions Json = new()
    {
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static T Read<T>(string path) where T : class
    {
        using var stream = File.OpenRead(path);
        return Read<T>(stream);
    }

    private static T Read<T>(Stream stream) where T : class
    {
        if (stream.Length > 32768) throw new InvalidDataException("InvalidDeviceSettings");
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("InvalidDeviceSettings");
    }

    internal IosDeviceSettings Load(string name)
    {
        var legacy = PathFor(name);
        var path = Path.Combine(Registrations, name + ".json");
        if (!File.Exists(path))
        {
            if (!File.Exists(legacy)) throw new InvalidDataException("DeviceNotRegistered");
            return Read<IosDeviceSettings>(legacy);
        }
        // QA validates the runtime profile but its 1.0 reader accepts duplicate
        // and unknown fields. Bind that validation to our strict snapshot before
        // resolving the key, including on systems where an open path can be replaced.
        using var registration = File.OpenRead(path);
        var snapshot = Read<RuntimeDevice>(registration);
        var device = new DeviceRegistry(Registrations, new MacRuntimeKeyStore()).Load(name);
        if (device != snapshot || !Guid.TryParseExact(device.RuntimeKeyReference.Split('/')[^1], "N", out var generation))
            throw new InvalidDataException("InvalidDeviceSettings");
        var paths = Read<RunPaths>(Binding(generation));
        var settings = new IosDeviceSettings(device.DeviceId, device.Endpoint, device.TrustedIsolatedLan, device.ExpectedBuild,
            paths.EnvironmentFile, paths.OutputRoot, paths.AllowedRoot, generation);
        if (device.RuntimeKeyReference != settings.Account) throw new InvalidDataException("InvalidDeviceSettings");
        return settings;
    }

    private FileStream Lock(string name) => new(PathFor(name) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal async Task<(IosDeviceSettings Settings, string Key)> OpenAsync(string name, CancellationToken token)
    {
        if (!Directory.Exists(directory)) throw new InvalidDataException("DeviceNotRegistered");
        using var owner = Lock(name);
        var settings = Load(name);
        var bytes = await RuntimeKeychain.ReadAsync(settings.Account, token);
        try { return (settings, Encoding.ASCII.GetString(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task RegisterAsync(string name, bool update, IosDeviceSettings settings, byte[] key,
        Func<string, byte[], int, bool> store, Action<string> forget, CancellationToken token)
    {
        var legacy = PathFor(name);
        Directory.CreateDirectory(directory);
        using var owner = Lock(name);
        var registered = File.Exists(Path.Combine(Registrations, name + ".json"));
        var previous = registered || File.Exists(legacy) ? Load(name) : null;
        if (update != (previous is not null)) throw new InvalidDataException(update ? "DeviceNotRegistered" : "DeviceAlreadyRegistered");
        if (previous is not null && previous.Device != settings.Device) throw new InvalidDataException("DeviceIdentityMismatch");
        await settings.ValidateAsync(token);
        if (!RuntimeNetworkObservation.ValidKey(key)) throw new InvalidDataException("InvalidRuntimeKey");

        // Stage the Playtest-only settings and key under a new generation. QA's verified
        // registry rename is the single publication point. Failed updates keep the old pair.
        var next = settings with { Generation = Guid.NewGuid() };
        var binding = Binding(next.Generation);
        try
        {
            var paths = new RunPaths(next.EnvironmentFile, next.OutputRoot, next.AllowedRoot);
            await using (var file = new FileStream(binding, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(file, paths, Json, token);
                if (file.Length > 32768) throw new InvalidDataException("InvalidDevicePaths");
                file.Flush(true);
            }
            token.ThrowIfCancellationRequested();
            if (!store(next.Account, key, key.Length)) throw new InvalidDataException("RuntimeKeyStoreUnavailable");
            try
            {
                token.ThrowIfCancellationRequested();
                await RuntimeNetworkObservation.RegisterAsync(Registrations, name,
                    next.Profile.Runtime with { RuntimeKeyReference = next.Account }, registered, key, token);
            }
            catch { forget(next.Account); throw; }
        }
        catch { File.Delete(binding); throw; }
        if (previous is not null)
        {
            forget(previous.Account);
            // Publication is already committed. A stale path-only binding must
            // not make a successful update appear to have rolled back.
            if (registered)
            {
                try { File.Delete(Binding(previous.Generation)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
