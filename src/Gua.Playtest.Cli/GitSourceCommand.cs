using System.ComponentModel;
using System.Diagnostics;
using Gua.Execution;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Gua.Playtest.Cli;

internal static class GitSourceCommand
{
    static bool Repository(string url) => Regex.IsMatch(url,
        @"\Ahttps://github\.com/[A-Za-z0-9-]+/(?!\.{1,2}(?:\.git)?\z|\.git\z)[A-Za-z0-9_.-]+\z");

    internal static bool ValidSource(string url, string reference, string sha, string root) =>
        Repository(url) && Path.IsPathFullyQualified(root)
        && (reference.StartsWith("refs/heads/", StringComparison.Ordinal) || reference.StartsWith("refs/tags/", StringComparison.Ordinal))
        && Regex.IsMatch(sha, @"\A[0-9a-fA-F]{40}\z");

    // QA 1.0 GitBuild accepts dots within the repository name, but not as
    // the first character. A named source-prepare checkout uses its own Git path.
    internal static bool ValidBuildSource(PipelineCommand.Source source) =>
        ValidSource(source.Repository, source.TrustedRef, source.Sha, source.Root)
        && source.Repository[source.Repository.LastIndexOf('/') + 1] != '.';

    static string CloneUrl(string url) => url.EndsWith(".git", StringComparison.Ordinal) ? url : url + ".git";

