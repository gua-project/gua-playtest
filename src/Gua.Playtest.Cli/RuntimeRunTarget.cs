using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Preparation;
using Gua.Testing;

namespace Gua.Playtest.Cli;

/// <summary>Keeps local launch evidence and authenticated attach configuration for one Run.</summary>
internal sealed class RuntimeRunTarget : IDisposable
{
    private readonly LinuxBridgeOwner linuxOwner = new();
    private readonly FileStream? imageLock;
    private readonly IosDeviceDeployment? iosDevice;
    private int disposed;
    private readonly string? secret;
    internal Uri Endpoint { get; }
    internal LaunchCommand? Launch { get; }
    internal LocalPlayerTime? Pair { get; private init; }
    internal RuntimeNetworkProfile? Profile { get; }
    internal GuaNetworkBridgeEndpoint? Network { get; }
    internal HostMode Mode => Profile is null ? HostMode.Launch : HostMode.Attach;

    internal const int ConnectAttempts = 100;
    // Cold engine startup can take longer than 100 * 25 ms. Spread the same
    // finite probes across the launch budget, retaining responsive polling and
    // the original absolute preparation deadline. Attach keeps its old cadence.
    internal static TimeSpan ConnectDelay(HostMode mode, long prepareMilliseconds) =>
        TimeSpan.FromMilliseconds(mode == HostMode.Launch ? Math.Clamp(prepareMilliseconds / ConnectAttempts, 25, 250) : 25);
    internal EffectiveSetting BuildSetting { get; }

    private RuntimeRunTarget(Uri endpoint, FileStream image, LaunchCommand launch, string hash)
    {
        Endpoint = endpoint;
        imageLock = image;
        Launch = launch;
        BuildSetting = new("gameExecutableSha256", hash.ToLowerInvariant(),
            OperatingSystem.IsLinux() ? "proc-image-and-listener-owner" : "locked-image-and-OS-listener-owner");
    }

    private RuntimeRunTarget(RuntimeNetworkProfile profile, string key, IosDeviceDeployment? iosDevice)
    {
        this.iosDevice = iosDevice;
        Profile = profile;
        Endpoint = profile.Endpoint;
        secret = key;
        Network = new GuaNetworkBridgeEndpoint(Endpoint.AbsoluteUri, key);
        BuildSetting = new("gameBuildId", profile.Build, "authenticated-game-ui-marker");
    }

    // A child argument can itself spell "--network-profile". Only a parsed
    // attachment option permits macOS here. Named iOS devices use their own path.
    internal static void RequireSupportedPlatform(IReadOnlyDictionary<string, List<string>> options)
    {
        if (!OperatingSystem.IsWindows() && !(OperatingSystem.IsMacOS() && options.ContainsKey("--network-profile")))
            throw new InvalidDataException("WindowsRuntimeRequired");
    }

    internal static async Task<RuntimeRunTarget> OpenAsync(Dictionary<string, List<string>> options,
        List<string> roots, EnvironmentDocument environment, GameTimeSettings time, CancellationToken token, PipelineIosTarget? deployment = null,
        (IosDeviceSettings Settings, string Key)? named = null)
    {
        string One(string name) => options.TryGetValue(name, out var values) && values.Count == 1
            ? values[0] : throw new InvalidDataException("RuntimeArgumentsRequired");
        var endpoint = new Uri(environment.Connection.Endpoint);
        if (named.HasValue || options.ContainsKey("--network-profile"))
        {
            if (time.Mode != GameTimeSettings.Real) throw new InvalidDataException("TimeControlHostRequired");
            if (new[] { "--executable", "--executable-sha256", "--working-directory", "--child-env", "--argument" }.Any(options.ContainsKey))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            var profile = named?.Settings.Profile ?? await RuntimeNetworkCommand.LoadProfileAsync(
                StaticPathAuthority.File(One("--network-profile"), roots, "RuntimeInputOutsideRoots"), token);
            if (profile.Endpoint != endpoint || profile.Build != environment.BuildId)
                throw new InvalidDataException("InvalidRuntimeProfile");
            IosDeviceDeployment? ios = null;
            if (deployment is not null)
            {
                if (profile.Device != deployment.Device) throw new InvalidDataException("InvalidRuntimeProfile");
                try { ios = IosProductInstaller.Create(profile.Runtime, deployment.App, deployment.Bundle, deployment.Product); }
                catch (ArgumentException error) { throw new InvalidDataException("InvalidRuntimeProfile", error); }
            }
            if (named is { } registered) return new(profile, registered.Key, ios);
            var bytes = OperatingSystem.IsMacOS() ? await RuntimeKeychain.ReadAsync(profile.CredentialTarget, token)
                : WindowsRuntimeKeys.Read(profile);
            try { return new(profile, Encoding.ASCII.GetString(bytes), ios); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }

        if (deployment is not null) throw new InvalidDataException("InvalidRuntimeProfile");
        var executable = StaticPathAuthority.File(One("--executable"), roots, "RuntimeExecutableOutsideRoots");
        var working = StaticPathAuthority.Directory(One("--working-directory"), roots, "RuntimeWorkingDirectoryOutsideRoots");
        var hash = One("--executable-sha256");
        ValidateHash(hash, environment);
        var image = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var name = Path.GetFileName(executable);
            try { await new Gua.Execution.Product(name, name, hash).VerifyAsync(Path.GetDirectoryName(executable)!, token); }
            catch (InvalidDataException e) { throw new InvalidDataException("RuntimeBuildHashMismatch", e); }
            var player = environment.Profile == "Player";
            var child = WindowsChildEnvironment(options, roots, endpoint, player);
            return new(endpoint, image, new(executable, working, options.GetValueOrDefault("--argument") ?? [], child), hash)
            {
                Pair = player && time.Mode != GameTimeSettings.Real ? new(endpoint, time.ControlPort) : null
            };
        }
        catch { image.Dispose(); throw; }
    }

