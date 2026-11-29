using System.Diagnostics;
using Gua.Playtest.Cli;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

public sealed class GitSourceTests : IDisposable
{
    readonly string root = OperatingSystem.IsMacOS()
        ? Directory.CreateDirectory(Path.Combine("/private/tmp", "gua-source-" + Guid.NewGuid().ToString("N"))).FullName
        : Directory.CreateTempSubdirectory().FullName;
    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }

    static string Git(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true };
        foreach (var arg in new[] { "-c", "user.name=fixture", "-c", "user.email=test@example.invalid",
            "-c", "commit.gpgSign=false" }.Concat(args)) start.ArgumentList.Add(arg);
        using var git = Process.Start(start)!;
        var result = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);
        return result.TrimEnd();
    }

    [Fact]
    public async Task FetchesOnlyReachableCommitAndNeverReusesWorkingCopy()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "developer")).FullName;
        var scratch = Directory.CreateDirectory(Path.Combine(root, "runner")).FullName;
        Git(source, "init", "--template=", "-b", "main");
        var file = Path.Combine(source, "content");
        File.WriteAllText(file, "one");
        Git(source, "add", ".");
        Git(source, "commit", "-m", "one");
        var first = Git(source, "rev-parse", "HEAD");
        File.WriteAllText(file, "two");
        Git(source, "commit", "-am", "two");
        var second = Git(source, "rev-parse", "HEAD");
        Git(source, "branch", "release+stable", first);
        File.WriteAllText(file, "uncommitted");

        Task Prepare(string reference, string sha, string name) =>
            GitSourceCommand.PrepareAsync(source, "refs/heads/" + reference, sha, scratch, name, default);
        await Prepare("release+stable", first, "one");
        var copy = Path.Combine(scratch, "checkout-one");
        Assert.Equal(first, Git(copy, "rev-parse", "HEAD"));
        Assert.Equal("HEAD", Git(copy, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.Equal("one", File.ReadAllText(Path.Combine(copy, "content")));
        File.WriteAllText(Path.Combine(copy, "content"), "local");
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare("main", second, "one"));
        Assert.Equal("local", File.ReadAllText(Path.Combine(copy, "content")));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare("release+stable", second, "untrusted"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare("missing", first, "missing"));
        Assert.False(Directory.Exists(Path.Combine(scratch, "checkout-untrusted")));
        Assert.False(Directory.Exists(Path.Combine(scratch, "checkout-missing")));
        await Prepare("main", second, "two");
        Assert.Equal(second, Git(Path.Combine(scratch, "checkout-two"), "rev-parse", "HEAD"));
        Assert.Single(Directory.GetDirectories(scratch, "cache-*"));
        Assert.Equal(second, Git(source, "rev-parse", "HEAD"));
        Assert.Equal("main", Git(source, "branch", "--show-current"));
        Assert.Equal("uncommitted", File.ReadAllText(file));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GitSourceCommand.PrepareAsync(source, "refs/heads/main", first, source, "inside", default));
    }

    [Fact]
    public async Task HydratesLfsContentAndRejectsMissingObject()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "developer")).FullName;
        var scratch = Directory.CreateDirectory(Path.Combine(root, "runner")).FullName;
        var url = new Uri(source + Path.DirectorySeparatorChar).AbsoluteUri.TrimEnd('/');
        Git(source, "init", "--template=", "-b", "main");
        Git(source, "lfs", "install", "--local");
        Git(source, "lfs", "track", "*.bin");
        File.WriteAllText(Path.Combine(source, "asset.bin"), "actual asset");
        Git(source, "add", ".");
        Git(source, "commit", "-m", "asset");
        var sha = Git(source, "rev-parse", "HEAD");
        Assert.Contains("oid sha256:", Git(source, "show", "HEAD:asset.bin"));
        var endpoint = Directory.CreateDirectory(Path.Combine(source, "info", "lfs")).FullName;
        Git(endpoint, "init", "--bare", "--template=");
        Git(source, "remote", "add", "origin", url);
        Task Prepare(string name) => GitSourceCommand.PrepareAsync(url, "refs/heads/main", sha, scratch, name, default);
        await Assert.ThrowsAsync<InvalidDataException>(() => Prepare("missing"));
        Assert.False(Directory.Exists(Path.Combine(scratch, "checkout-missing")));
        Git(source, "-c", "lfs.url=" + url + "/info/lfs", "lfs", "push", "origin", "HEAD");
        await Prepare("asset");
        Assert.Equal("actual asset", File.ReadAllText(Path.Combine(scratch, "checkout-asset", "asset.bin")));
    }

    [Fact]
    public async Task RejectsExternalSubmoduleBeforePublishing()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "developer")).FullName;
        var scratch = Directory.CreateDirectory(Path.Combine(root, "runner")).FullName;
        Git(source, "init", "--template=", "-b", "main");
        Git(source, "commit", "--allow-empty", "-m", "initial");
        var first = Git(source, "rev-parse", "HEAD");
        Git(source, "config", "-f", ".gitmodules", "submodule.vendor.path", "vendor");
        Git(source, "config", "-f", ".gitmodules", "submodule.vendor.url", new Uri(source).AbsoluteUri);
        Git(source, "add", ".gitmodules");
        Git(source, "update-index", "--add", "--cacheinfo", "160000," + first + ",vendor");
        Git(source, "commit", "-m", "module");
        var sha = Git(source, "rev-parse", "HEAD");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GitSourceCommand.PrepareAsync(source, "refs/heads/main", sha, scratch, "module", default));
        Assert.False(Directory.Exists(Path.Combine(scratch, "checkout-module")));
    }

    [Fact]
    public async Task RejectsCaseCollidingTreeBeforePublishing()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "developer")).FullName;
        var scratch = Directory.CreateDirectory(Path.Combine(root, "runner")).FullName;
        Git(source, "init", "--template=", "-b", "main");
        File.WriteAllText(Path.Combine(source, "blob"), "content");
        var blob = Git(source, "hash-object", "-w", "blob");
        foreach (var path in new[] { "Assets/one", "assets/two" })
            Git(source, "-c", "core.ignorecase=false", "update-index", "--add", "--cacheinfo", "100644," + blob + "," + path);
        Git(source, "commit", "-m", "case collision");
        var tree = Git(source, "ls-tree", "--name-only", "HEAD");
        Assert.Contains("Assets", tree);
        Assert.Contains("assets", tree);
        var sha = Git(source, "rev-parse", "HEAD");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            GitSourceCommand.PrepareAsync(source, "refs/heads/main", sha, scratch, "collision", default));
        Assert.False(Directory.Exists(Path.Combine(scratch, "checkout-collision")));
    }

    [Fact]
    public async Task AcceptsGitRefWithPlusBeforeCheckingLocalRoot()
    {
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["source-prepare", "--repository", "https://github.com/a/b",
            "--trusted-ref", "refs/heads/release+stable", "--sha", new string('a', 40), "--root", Path.Combine(root, "absent"),
            "--checkout", "new", "--json"], output));
        Assert.Contains("SourceUnavailable", output.ToString());
    }

    [Theory]
    [InlineData("https://example.org/a/b.git", "refs/heads/main", "InvalidSourceArguments")]
    [InlineData("https://github.com/a/b.git", "HEAD", "InvalidSourceArguments")]
    [InlineData("https://github.com/a/b.git", "refs/heads/a..b", "SourceUnavailable")]
    public async Task InvalidArgumentsFailBeforeFetch(string repository, string reference, string code)
    {
        using var output = new StringWriter();
        Assert.Equal(2, await CliApplication.ExecuteAsync(["source-prepare", "--repository", repository,
            "--trusted-ref", reference, "--sha", new string('a', 40), "--root", root, "--checkout", "new", "--json"], output));
        Assert.Contains(code, output.ToString());
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }
}
