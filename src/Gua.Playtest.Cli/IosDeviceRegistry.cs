using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

    internal IosDeviceSettings Load(string name)
    {
        var path = PathFor(name);
        if (!File.Exists(path)) throw new InvalidDataException("DeviceNotRegistered");
        using var stream = File.OpenRead(path);
        if (stream.Length > 32768) throw new InvalidDataException("InvalidDeviceSettings");
        return JsonSerializer.Deserialize<IosDeviceSettings>(stream, Json) ?? throw new InvalidDataException("InvalidDeviceSettings");
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        IgnoreReadOnlyProperties = true, RespectRequiredConstructorParameters = true, AllowDuplicateProperties = false
    };

    private FileStream Lock(string name) => new(PathFor(name) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    internal (IosDeviceSettings Settings, string Key) Open(string name)
    {
        if (!File.Exists(PathFor(name))) throw new InvalidDataException("DeviceNotRegistered");
        using var owner = Lock(name);
        var settings = Load(name);
        var bytes = RuntimeKeychain.Read(settings.Account);
        try { return (settings, Encoding.ASCII.GetString(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task RegisterAsync(string name, bool update, IosDeviceSettings settings, byte[] key,
        Func<RuntimeNetworkProfile, ReadOnlyMemory<byte>, CancellationToken, Task> probe,
        Func<string, byte[], int, bool> store, Action<string> forget, CancellationToken token)
    {
        var path = PathFor(name);
        Directory.CreateDirectory(directory);
        using var owner = Lock(name);
        var previous = File.Exists(path) ? Load(name) : null;
        if (update != (previous is not null)) throw new InvalidDataException(update ? "DeviceNotRegistered" : "DeviceAlreadyRegistered");
        if (previous is not null && previous.Device != settings.Device) throw new InvalidDataException("DeviceIdentityMismatch");
        await settings.ValidateAsync(token);
        if (!RuntimeNetworkObservation.ValidKey(key)) throw new InvalidDataException("InvalidRuntimeKey");
        await probe(settings.Profile, key, token);
        var next = settings with { Generation = Guid.NewGuid() };
        var stage = path + "." + next.Generation.ToString("N");
        try
        {
            await File.WriteAllBytesAsync(stage, JsonSerializer.SerializeToUtf8Bytes(next, Json), token);
            token.ThrowIfCancellationRequested();
            if (!store(next.Account, key, key.Length)) throw new InvalidDataException("RuntimeKeyStoreUnavailable");
            try
            {
                token.ThrowIfCancellationRequested();
                File.Move(stage, path, overwrite: update);
            }
            catch { forget(next.Account); throw; }
        }
        finally { File.Delete(stage); }
        if (previous is not null) forget(previous.Account);
    }
}