    internal static void ValidateHash(string hash, EnvironmentDocument environment)
    {
        if (hash.Length != 64 || hash.Any(c => !char.IsAsciiHexDigit(c)) || environment.BuildId != "sha256-" + hash.ToLowerInvariant())
            throw new InvalidDataException("RuntimeBuildIdentityInvalid");
    }

    internal static Dictionary<string, string> WindowsChildEnvironment(Dictionary<string, List<string>> options,
        List<string> roots, Uri endpoint, bool playerChild)
    {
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
        return child;
    }

    internal PersistenceRedactor CreateRunRedactor(IEnumerable<string> additional)
    {
        var secrets = additional.ToList();
        if (secret is not null) secrets.Add(secret);
        if (Pair is not null) secrets.Add(Pair.Launch.RedactionValue);
        return new(secrets, ["password", "token", "authorization", "secretValue"]);
    }
    internal static PersistenceRedactor CreateRedactor(string? secret) =>
        new(secret is null ? [] : [secret], ["password", "token", "authorization", "secretValue"]);

    internal JsonElement Configuration(string hash, object limits, PersistenceRedactor redactor, ArtifactLimits artifactLimits,
        string? targetId = null, ApprovedUiSetup? setup = null)
    {
        var document = Launch is null
            ? JsonSerializer.SerializeToElement(new { driver = targetId is null ? "observation-only" : "single-ui-click",
                clock = "real", sourceEnvironmentCopySha256 = hash, device = Profile!.Device, limits, clickTargetId = targetId })
            : ObservationRunCommand.EffectiveConfiguration(hash, limits, Launch, BuildSetting.Value, redactor, artifactLimits, targetId);
        var effective = JsonNode.Parse(document.GetRawText())!.AsObject();
        effective["hostMode"] = Mode == HostMode.Launch ? "launch" : "attach";
        effective["strictStart"] = true;
        effective["currentRestorable"] = false;
        effective["manualInputExcluded"] = false;
        effective["gameStateIsolated"] = false;
        if (setup is not null) effective["setup"] = setup.Description();
        return redactor.RedactDocument(JsonSerializer.SerializeToElement(effective), artifactLimits);
    }

    private sealed class BoundConnector(RuntimeNetworkProfile profile, IPreparationConnector connector) : IAuthenticatedDeviceConnector
    {
        public ValueTask<IPreparationConnection> ConnectAsync(Guid device, Uri endpoint, CancellationToken token)
            => profile.Device == device && profile.Endpoint == endpoint ? connector.ConnectAsync(endpoint, token)
                : throw new InvalidDataException("InvalidRuntimeProfile");
    }

    internal IDeploymentProvider DeploymentProvider(IProcessLauncher launcher, IPreparationConnector connector)
        => iosDevice is null ? new DesktopDeploymentProvider(launcher, connector)
            : new IosDeploymentProvider(iosDevice, new BoundConnector(Profile!, connector));

    internal void Verify(IOwnedProcessIdentity? process)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed) != 0, this);
        if (Profile is not null) return;
        if (process is null) throw new InvalidOperationException("OwnedProcessIdentityRequired");
        if (Pair is not null) Pair.Verify(process);
        else if (OperatingSystem.IsLinux()) linuxOwner.Require(Endpoint.Port, process, BuildSetting.Value);
        else WindowsBridgeOwner.Require(Endpoint, process);
    }
    public void Dispose()
    {
        Interlocked.Exchange(ref disposed, 1);
        imageLock?.Dispose();
    }
}
