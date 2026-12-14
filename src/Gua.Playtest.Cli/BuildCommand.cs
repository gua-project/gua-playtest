using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Execution;
using Gua.Execution.Custom;
using Gua.Execution.Godot;

namespace Gua.Playtest.Cli;

internal sealed record BuildConfig(string Provider, string Executable, string ProjectDirectory,
    string StateDirectory, int TimeoutSeconds, string[]? Arguments = null, string? Preset = null, string? EntryPoint = null);

internal static class BuildCommand
{
    private sealed record Request(string ConfigFile, string ConfigHash, string Attempt,
        string? Product, PipelineCommand.Source? Source);
    private sealed record Response(Product? Product, int? ProcessExit);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static bool Relative(string value) => !string.IsNullOrWhiteSpace(value) && !Path.IsPathRooted(value)
        && !value.Contains('\0') && (OperatingSystem.IsWindows() || !value.Contains('\\')) && value.Split('/', '\\').All(part => part is not ("" or "." or ".."));

    private static string Native(string path) => path.Replace('/', Path.DirectorySeparatorChar);

    private static bool Inside(string project, string candidate)
    {
        var relative = Path.GetRelativePath(project, candidate);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    internal static async Task<(BuildConfig Config, string Hash)> ReadAsync(
        string file, string? product, bool local, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(file)) throw new ArgumentException();
        using var input = File.OpenRead(file);
        if (input.Length > CliApplication.MaxDocumentBytes) throw new ArgumentException();
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, ct);
        using var configStream = new MemoryStream(bytes, writable: false);
        var config = JsonSerializer.Deserialize<BuildConfig>(configStream, Json);
        if (config is not { ProjectDirectory: not null, StateDirectory: not null, Executable: not null }
            || !Path.IsPathFullyQualified(config.ProjectDirectory)
            || !Path.IsPathFullyQualified(config.StateDirectory) || !Path.IsPathFullyQualified(config.Executable)
            || !File.Exists(config.Executable) || (local && !Directory.Exists(config.ProjectDirectory))
            || !Directory.Exists(config.StateDirectory) || config.TimeoutSeconds is < 1 or > 86400)
            throw new ArgumentException();