    // QA GitBuild inherits its process environment. This is set on the private tool
    // host only, so simultaneous CLI operations never see one another's Git settings.
    internal static void ConfigureGit(ProcessStartInfo start, string run)
    {
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        string[] settings = ["core.hooksPath", "protocol.allow", "protocol.https.allow", "http.followRedirects", "submodule.recurse"];
        string[] values = [Path.Combine(run, "unused-hooks"), "never", "always", "false", "false"];
        start.Environment["GIT_CONFIG_COUNT"] = settings.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < settings.Length; i++)
        {
            start.Environment["GIT_CONFIG_KEY_" + i] = settings[i];
            start.Environment["GIT_CONFIG_VALUE_" + i] = values[i];
        }
    }

    // Keep the named source-prepare cache separate from QA's short-lived pipeline checkout.
    internal static async Task<Product> BuildAsync(PipelineCommand.Source source, IBuildProvider provider, CancellationToken token)
    {
        if (!ValidBuildSource(source)) throw new InvalidDataException();
        await ValidateCheckoutRootAsync(source.Root, source.TrustedRef, token);
        var url = CloneUrl(source.Repository);
        return await new GitBuild(url, source.TrustedRef, source.Sha, source.Root,
            new CheckedCheckout(url, provider)).AcquireAsync(token);
    }

    private sealed class CheckedCheckout(string url, IBuildProvider provider) : IBuildProvider
    {
        public async Task<Product> BuildAsync(string sourceDirectory, string commitSha, CancellationToken token)
        {
            await Git(sourceDirectory, token, "remote", "add", "origin", url);
            await CheckTreePaths(sourceDirectory, commitSha, token);
            await PopulateAsync(sourceDirectory, url, token);
            return await provider.BuildAsync(sourceDirectory, commitSha, token);
        }
    }

    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken ct)
    {
        Task<int> Result(int exit, string code) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);
        if (args is not ["source-prepare", "--repository", var url, "--trusted-ref", var reference,
                "--sha", var sha, "--root", var root, "--checkout", var name]
            || !ValidSource(url, reference, sha, root)
            || !Regex.IsMatch(name, @"\A[A-Za-z0-9_-]{1,80}\z"))
            return await Result(2, "InvalidSourceArguments");
        try
        {
            await PrepareAsync(CloneUrl(url), reference, sha.ToLowerInvariant(), root, name, ct);
            return await Result(0, "SourcePrepared");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return await Result(4, "SourceInterrupted"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or Win32Exception or ArgumentException or NotSupportedException)
        { return await Result(2, "SourceUnavailable"); }
    }

    internal static async Task PrepareAsync(string url, string reference, string sha, string root, string name, CancellationToken ct)
    {
        await ValidateCheckoutRootAsync(root, reference, ct);
        var destination = Path.Combine(root, "checkout-" + name);
        if (Path.Exists(destination)) throw new InvalidDataException();

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
        using var owner = new FileStream(Path.Combine(root, "cache-" + key + ".lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var cache = Path.Combine(root, "cache-" + key);
        if (!Directory.Exists(cache))
        {
            var fresh = Directory.CreateDirectory(Path.Combine(root, "init-" + Guid.NewGuid().ToString("N"))).FullName;
            await Git(fresh, ct, "init", "--bare", "--template=");
            Directory.Move(fresh, cache);
        }
        if (File.GetAttributes(cache).HasFlag(FileAttributes.ReparsePoint)
            || (await Git(cache, ct, "rev-parse", "--is-bare-repository")).TrimEnd() != "true")
            throw new InvalidDataException();
        const string trusted = "refs/playtest/trusted";
        await Git(cache, ct, "fetch", "--no-tags", "--no-recurse-submodules", url, "+" + reference + ":" + trusted);
        if ((await Git(cache, ct, "cat-file", "-t", sha)).TrimEnd() != "commit") throw new InvalidDataException();
        await Git(cache, ct, "merge-base", "--is-ancestor", sha, trusted + "^{commit}");

        var stage = Directory.CreateDirectory(Path.Combine(root, "pending-" + Guid.NewGuid().ToString("N"))).FullName;
        await Git(stage, ct, "init", "--template=");
        await Git(stage, ct, "remote", "add", "origin", url);
        await Git(stage, ct, "fetch", "--no-tags", "--no-recurse-submodules", cache, trusted);
        await CheckTreePaths(stage, sha, ct);
        await Git(stage, ct, "checkout", "--detach", sha);
        if ((await Git(stage, ct, "rev-parse", "HEAD")).TrimEnd() != sha) throw new InvalidDataException();
        await PopulateAsync(stage, url, ct);
        ct.ThrowIfCancellationRequested();
        Directory.Move(stage, destination);
    }

    internal static async Task ValidateCheckoutRootAsync(string root, string reference, CancellationToken ct)
    {
        // Use an existing, private scratch root outside any ordinary or linked checkout.
        var directory = new DirectoryInfo(root);
        if (!directory.Exists) throw new InvalidDataException();
        for (var parent = directory; parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || Path.Exists(Path.Combine(parent.FullName, ".git"))
                || (File.Exists(Path.Combine(parent.FullName, "HEAD")) && Directory.Exists(Path.Combine(parent.FullName, "objects"))))
                throw new InvalidDataException();
        await Git(root, ct, "check-ref-format", reference);
    }

    static async Task PopulateAsync(string stage, string url, CancellationToken ct)
    {
        await PullLfs(stage, url, ct);
        var initial = await Git(stage, ct, "submodule", "status");
        if (initial.Length == 0) return;
        await Git(stage, ct, "submodule", "init");
        var settings = await Git(stage, ct, "config", "--local", "-z", "--get-regexp", @"^submodule\..*\.url$");
        foreach (var setting in settings.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = setting.Split('\n', 2);
            if (parts.Length != 2 || !Regex.IsMatch(parts[0], @"\Asubmodule\.[\p{L}\p{M}\p{N} _./+-]+\.url\z")
                || !Repository(parts[1])) throw new InvalidDataException();
            var pathKey = parts[0][..^3] + "path";
            var path = (await Git(stage, ct, "config", "-f", ".gitmodules", "--get", pathKey)).TrimEnd('\r', '\n');
            if (!Regex.IsMatch(path, @"\A[\p{L}\p{N}_-][\p{L}\p{M}\p{N} _./+-]*\z")
                || path.Split('/').Any(p => p is "" or "." or "..")) throw new InvalidDataException();
            await Git(stage, ct, "submodule", "update", "--checkout", "--", path);
            var module = Path.Combine(stage, path);
            await CheckTreePaths(module, "HEAD", ct);
            if (File.Exists(Path.Combine(module, ".gitmodules"))) throw new InvalidDataException();
            await PullLfs(module, CloneUrl(parts[1]), ct);
        }
        var status = await Git(stage, ct, "submodule", "status", "--recursive");
        if (status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(line => !line.StartsWith(' ')))
            throw new InvalidDataException();
    }

    static async Task CheckTreePaths(string directory, string revision, CancellationToken ct)
    {
        // Include directory entries: A/one and a/two would otherwise silently merge.
        var tree = await Git(directory, ct, "ls-tree", "-r", "-t", "--name-only", "-z", revision);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (path.Contains('\uFFFD') || !paths.Add(path.Normalize()))
                throw new InvalidDataException();
    }

    static async Task PullLfs(string directory, string url, CancellationToken ct)
    {
        if (File.Exists(Path.Combine(directory, ".lfsconfig"))) throw new InvalidDataException();
        var files = await Git(directory, ct, "lfs", "ls-files", "--name-only");
        if (files.Length == 0) return;
        await Git(directory, ct, "-c", "lfs.url=" + url + "/info/lfs", "lfs", "pull", "--include=", "--exclude=", "origin");
        var hydrated = await Git(directory, ct, "lfs", "ls-files", "--long");
        if (hydrated.Split('\n', StringSplitOptions.RemoveEmptyEntries).Any(line => line.Length < 67 || line[65] != '*'))
            throw new InvalidDataException();
    }

    static async Task<string> Git(string directory, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        foreach (var arg in new[] { "-c", "core.hooksPath=" + Path.Combine(directory, "unused-hooks-" + Guid.NewGuid().ToString("N")),
            "-c", "protocol.allow=never", "-c", "protocol.https.allow=always", "-c", "protocol.file.allow=user",
            "-c", "http.followRedirects=false", "-c", "submodule.recurse=false" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var git = Process.Start(start) ?? throw new IOException();
        git.StandardInput.Close();
        var output = ReadOutput(git.StandardOutput);
        var diagnostics = git.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var drained = Task.WhenAll(output, diagnostics);
        try { await Task.WhenAll(git.WaitForExitAsync(ct), drained.WaitAsync(ct)); }
        catch (OperationCanceledException)
        {
            try { git.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (git.HasExited) { }
            await git.WaitForExitAsync();
            await Task.WhenAll(output, diagnostics);
            throw;
        }
        if (git.ExitCode != 0) throw new InvalidDataException();
        return await output;
    }

    static async Task<string> ReadOutput(StreamReader reader)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        bool oversized = false;
        int count;
        while ((count = await reader.ReadAsync(buffer)) > 0)
        {
            if (result.Length + count > CliApplication.MaxDocumentBytes) oversized = true;
            if (!oversized) result.Append(buffer, 0, count);
        }
        if (oversized) throw new InvalidDataException();
        return result.ToString();
    }
}
