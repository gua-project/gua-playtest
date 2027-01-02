using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

// Store only local inputs. Never persist CLI fragments supplied by a scenario,
// a model, a project file or a Cloud job, nor translate them into approvals.
internal sealed record GameProfile(string Name, string Mode, Dictionary<string, List<string>> Settings)
{
    private static readonly string[] Paths =
    [
        "--allow-root", "--scenario", "--environment", "--output-root", "--executable", "--working-directory",
        "--network-profile", "--network-control-profile", "--planner-script", "--explore-policy", "--codex-executable",
        "--plan", "--managed-root"
    ];

    internal static bool ValidName(string name) => Regex.IsMatch(name, @"\A[a-zA-Z0-9][a-zA-Z0-9._-]{0,47}\z")
        && !ExploreProvider.LooksPrivate(name);

    internal string? Value(string key) => Settings.GetValueOrDefault(key)?.FirstOrDefault();
    internal static string[] Flatten(Dictionary<string, List<string>> options) =>
        options.SelectMany(pair => pair.Value.SelectMany(value => new[] { pair.Key, value })).ToArray();

    internal RunInvocation Invoke(string[] extra)
    {
        // Only a caller can switch provider. Do not inherit provider-specific
        // settings when switching, or infer a provider from a child argument.
        if (Mode is "scripted" or "ai" or "click" && extra.Length > 0)
        {
            var settings = new Dictionary<string, List<string>>(Settings);
            var selectProvider = extra is ["--provider", _, ..];
            var changed = selectProvider && extra[1] != Value("--provider");
            if (selectProvider) settings.Remove("--provider");
            // Only remove saved defaults. Duplicate user options still go
            // through the normal parser, and child arguments stay opaque.
            var keys = extra.Where((_, index) => index % 2 == 0);
            if (changed || keys.Contains("--codex-executable")) settings.Remove("--codex-executable");
            if (changed || keys.Contains("--codex-model")) settings.Remove("--codex-model");
            return new(selectProvider ? "ai" : Mode, [.. Flatten(settings), .. extra]);
        }
        return new(Mode, [.. Flatten(Settings), .. extra]);
    }

    internal void Check()
    {
        if (!ValidName(Name)) throw new InvalidDataException("InvalidGameName");
        if (Settings.Count is 0 or > 40 || Settings.Any(pair => pair.Value is not { Count: > 0 and <= 128 } ||
            !Paths.Contains(pair.Key) && !GameTimeOptions.Names.Contains(pair.Key) &&
            pair.Key is not ("--executable-sha256" or "--provider" or "--codex-model" or "--target-id" or "--allow-button"
                or "--allow-key" or "--press-action" or "--press-key" or "--hold-action" or "--argument") ||
            pair.Value.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > 4096 || value.Any(char.IsControl) ||
                Paths.Contains(pair.Key) && !Path.IsPathFullyQualified(value) ||
                ExploreProvider.LooksPrivate(value))))
            throw new InvalidDataException("InvalidGameSettings");
        _ = Invoke([]).Options(); // Enforce the actual mode's arity, length and option rules on every load.
        if (Value("--allow-root") is null || Value("--output-root") is null || Value("--environment") is null ||
            (Mode == "replay" ? Value("--plan") is null || Value("--managed-root") is null : Value("--scenario") is null) ||
            (Value("--executable") is null) == (Value("--network-profile") is null) ||
            Value("--argument") is not null && Settings["--argument"] is not ["--headless"] ||
            Mode == "ai" && Value("--provider") is not ("codex" or "scripted" or LivePlanner.Model) ||
            Value("--provider") != "codex" && (Value("--codex-executable") is not null || Value("--codex-model") is not null) ||
            Mode is "click" or "clicks" or "scripted" or "ai" && Value("--target-id") is null ||
            Settings.GetValueOrDefault("--target-id")?.Any(id => !ApprovedUiSetup.ValidTarget(id)) == true)
            throw new InvalidDataException("InvalidGameSettings");
        if (Value("--network-profile") is not null)
        {
            if (Mode is "ai" or "scripted" or "clicks" || Value("--working-directory") is not null ||
                Value("--executable-sha256") is not null || Value("--argument") is not null)
                throw new InvalidDataException("InvalidGameSettings");
        }
        else if (Value("--working-directory") is null || Value("--executable-sha256") is not { Length: 64 } hash ||
            !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("InvalidGameSettings");
    }

