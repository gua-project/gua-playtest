using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gua.Playtest.Cli;

internal sealed record BuildConfig(string Provider, string Executable, string ProjectDirectory,
    string StateDirectory, int TimeoutSeconds, string[]? Arguments = null, string? Preset = null);

internal interface IBuildProvider
{
    string[] Arguments(BuildConfig config, string outputDirectory);
    bool HasOutput(string outputDirectory);
}

internal sealed class CustomBuildProvider : IBuildProvider
{
    public string[] Arguments(BuildConfig config, string outputDirectory)
        => config.Preset is null && config.Arguments is { } args && args.All(a => a is not null)
            ? args : throw new InvalidDataException();

    // The approved command owns its success criteria.
    public bool HasOutput(string outputDirectory) => true;
}

internal sealed class GodotWindowsBuildProvider : IBuildProvider
{
    public string[] Arguments(BuildConfig config, string outputDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(config.Preset) || config.Arguments != null
            || !File.Exists(Path.Combine(config.ProjectDirectory, "project.godot")))
            throw new InvalidDataException();
        return ["--headless", "--path", config.ProjectDirectory, "--export-release", config.Preset,
            Path.Combine(outputDirectory, "game.exe")];
    }

    public bool HasOutput(string outputDirectory) => new FileInfo(Path.Combine(outputDirectory, "game.exe")) is { Exists: true, Length: > 0 };
}

internal static class BuildCommand
{
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<(BuildConfig Config, IBuildProvider Provider, byte[] Bytes)> ReadAsync(
        string file, string? preparedProject, bool requireProject, CancellationToken ct)
    {
        using var input = File.OpenRead(file);
        if (input.Length > CliApplication.MaxDocumentBytes) throw new ArgumentException();
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, ct);
        using var configStream = new MemoryStream(bytes, writable: false);
        var config = JsonSerializer.Deserialize<BuildConfig>(configStream, Json);
        if (config is not null && preparedProject is not null) config = config with { ProjectDirectory = preparedProject };
        if (config is null || !Path.IsPathFullyQualified(config.ProjectDirectory ?? "")
            || !Path.IsPathFullyQualified(config.StateDirectory ?? "") || !Path.IsPathFullyQualified(config.Executable ?? "")
            || !File.Exists(config.Executable) || (requireProject && !Directory.Exists(config.ProjectDirectory))
            || !Directory.Exists(config.StateDirectory) || config.TimeoutSeconds is < 1 or > 86400)
            throw new ArgumentException();

        IBuildProvider provider = config.Provider switch
        {
            "custom" => new CustomBuildProvider(),
            "godot-windows" => new GodotWindowsBuildProvider(),
            _ => throw new InvalidDataException()
        };
        return (config, provider, bytes);
    }

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken ct,
        string? preparedProject = null, Action<string>? built = null)
    {
        string? attempt = null;
        Task<int> Result(int exit, string code, int? processExit = null) => CommandOutput.WriteAsync(output, diagnostics,
            json, exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit, new { attempt, processExit });
        if (args is not ["build", "--config", var file] || !Path.IsPathFullyQualified(file))
            return await Result(2, "InvalidBuildArguments");
        try
        {
            BuildConfig config; IBuildProvider provider; byte[] bytes;
            try { (config, provider, bytes) = await ReadAsync(file, preparedProject, true, ct); }
            catch (ArgumentException) { return await Result(2, "InvalidBuildConfig"); }
            var id = Guid.NewGuid().ToString("N");
            var run = Path.Combine(config.StateDirectory, id);
            var products = Path.Combine(run, "output");
            var argv = provider.Arguments(config, products);
            if (argv.Any(arg => arg.Contains('\0'))) return await Result(2, "InvalidBuildConfig");
            using var owner = new FileStream(Path.Combine(config.StateDirectory, "build.lock"), FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None);
            ct.ThrowIfCancellationRequested();
            Directory.CreateDirectory(products);
            attempt = id;
            var cache = Directory.CreateDirectory(Path.Combine(config.StateDirectory, "cache", Convert.ToHexString(SHA256.HashData(bytes))));
            var start = new ProcessStartInfo(config.Executable)
            {
                WorkingDirectory = config.ProjectDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var arg in argv) start.ArgumentList.Add(arg);
            start.Environment["GUA_BUILD_CACHE"] = cache.FullName;
            start.Environment["GUA_BUILD_OUTPUT"] = products;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(config.TimeoutSeconds));
            try
            {
                var exit = await RunAsync(start, run, deadline.Token);
                deadline.Token.ThrowIfCancellationRequested();
                if (exit != 0 || !provider.HasOutput(products)) return await Result(2, "BuildFailed", exit);
                built?.Invoke(products);
                return await Result(0, "BuildSucceeded", exit);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { return await Result(2, "BuildTimedOut"); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return await Result(4, "BuildInterrupted"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException
            or ArgumentException or NotSupportedException or Win32Exception)
        { return await Result(2, "BuildUnavailable"); }
    }

    static async Task<int> RunAsync(ProcessStartInfo start, string run, CancellationToken ct)
    {
        using var stdout = File.Open(Path.Combine(run, "stdout.log"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var stderr = File.Open(Path.Combine(run, "stderr.log"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        process.StandardInput.Close();
        var drain = Task.WhenAll(LogAsync(process.StandardOutput.BaseStream, stdout, ct),
            LogAsync(process.StandardError.BaseStream, stderr, ct));
        try
        {
            await Task.WhenAll(process.WaitForExitAsync(ct), drain).WaitAsync(ct);
            return process.ExitCode;
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
            // Closing our read handles also releases pipes held by a surviving external writer.
            process.StandardOutput.Close();
            process.StandardError.Close();
            try { await drain; }
            catch (Exception e) when (ct.IsCancellationRequested && e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
    }

    static async Task LogAsync(Stream source, Stream destination, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int remaining = 1024 * 1024;
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) != 0)
        {
            var keep = Math.Min(count, remaining);
            if (keep == 0) continue;
            await destination.WriteAsync(buffer.AsMemory(0, keep), ct);
            remaining -= keep;
        }
    }
}
