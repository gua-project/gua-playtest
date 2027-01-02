using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal sealed record PipelineIosTarget(Guid Device, string App, string Bundle, Gua.Execution.VerifiedProduct Product);

internal static class PipelineCommand
{
    internal sealed record Source(string Repository, string TrustedRef, string Sha, string Root);
    internal sealed record Ios(Guid Device, string Bundle);
    internal sealed record Profile(string Mode, string[] Run, string? BuildConfig = null, string? Product = null,
        Source? Source = null, Ios? Ios = null, string? UploadProvider = null, string? CloudPolicy = null);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true
    };

    internal static async Task<(Profile Profile, string Digest)> ReadAsync(string file, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(file)) throw new InvalidDataException();
        using var input = File.OpenRead(file);
        if (input.Length > CliApplication.MaxDocumentBytes) throw new InvalidDataException();
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token);
        using var stream = new MemoryStream(bytes, writable: false);
        var profile = JsonSerializer.Deserialize<Profile>(stream, Json);
        if (profile is null || !Valid(profile)) throw new InvalidDataException();
        return (profile, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)));
    }

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token, HeadlessRunner.Attempt? attempt = null)
    {
        var stage = "Profile";
        Task<int> Invalid() => CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "Pipeline" + stage + "Invalid", 2);
        try
        {
            string? overlay = null, expected = null;
            if (args is ["pipeline", "--config", var sourceFile, "--profile-policy", var policy, "--pipeline-sha256", var digest, "--upload"])
            {
                overlay = policy;
                expected = digest;
                args = ["pipeline", "--config", sourceFile, "--upload"];
            }
            bool upload = args is ["pipeline", "--config", _, "--upload"];
            if (upload) args = args[..^1];
            if (args is not ["pipeline", "--config", var file] || !Path.IsPathFullyQualified(file)) return await Invalid();
            var (profile, actual) = await ReadAsync(file, token);
            if (overlay is not null)
            {
                if (expected != actual) return await Invalid();
                profile = profile with { CloudPolicy = overlay, UploadProvider = null };
            }
            if (upload && (!Path.IsPathFullyQualified(profile.CloudPolicy ?? profile.UploadProvider ?? "")
                || profile.CloudPolicy is not null && profile.UploadProvider is not null)) return await Invalid();
            var cloud = upload && profile.CloudPolicy is not null ? await CloudDeliveryPolicy.LoadAsync(profile.CloudPolicy, token) : null;
            if (cloud?.Enabled == true && !OperatingSystem.IsWindows())
                return await CommandOutput.WriteAsync(output, diagnostics, json, "Invalid", "CloudCredentialStoreUnavailable", 2);
            if (attempt is not null && cloud?.Enabled == true && (!attempt.Matches(cloud) || profile.Source is null))
                return await Invalid();
            if (attempt?.Source is { } assigned)
            {
                if (overlay is null || cloud?.Enabled != true || profile.Source is not { } local
                    || !Matches(local, assigned)) return await Invalid();
                profile = profile with { Source = local with { Sha = assigned.CommitSha } };
            }
            string? productBuildId = null;
            RunStartIdentity? start = null;
            Func<RunStartIdentity, CancellationToken, bool>? admit = cloud?.Enabled == true ? (identity, _) => { start = identity; return true; } : null;
            token.ThrowIfCancellationRequested();

            if (profile.Source is { } source && !GitSourceCommand.ValidBuildSource(source))
            {
                stage = "Source";
                return await StageResult(2);
            }

            var run = profile.Run.ToList();
            PipelineIosTarget? ios = null;
            if (profile.BuildConfig is { } config)
            {
                stage = "Build";
                Gua.Execution.VerifiedProduct? products = null;
                var exit = await BuildCommand.ExecuteAsync(["build", "--config", config], TextWriter.Null,
                    diagnostics, json, token, profile.Source, profile.Product, product => products = product);
                if (exit != 0) return await StageResult(exit);
                token.ThrowIfCancellationRequested();

                stage = "Product";
                var root = products?.Path ?? throw new InvalidDataException();
                var relative = profile.Product!.Replace('/', Path.DirectorySeparatorChar);
                if (profile.Ios is { } device)
                {
                    var app = ArtifactPathAuthority.AuthorizeDirectory(Path.Combine(root, relative), [root], "InvalidBuildProduct");
                    ios = new(device.Device, app, device.Bundle, products);
                }
                else
                {
                    var executable = ArtifactPathAuthority.AuthorizeFile(Path.Combine(root, relative), [root], "InvalidBuildProduct");
                    if (executable != products.EntryPoint) throw new InvalidDataException();
                    if (profile.Mode == "build-deploy-test")
                    {
                        stage = "Deploy";
                        // Publish the complete attempt atomically, including its adjacent game data.
                        var deployed = Path.Combine(Path.GetDirectoryName(root)!, "deployed");
                        token.ThrowIfCancellationRequested();
                        Directory.Move(root, deployed);
                        executable = Path.Combine(deployed, Path.GetRelativePath(root, executable));
                        root = deployed;
                    }
                    if (attempt?.Source is not null)
                        productBuildId = await BindProductAsync(run, executable, root, token, products.Sha256);
                    run.AddRange(["--allow-root", root, "--executable", executable, "--working-directory", Path.GetDirectoryName(executable)!]);
                }
            }

            token.ThrowIfCancellationRequested();
            var argv = run.ToArray();
            // Preparation inside the Run owns deployment/launch, readiness and cleanup through terminal settlement.
            async Task<int> Play(TextWriter writer, bool asJson)
            {
                if (ios is null && admit is null && attempt is null)
                    return await CliApplication.ExecuteCoreAsync(asJson ? [.. argv, "--json"] : argv, writer, diagnostics, null, token);
                return argv[0] == "replay-run"
                    ? await ReplayRunCommand.ExecuteAsync(argv, writer, diagnostics, asJson, token, admission: admit,
                        deployment: ios, attemptRunId: attempt?.RunId)
                    : await ObservationRunCommand.ExecuteAsync(argv, writer, diagnostics, asJson, token,
                        singleClick: argv[0] == "click-run", scriptedExplore: argv[0] == "scripted-explore-run",
                        sequence: argv[0] == "fixed-click-run", admission: admit, deployment: ios, attemptRunId: attempt?.RunId);
            }
            if (!upload || cloud?.Enabled == false) return await Play(output, json);
            using var captured = new StringWriter();
            int playExit = await Play(captured, true);
            if (attempt is not null && cloud is not null)
                return await PipelineUpload.PrepareAttemptAsync(attempt, cloud, profile.CloudPolicy!, profile.Source!.Sha,
                    start, captured.ToString(), playExit, productBuildId);
            if (cloud is not null)
                return await PipelineUpload.CloudAsync(cloud, profile.CloudPolicy!, start, captured.ToString(), playExit, output, diagnostics, json, token);
            return await PipelineUpload.CompleteAsync(profile.UploadProvider!, captured.ToString(), playExit,
                output, diagnostics, json, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return await StageResult(4); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or ArgumentException or NotSupportedException or KeyNotFoundException or InvalidOperationException) { return await Invalid(); }

        Task<int> StageResult(int exit) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 4 ? "Interrupted" : "Invalid", "Pipeline" + stage + (exit == 4 ? "Interrupted" : "Failed"), exit);
    }

    internal static bool Matches(Source local, Gua.Execution.Cloud.AssignedSource assigned)
    {
        if (assigned.CommitSha is null || !GitSourceCommand.ValidBuildSource(local with { Sha = assigned.CommitSha }))
            return false;
        var repository = local.Repository["https://github.com/".Length..];
        if (repository.EndsWith(".git", StringComparison.Ordinal)) repository = repository[..^4];
        return string.Equals(repository, assigned.Repository, StringComparison.OrdinalIgnoreCase) && local.TrustedRef == assigned.Ref;
    }

    internal static async Task<string> BindProductAsync(List<string> run, string executable, string root, CancellationToken token, string? verifiedHash = null)
    {
        var options = ParseRun([.. run]);
        var roots = options["--allow-root"];
        var template = StaticPathAuthority.File(options["--environment"].Single(), roots, "InvalidEnvironmentTemplate");
        var report = await StaticPathAuthority.Validator(roots).ValidateFileAsync(template, token);
        if (!report.IsValid || report.Document is not Gua.Playtest.Core.Contracts.EnvironmentDocument environment)
            throw new InvalidDataException();
        RuntimeRunTarget.ValidateHash(options["--executable-sha256"].Single(), environment);
        using var image = File.OpenRead(executable);
        var hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(image, token));
        if (verifiedHash != null && !hash.Equals(verifiedHash, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException();
        var buildId = "sha256-" + hash;
        var copy = report.Files.Values.Single().CopyJson();
        copy["buildId"] = buildId;
        var path = Path.Combine(root, "environment-" + Guid.NewGuid().ToString("N") + ".json");
        using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(file, copy, cancellationToken: token);
        for (int i = 1; i < run.Count; i++)
        {
            var option = run[i];
            if (option == "--allow-candidate") continue;
            i++;
            if (option == "--environment") run[i] = path;
            if (option == "--executable-sha256") run[i] = hash;
        }
        return buildId;
    }

    internal static Dictionary<string, List<string>> ParseRun(string[] run)
    {
        var options = run[0] == "replay-run" ? ReplayRunCommand.Parse(run)
            : ObservationRunCommand.Parse(run, run[0] != "observe-run", run[0] == "fixed-click-run");
        // A provider may receive the Run directory. Local recording requires
        // a direct invocation and a separate review before any QA handoff.
        if (options.ContainsKey(PlayerVideoRecorder.Option)) throw new InvalidDataException();
        return options;
    }

    private static bool Valid(Profile profile)
    {
        if (profile.Run is not [("observe-run" or "click-run" or "replay-run" or "fixed-click-run" or "scripted-explore-run"), ..]
            || profile.Run.Any(a => a is null or "--json")) return false;
        // Even a test-only profile can be sourced from an external project.
        // A profile may never direct the host to supply an environment variable.
        if (profile.Run[0] == "replay-run" && profile.Run.Contains("--secret-env", StringComparer.Ordinal)) return false;
        if (profile.Mode == "test-only")
        {
            // Local test-only runs re-enter the direct CLI. Check direct-only
            // options here too, without rejecting the same words as child arguments.
            if (profile.Run.Contains(PlayerVideoRecorder.Option, StringComparer.Ordinal) ||
                profile.Run[0] == "replay-run" && profile.Run.Any(arg => EffectiveExecution.Options.Contains(arg, StringComparer.Ordinal)))
                ParseRun(profile.Run);
            return profile.Source is null && profile.BuildConfig is null && profile.Product is null && profile.Ios is null;
        }
        if (profile.Mode is not ("build-test" or "build-deploy-test") || !Path.IsPathFullyQualified(profile.BuildConfig ?? "")
            || string.IsNullOrWhiteSpace(profile.Product) || Path.IsPathRooted(profile.Product)
            || profile.Product.Split('/', '\\').Any(part => part is "" or "." or "..")) return false;
        if (profile.Source is { } source && (source.Repository is null || source.Sha is null || source.TrustedRef is null
            || !Path.IsPathFullyQualified(source.Root ?? ""))) return false;
        var options = ParseRun(profile.Run);
        if (profile.Ios is { } device)
            return OperatingSystem.IsMacOS() && profile.Mode == "build-deploy-test" && device.Device != Guid.Empty
                && !string.IsNullOrWhiteSpace(device.Bundle) && profile.Product.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                && profile.Run[0] is ("observe-run" or "click-run" or "replay-run") && options.ContainsKey("--network-profile");
        return OperatingSystem.IsWindows() && !options.ContainsKey("--network-profile")
            && !options.ContainsKey("--executable") && !options.ContainsKey("--working-directory");
    }
}