    internal static async Task<string> HashAsync(string executable, IEnumerable<string> roots, CancellationToken token)
    {
        var file = StaticPathAuthority.File(executable, roots, "RuntimeInputOutsideRoots");
        using var stream = FileIdentity.OpenRegular(file).Stream;
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }

    internal static async Task<GameProfile> CreateAsync(string name, RunInvocation run, CancellationToken token)
    {
        var settings = run.Options();
        foreach (var key in Paths)
            if (settings.TryGetValue(key, out var paths)) settings[key] = paths.ConvertAll(CliEntry.Local);
        var profile = new GameProfile(name, run.Mode, settings);
        if (!settings.TryGetValue("--allow-root", out var roots)) throw new InvalidDataException("RuntimeArgumentsRequired");
        if (profile.Value("--executable") is { } executable)
        {
            settings.TryAdd("--working-directory", [Path.GetDirectoryName(executable)!]);
            var hash = await HashAsync(executable, roots, token);
            if (profile.Value("--executable-sha256") is { } expected && !hash.Equals(expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("RuntimeBuildHashMismatch");
            settings["--executable-sha256"] = [hash];
        }
        profile.Check();
        await profile.InspectAsync(token);
        return profile;
    }

    internal async Task<(EnvironmentDocument Environment, ScenarioDocument? Scenario)> InspectAsync(CancellationToken token)
    {
        var roots = Settings["--allow-root"];
        var validator = StaticPathAuthority.Validator(roots);
        string FilePath(string key) => StaticPathAuthority.File(Value(key)!, roots, "RuntimeInputOutsideRoots");
        StaticPathAuthority.Directory(Value("--output-root")!, roots, "RuntimeOutputOutsideRoots");
        if (Value("--working-directory") is { } working)
            StaticPathAuthority.Directory(working, roots, "RuntimeInputOutsideRoots");
        foreach (var path in new[] { "--network-profile", "--network-control-profile", "--planner-script", "--explore-policy" })
            if (Value(path) is not null) FilePath(path);
        var env = await validator.ValidateFileAsync(FilePath("--environment"), token);
        token.ThrowIfCancellationRequested();
        if (!env.IsValid || env.Document is not EnvironmentDocument environment)
            throw new InvalidDataException("RuntimeInputInvalid");
        if (Value("--executable-sha256") is { } hash) RuntimeRunTarget.ValidateHash(hash, environment);
        var time = GameTimeOptions.ResolveRuntime(environment, Settings);
        if (Value("--provider") == "codex" && time.Mode != GameTimeSettings.Real)
            throw new InvalidDataException("TimeControlHostRequired");
        if (Value("--network-profile") is not null)
        {
            var network = await RuntimeNetworkCommand.LoadProfileAsync(FilePath("--network-profile"), token);
            if (new Uri(environment.Connection.Endpoint) != network.Endpoint || environment.BuildId != network.Build)
                throw new InvalidDataException("InvalidRuntimeProfile");
        }
        if (Mode == "replay")
        {
            StaticPathAuthority.Directory(Value("--managed-root")!, roots, "RuntimeInputOutsideRoots");
            var plan = await validator.ValidateFileAsync(FilePath("--plan"), token);
            token.ThrowIfCancellationRequested();
            if (!plan.IsValid || plan.Document is not ReplayPlanDocument replay) throw new InvalidDataException("RuntimeInputInvalid");
            var pinned = plan.Files.Values.Single(file => file.Sha256 == replay.Scenario.Sha256);
            return (environment, pinned.CopyJson().Deserialize<ScenarioDocument>(JsonSerializerOptions.Web));
        }
        var result = await validator.ValidateFileAsync(FilePath("--scenario"), token);
        token.ThrowIfCancellationRequested();
        if (!result.IsValid || result.Document is not ScenarioDocument scenario)
            throw new InvalidDataException("RuntimeInputInvalid");
        if (Mode == "input") _ = GameInputSequence.Resolve(scenario, environment, Settings);
        else if (Mode == "script")
        {
            var limits = EffectiveExecution.Resolve(scenario, environment).Limits;
            _ = await ScriptedExploreOptions.LoadAsync(scenario, environment, Settings, roots,
                new(checked((int)limits.RegexTimeoutMilliseconds), checked((int)limits.RegexMaxPatternLength)), token);
        }
        // Fixture bindings remain per-run approvals, never registry data.
        else _ = ObservationRunCommand.ValidateTargets(scenario, environment, Settings, Mode != "observe",
            Mode is "scripted" or "ai", Mode == "clicks", Value("--provider") == LivePlanner.Model, Value("--provider") == "codex");
        return (environment, scenario);
    }
}
