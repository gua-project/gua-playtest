using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Preparation;
using Gua.Testing;

namespace Gua.Playtest.Cli;

/// <summary>Owns the locked executable or device reservation until Run finalization returns.</summary>
internal sealed class RuntimeRunTarget : IDisposable
{
    private readonly FileStream lease;
    private int disposed;
    private readonly string? secret;
    internal Uri Endpoint { get; }
    internal LaunchCommand? Launch { get; }
    internal RuntimeNetworkProfile? Profile { get; }
    internal GuaNetworkBridgeEndpoint? Network { get; }
    internal HostMode Mode => Profile is null ? HostMode.Launch : HostMode.Attach;
    internal EffectiveSetting BuildSetting { get; }

    private RuntimeRunTarget(Uri endpoint, FileStream image, LaunchCommand launch, string hash)
    {
        Endpoint = endpoint;
        lease = image;
        Launch = launch;
        BuildSetting = new("gameExecutableSha256", hash.ToLowerInvariant(), "locked-image-and-OS-listener-owner");
    }

    private RuntimeRunTarget(RuntimeNetworkProfile profile, FileStream reservation, string key)
    {
        Profile = profile;
        Endpoint = profile.Endpoint;
        lease = reservation;
        secret = key;
        Network = new GuaNetworkBridgeEndpoint(Endpoint.AbsoluteUri, key);
        BuildSetting = new("gameBuildId", profile.Build, "authenticated-game-ui-marker");
    }

    internal static async Task<RuntimeRunTarget> OpenAsync(Dictionary<string, List<string>> options,
        List<string> roots, EnvironmentDocument environment, bool playerChild, CancellationToken token)
    {
        string One(string name) => options.TryGetValue(name, out var values) && values.Count == 1
            ? values[0] : throw new InvalidDataException("RuntimeArgumentsRequired");
        var endpoint = new Uri(environment.Connection.Endpoint);
        if (options.ContainsKey("--network-profile"))
        {
            if (new[] { "--executable", "--executable-sha256", "--working-directory", "--child-env", "--argument" }.Any(options.ContainsKey))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            var path = StaticPathAuthority.File(One("--network-profile"), roots, "RuntimeInputOutsideRoots");
            var profile = await RuntimeNetworkCommand.LoadProfileAsync(path, token);
            if (profile.Endpoint != endpoint || profile.Build != environment.BuildId)
                throw new InvalidDataException("InvalidRuntimeProfile");
            var reservation = RuntimeNetworkCommand.ReserveDevice(profile.Device) ?? throw new InvalidDataException("DeviceBusy");
            try
            {
                var bytes = OperatingSystem.IsMacOS() ? RuntimeKeychain.Read(profile.CredentialTarget)
                    : CloudCredentialCommand.ReadSecretBytes(profile.CredentialTarget);
                try { return new(profile, reservation, Encoding.ASCII.GetString(bytes)); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            catch { reservation.Dispose(); throw; }
        }

        var executable = StaticPathAuthority.File(One("--executable"), roots, "RuntimeExecutableOutsideRoots");
        var working = StaticPathAuthority.Directory(One("--working-directory"), roots, "RuntimeWorkingDirectoryOutsideRoots");
        var hash = One("--executable-sha256");
        if (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigit(c)) || environment.BuildId != "sha256-" + hash.ToLowerInvariant())
            throw new InvalidDataException("RuntimeBuildIdentityInvalid");
        var image = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(image, token)) != hash.ToLowerInvariant())
                throw new InvalidDataException("RuntimeBuildHashMismatch");
            if (endpoint.Scheme != "ws" || endpoint.Host != "127.0.0.1" || endpoint.AbsolutePath != "/" ||
                endpoint.Port <= 0 || endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0)
                throw new InvalidDataException("WindowsLoopbackRequired");
            var child = ReplayRunCommand.ChildEnvironment(endpoint.Port, playerChild ? "Player" : "Debug");
            foreach (var binding in options.GetValueOrDefault("--child-env") ?? [])
            {
                var split = binding.IndexOf('=');
                if (split <= 0 || binding[..split] is not ("APPDATA" or "FACTORY_SAVE_DIR") || child.ContainsKey(binding[..split]))
                    throw new InvalidDataException("RuntimeChildEnvironmentInvalid");
                child.Add(binding[..split], StaticPathAuthority.Directory(binding[(split + 1)..], roots, "RuntimeSaveOutsideRoots"));
            }
            return new(endpoint, image, new(executable, working, options.GetValueOrDefault("--argument") ?? [], child), hash);
        }
        catch { image.Dispose(); throw; }
    }

    internal PersistenceRedactor CreateRedactor() => new(secret is null ? [] : [secret], ["password", "token", "authorization", "secretValue"]);

    internal JsonElement Configuration(string hash, object limits, PersistenceRedactor redactor, ArtifactLimits artifactLimits, string? targetId = null)
        => Launch is null
            ? redactor.RedactDocument(JsonSerializer.SerializeToElement(new { driver = targetId is null ? "observation-only" : "single-ui-click",
                clock = "real", hostMode = "attach", sourceEnvironmentCopySha256 = hash, device = Profile!.Device, limits, clickTargetId = targetId }), artifactLimits)
            : ObservationRunCommand.EffectiveConfiguration(hash, limits, Launch, BuildSetting.Value, redactor, artifactLimits, targetId);

    internal void Verify(IOwnedProcessIdentity? process)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Profile is null) WindowsBridgeOwner.Require(Endpoint, process ?? throw new InvalidOperationException("OwnedProcessIdentityRequired"));
    }
    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        lease.Dispose();
    }
}