        // The QA registry is materialized in the attempt directory. Check the
        // original command definition before that translation hides its location.
        if (local && (Inside(config.ProjectDirectory, file)
            || Inside(config.ProjectDirectory, config.StateDirectory)
            || Inside(config.ProjectDirectory, config.Executable))) throw new ArgumentException();
        if (product != null) product = Native(product);
        var entry = Native(config.EntryPoint ?? product ?? "game.exe");
        if (!Relative(entry) || product != null && (!Relative(product) ||
            (product.EndsWith(".app", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(entry) != product : entry != product))) throw new ArgumentException();
        switch (config.Provider)
        {
            case "custom" when config.Preset == null && config.Arguments != null
                && config.Arguments.All(arg => arg != null && !arg.Contains('\0')):
                break;
            case "godot-windows" when OperatingSystem.IsWindows() && entry == "game.exe" && config.Arguments == null
                && !string.IsNullOrWhiteSpace(config.Preset) && !config.Preset.Contains('\0'):
                break;
            default: throw new ArgumentException();
        }
        return (config with { EntryPoint = entry }, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken ct,
        PipelineCommand.Source? source = null, string? product = null, Action<VerifiedProduct>? built = null)
    {
        string? attempt = null;
        Task<int> Result(int exit, string code, int? processExit = null) => CommandOutput.WriteAsync(output, diagnostics,
            json, exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit, new { attempt, processExit });
        if (args is not ["build", "--config", var file] || !Path.IsPathFullyQualified(file))
            return await Result(2, "InvalidBuildArguments");
        try
        {
            BuildConfig config; string hash;
            try { (config, hash) = await ReadAsync(file, product, source == null, ct); }
            catch (ArgumentException) { return await Result(2, "InvalidBuildConfig"); }
            using var owner = new FileStream(Path.Combine(config.StateDirectory, "build.lock"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);
            ct.ThrowIfCancellationRequested();
            attempt = Guid.NewGuid().ToString("N");
            var run = Directory.CreateDirectory(Path.Combine(config.StateDirectory, attempt)).FullName;
            var start = QaToolHost.Create("--qa-build-host");
            start.Environment["GUA_BUILD_CACHE"] = Directory.CreateDirectory(Path.Combine(config.StateDirectory, "cache", hash)).FullName;
            if (source != null) GitSourceCommand.ConfigureGit(start, run);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
            try
            {
                using var stdout = File.Open(Path.Combine(run, "stdout.log"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                using var stderr = File.Open(Path.Combine(run, "stderr.log"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                var exit = await QaToolHost.RunAsync(start, new Request(file, hash, attempt, product, source), stdout, stderr, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (exit != 0) return await Result(2, "BuildFailed");
                using var input = File.OpenRead(Path.Combine(run, "product.json"));
                if (input.Length > 16384) throw new InvalidDataException();
                var response = await JsonSerializer.DeserializeAsync<Response>(input, Json, deadline.Token) ?? throw new InvalidDataException();
                if (response.Product is not { } published) return await Result(2, "BuildFailed", response.ProcessExit);
                if (published.CommitSha != source?.Sha || published.ProductPath != "output" ||
                    published.EntryPoint != Path.Combine("output", config.EntryPoint!)) throw new InvalidDataException();
                var verified = await published.VerifyAsync(run, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                built?.Invoke(verified);
                return await Result(0, "BuildSucceeded", 0);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return await Result(2, "BuildTimedOut"); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return await Result(4, "BuildInterrupted"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or NotSupportedException or Win32Exception)
        { return await Result(2, "BuildUnavailable"); }
    }

    internal static async Task<int> RunProviderAsync(CancellationToken token)
    {
        try
        {
            var request = await JsonSerializer.DeserializeAsync<Request>(Console.OpenStandardInput(), cancellationToken: token);
            if (request is null || !Guid.TryParseExact(request.Attempt, "N", out _)) return 2;
            var (config, hash) = await ReadAsync(request.ConfigFile, request.Product, request.Source == null, token);
            if (hash != request.ConfigHash) return 2;
            var run = Path.Combine(config.StateDirectory, request.Attempt);
            var provider = Provider(config, run);
            Response response;
            try
            {
                // Local projects carry no Git provenance. QA 1.0 providers accept a missing commit
                // for local publication; never substitute a made-up SHA or the repository HEAD.
                var output = request.Source is { } source
                    ? await GitSourceCommand.BuildAsync(source, provider, token)
                    : await provider.BuildAsync(config.ProjectDirectory, null!, token);
                var verified = await output.VerifyAsync(run, token);
                var relative = Path.GetRelativePath(verified.Path, verified.EntryPoint);
                if (relative != config.EntryPoint || verified.CommitSha != request.Source?.Sha) return 2;
                Directory.Move(verified.Path, Path.Combine(run, "output"));
                response = new(new Product("output", Path.Combine("output", relative), verified.Sha256, verified.CommitSha), 0);
            }
            catch (IOException e)
            {
                // The pinned provider reports non-zero tool exits as an IOException. Never publish text from it.
                var match = Regex.Match(e.Message, @" exited with (-?[0-9]+)\.\z");
                response = new(null, match.Success && int.TryParse(match.Groups[1].Value, out var code) ? code : null);
            }
            await using var receipt = File.Open(Path.Combine(run, "product.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await JsonSerializer.SerializeAsync(receipt, response, Json, token);
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or NotSupportedException or Win32Exception or OperationCanceledException or InvalidOperationException)
        { return 2; }
    }

    private static IBuildProvider Provider(BuildConfig config, string run)
    {
        if (config.Provider == "godot-windows") return new GodotWindowsBuildProvider(config.Executable, config.Preset!, run);
        // Translate the already-approved local command to QA's host registry, never to a shell string.
        var registry = Path.Combine(run, "commands.json");
        using (var stream = File.Open(registry, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            JsonSerializer.Serialize(stream, new { build = new { config.Executable, config.Arguments, config.EntryPoint } }, Json);
        try { return new LocalCommandRegistry(registry, run).Select("build"); }
        finally { File.Delete(registry); }
    }
}
