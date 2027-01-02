using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

internal static class GameTimeOptions
{
    internal const string ControlProfile = "--network-control-profile";
    internal static readonly string[] Names = ["--time-mode", "--step-ticks", "--time-scale", "--time-scope", "--time-control-port"];
    internal static GameTimeSettings Resolve(EnvironmentDocument environment, Func<string, string?> option)
    {
        if (Names.All(key => option(key) is null)) return (environment.TimeControl ?? GameTimeSettings.Default).Freeze();
        // Do not inherit parameters from a different mode, or silently override
        // the environment's required scope or control endpoint.
        if (environment.TimeControl is not null || option("--time-mode") is not { } mode)
            throw new InvalidDataException("TimeControlInvalid");
        int? Number(string name) => option(name) is not { } text ? null :
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                ? n : throw new InvalidDataException("TimeControlInvalid");
        double? scale = option("--time-scale") is not { } ratio ? null :
            double.TryParse(ratio, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var value)
                ? value : throw new InvalidDataException("TimeControlInvalid");
        return new GameTimeSettings(mode, Number("--step-ticks"), scale, option("--time-scope")?.Split(','),
            Number("--time-control-port")).Freeze();
    }

    internal static GameTimeSettings ResolveRuntime(EnvironmentDocument environment, Dictionary<string, List<string>> options)
    {
        var config = Resolve(environment, key => options.GetValueOrDefault(key)?.Single());
        var network = options.ContainsKey("--network-profile");
        if (options.ContainsKey(ControlProfile) != (network && config.Mode != GameTimeSettings.Real) ||
            network && config.Mode != GameTimeSettings.Real && (config.ControlPort.HasValue || environment.Profile != "Player"))
            throw new InvalidDataException("TimeControlHostRequired");
        if (config.Mode == GameTimeSettings.Real) return config;
        if (environment.Profile is not ("Player" or "Debug"))
            throw new InvalidDataException("TimeControlHostRequired");
        if (environment.Profile == "Player" && config.ControlPort == new Uri(environment.Connection.Endpoint).Port)
            throw new InvalidDataException("TimeControlPortConflict");
        return config;
    }

    internal static GuaGameTime Create(GameTimeSettings config, RuntimeRunTarget target,
        SystemProcessLauncher launcher, ResourceLimits limits, bool gameInput = false, bool buttons = false, bool keyboard = false)
    {
        var endpoint = config.ControlPort is { } port ? new UriBuilder(target.Endpoint) { Port = port }.Uri : target.Endpoint;
        void Verify()
        {
            target.Verify(launcher.Process);
            if (target.Pair is null && endpoint != target.Endpoint)
                WindowsBridgeOwner.Require(endpoint, launcher.Process ?? throw new InvalidOperationException("OwnedProcessIdentityRequired"));
        }
        var timeout = TimeSpan.FromMilliseconds(limits.WaitTimeoutMilliseconds);
        var maxBytes = checked((int)limits.MaxObservationBytes);
        if (target.NetworkPair is { } remote)
            return remote.CreateTime(config, timeout, maxBytes, Verify, buttons, keyboard);
        if (target.Pair is { } pair)
            return GuaGameTime.ForLocalPlayer(config, pair.Control, timeout, maxBytes, Verify, port =>
                pair.VerifyPeer(launcher.Process ?? throw new InvalidOperationException("OwnedProcessIdentityRequired"), port),
                pair.Buttons, pair.Keyboard);
        return gameInput ? GuaGameTime.ForGameInput(config, endpoint, timeout, maxBytes, Verify)
            : new GuaGameTime(config, endpoint, timeout, maxBytes, Verify);
    }

    internal static JsonElement Describe(JsonElement configuration, GameTimeSettings settings)
    {
        // Preserve the existing identity hash for legacy runs.
        if (settings.Mode == GameTimeSettings.Real) return configuration;
        var copy = JsonNode.Parse(configuration.GetRawText())!.AsObject();
        copy["timeControl"] = JsonSerializer.SerializeToNode(settings, JsonSerializerOptions.Web);
        return JsonSerializer.SerializeToElement(copy);
    }
}
