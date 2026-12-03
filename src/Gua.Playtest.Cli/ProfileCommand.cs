using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

internal static class ProfileCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken ct)
    {
        Task<int> Fail(string code) => CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", code, 2);
        bool github = args is [.., "--github-source"];
        if (github) args = args[..^1];
        if (args is not ["profile", "add", var name, "--pipeline", var file, "--origin", var origin,
            "--project", var project, "--device", var device]) return await Fail("ProfileAddArgumentsInvalid");
        if (!HeadlessRunner.Id(name)) return await Fail("ProfileNameInvalid");
        if (!CloudCredentialCommand.TryTarget(origin, project, out var target)) return await Fail("ProfileOriginOrProjectInvalid");
        if (!Regex.IsMatch(device, @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z")) return await Fail("ProfileDeviceInvalid");
        if (!OperatingSystem.IsWindows()) return await Fail("CloudCredentialStoreUnavailable");

        var problem = "ProfilePipelineInvalid";
        try
        {
            var (profile, digest) = await PipelineCommand.ReadAsync(file, ct);
            if (profile.Source is not { } source || profile.Ios is not null ||
                profile.Product?.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) != true ||
                !GitSourceCommand.ValidSource(source.Repository, source.TrustedRef, source.Sha, source.Root) ||
                !Directory.Exists(source.Root)) return await Fail("ProfileBuildSourceInvalid");
            problem = "ProfileBuildSourceInvalid";
            await GitSourceCommand.ValidateCheckoutRootAsync(source.Root, source.TrustedRef, ct);
            problem = "ProfileBuildConfigInvalid";
            var (build, provider, _) = await BuildCommand.ReadAsync(profile.BuildConfig!, source.Root, false, ct);
            if (provider is CustomBuildProvider)
            {
                if (provider.Arguments(build, source.Root).Any(arg => arg.Contains('\0'))) return await Fail(problem);
            }
            else if (string.IsNullOrWhiteSpace(build.Preset) || build.Preset.Contains('\0') || build.Arguments is not null)
                return await Fail(problem);

            problem = "ProfileRunArgumentsInvalid";
            var command = profile.Run[0];
            var options = command == "replay-run" ? ReplayRunCommand.Parse(profile.Run)
                : ObservationRunCommand.Parse(profile.Run, command != "observe-run", command == "fixed-click-run");
            foreach (var key in new[] { "--allow-root", "--output-root", "--scenario", "--environment", "--plan", "--managed-root" })
                if (options.TryGetValue(key, out var paths) && paths.Any(path => !Path.IsPathFullyQualified(path)))
                    return await Fail("ProfileAbsolutePathRequired " + key);
            foreach (var binding in options.GetValueOrDefault("--child-env") ?? [])
            {
                int separator = binding.IndexOf('=');
                if (separator < 1 || !Path.IsPathFullyQualified(binding[(separator + 1)..]))
                    return await Fail("ProfileAbsolutePathRequired --child-env");
            }
            string One(string key) => options[key].Single();
            var roots = options["--allow-root"];
            _ = StaticPathAuthority.Directory(One("--output-root"), roots, problem);
            var validator = StaticPathAuthority.Validator(roots);
            problem = "ProfileEnvironmentInvalid";
            var env = await validator.ValidateFileAsync(StaticPathAuthority.File(One("--environment"), roots, problem), ct);
            if (!env.IsValid || env.Document is not EnvironmentDocument environment) return await Fail(problem);
            problem = "ProfileExecutableHashInvalid";
            RuntimeRunTarget.ValidateHash(One("--executable-sha256"), environment);
            problem = "ProfileEnvironmentInvalid";
            _ = RuntimeRunTarget.WindowsChildEnvironment(options, roots, new Uri(environment.Connection.Endpoint), environment.Profile == "Player");
            problem = "ProfileScenarioInvalid";
            bool replay = command == "replay-run";
            var report = await validator.ValidateFileAsync(StaticPathAuthority.File(One(replay ? "--plan" : "--scenario"), roots, problem), ct);
            if (!report.IsValid) return await Fail(problem);
            var scenario = report.Document is ReplayPlanDocument plan && replay
                ? report.Files.Values.Single(f => f.Sha256 == plan.Scenario.Sha256).CopyJson().Deserialize<ScenarioDocument>(JsonSerializerOptions.Web)
                : report.Document as ScenarioDocument;
            if (scenario is null) return await Fail(problem);
            if (replay)
            {
                problem = "ProfileReplayPlanInvalid";
                var managed = StaticPathAuthority.Directory(One("--managed-root"), roots, problem);
                if (report.Document is not ReplayPlanDocument replayPlan || replayPlan.Timing != "conditionSynchronized"
                    || replayPlan.Completion != "afterPlan" || replayPlan.Initial is not null || replayPlan.Checkpoints.Length != 0)
                    return await Fail(problem);
                ObservationRunCommand.ValidateLane(scenario, environment, true);
                await ReplayRunCommand.CheckAdoptionAsync(managed, StaticPathAuthority.File(One("--plan"), roots, problem),
                    RuntimeRunTarget.CreateRedactor(null), options.ContainsKey("--allow-candidate"), ct);
            }
            else ObservationRunCommand.ValidateRunInputs(scenario, environment, options, command != "observe-run",
                command == "scripted-explore-run", command == "fixed-click-run");

            origin = new Uri(origin).GetLeftPart(UriPartial.Authority);
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Gua.Playtest", "profiles", target.Split('/')[^1]);
            var policy = new CloudDeliveryPolicy(true, origin, project, "pending", Path.Combine(directory, "outbox"),
                device, "Windows", "manual", environment.BuildId, scenario.ScenarioId, scenario.DefinitionVersion);
            if (!policy.Valid()) return await Fail("ProfilePublicationIdentifiersInvalid");
            problem = "ProfileCloudRegistrationInvalid";
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 8192 };
            using (await CloudRegistration.LockAsync(target, ct))
            {
                var grant = await CloudRegistration.ExchangeAsync(client, new Uri(origin + "/api/v1/projects/" + project + "/runner/"),
                    "jobs:work", () => CloudCredentialCommand.ReadToken(target), ct);
                policy = policy with { RunnerId = grant.Runner };
            }
            if (!policy.Valid()) return await Fail(problem);

            problem = "ProfileStorageInvalid";
            var registry = Path.Combine(directory, "profiles.json");
            var state = Path.Combine(directory, "state");
            using (await CloudRegistration.LockAsync(target, ct, ".profiles"))
            {
                Directory.CreateDirectory(directory);
                var profiles = File.Exists(registry) ? await HeadlessRunner.ReadProfilesAsync(registry, ct) : new();
                var bytes = JsonSerializer.SerializeToUtf8Bytes(policy, CloudDeliveryPolicy.Json);
                var policyFile = Path.Combine(directory, Convert.ToHexStringLower(SHA256.HashData(bytes)) + ".json");
                string[] argv = ["pipeline", "--config", Path.GetFullPath(file), "--profile-policy", policyFile, "--pipeline-sha256", digest, "--upload"];
                if (github) argv = [.. argv, "--github-source"];
                bool exists = profiles.TryGetValue(name, out var previous);
                if (exists && !argv.SequenceEqual(previous!)) return await Fail("ProfileNameConflict");
                if (!exists && profiles.Count >= HeadlessRunner.MaxAdvertisedProfiles) return await Fail("ProfileRegistryFull");
                profiles[name] = argv;
                var index = JsonSerializer.SerializeToUtf8Bytes(profiles);
                if (index.Length > CliApplication.MaxDocumentBytes) return await Fail("ProfileRegistryFull");
                if (File.Exists(policyFile))
                {
                    if (await CloudDeliveryPolicy.LoadAsync(policyFile, ct) != policy) return await Fail(problem);
                }
                else await PublishAsync(policyFile, bytes, false, ct);
                if (!exists) await PublishAsync(registry, index, true, ct);
            }
            string[] headless = ["headless", "--connect", "--origin", origin, "--project", project, "--profiles", registry, "--state", state];
            var start = "gua-playtest " + string.Join(" ", headless.Select(arg => "'" + arg.Replace("'", "''") + "'"));
            if (json) return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "ProfileReady", 0,
                new { origin, project, name, headless, command = start });
            await output.WriteLineAsync($"{origin} / {project} / {name}");
            await output.WriteLineAsync(start);
            return 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { return await CommandOutput.WriteAsync(output, diagnostics, json, "Interrupted", "ProfileAddInterrupted", 4); }
        catch (HttpRequestException e) when (e.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
        { return await Fail("ProfileCloudConnectionFailed"); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
            HttpRequestException or ArgumentException or FormatException or InvalidOperationException or KeyNotFoundException or System.ComponentModel.Win32Exception or NotSupportedException or OperationCanceledException)
        { return await Fail(problem); }
    }

    private static async Task PublishAsync(string path, byte[] bytes, bool replace, CancellationToken ct)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllBytesAsync(temporary, bytes, ct);
            File.Move(temporary, path, replace);
        }
        finally { File.Delete(temporary); }
    }
}
