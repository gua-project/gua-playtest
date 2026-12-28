using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Gua.Playtest.Planners.Codex;

/// <summary>Linux x64 only. No shell, project mount, host network, home, auth or inherited environment.</summary>
internal static class LinuxCodexSandbox
{
    // @openai/codex 0.150.1-linux-x64, vendor/x86_64-unknown-linux-musl/bin/codex.
    internal const string Sha256 = "abf1bb1643a79f73aa78ee627e111e02d4f8c98f25813a0cf6ce277709664386";

    internal static async Task StageAsync(string binary, string copy, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("CodexIsolationUnavailable");
        if (!Path.IsPathFullyQualified(binary)) throw new ArgumentException("CodexAbsolutePathRequired");
        // Execute the checked private snapshot, never re-open a caller-controlled path after verification.
        await using var source = File.OpenRead(binary);
        if (source.Length is < 1 or > 512 * 1024 * 1024) throw new InvalidDataException("CodexBinaryInvalid");
        await using var target = new FileStream(copy, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await source.CopyToAsync(target, token).ConfigureAwait(false);
        target.Position = 0;
        var digest = await SHA256.HashDataAsync(target, token).ConfigureAwait(false);
        if (Convert.ToHexStringLower(digest) != Sha256) throw new InvalidDataException("CodexBinaryInvalid");
        File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    internal static ProcessStartInfo StartInfo(string binary, string socket)
    {
        var info = new ProcessStartInfo("/usr/bin/bwrap")
        {
            UseShellExecute = false, WorkingDirectory = "/", CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        info.Environment.Clear();
        void Add(params string[] args) { foreach (var arg in args) info.ArgumentList.Add(arg); }
        // Provide only the executable link needed by Rust current_exe. A procfs
        // mount would expose more than the pinned process requires.
        Add("--unshare-user", "--unshare-pid", "--unshare-net", "--unshare-uts", "--unshare-ipc",
            "--disable-userns", "--die-with-parent", "--new-session", "--cap-drop", "ALL", "--clearenv",
            "--dev", "/dev", "--tmpfs", "/tmp", "--tmpfs", "/home", "--dir", "/home/codex", "--dir", "/work", "--chdir", "/work",
            "--symlink", "/bin/codex", "/proc/self/exe",
            "--setenv", "HOME", "/home", "--setenv", "CODEX_HOME", "/home/codex", "--setenv", "PATH", "/bin",
            "--setenv", "LANG", "C.UTF-8", "--ro-bind", binary, "/bin/codex", "--ro-bind", socket, "/model",
            "--ro-bind", "/usr/bin/python3.14", "/usr/bin/python3.14",
            "--ro-bind", "/usr/lib/python3.14", "/usr/lib/python3.14",
            "--ro-bind", "/lib64/ld-linux-x86-64.so.2", "/lib64/ld-linux-x86-64.so.2");
        foreach (var lib in new[] { "libc.so.6", "libm.so.6", "libz.so.1", "libexpat.so.1" })
            Add("--ro-bind", "/usr/lib/x86_64-linux-gnu/" + lib, "/lib/x86_64-linux-gnu/" + lib);
        Add("--remount-ro", "/", "/usr/bin/python3.14", "-ISB", "-c", Relay);
        return info;
    }

    // The App Server only speaks HTTP to loopback in its own network namespace.
    // Relay one bounded body to a private socket. The host never forwards the
    // client's URL, headers, instructions, tool list, model, history or schema.
    private const string Relay = """
        import os, socket, sys
        if [n for _,n in socket.if_nameindex()] != ['lo']:
            sys.exit(1)
        listener = socket.socket()
        listener.bind(('127.0.0.1', 39751))
        listener.listen(1)
        if os.fork():
            listener.close()
            os.execv('/bin/codex', ['/bin/codex', *sys.argv[1:]])
        for fd in (0,1,2):
            os.close(fd)
        while True:
            conn,_ = listener.accept()
            with conn:
                conn.settimeout(120)
                with conn.makefile('rb') as r:
                    if r.readline(128) != b'POST /v1/responses HTTP/1.1\r\n':
                        sys.exit(1)
                    size = None
                    for _ in range(64):
                        header = r.readline(8192)
                        if header == b'\r\n':
                            break
                        name, value = header.lower().split(b':',1)
                        if name in (b'transfer-encoding',b'content-encoding'):
                            sys.exit(1)
                        if name == b'content-length':
                            if size is not None:
                                sys.exit(1)
                            size = int(value)
                    else:
                        sys.exit(1)
                    if not size or not 0 < size <= 4194304:
                        sys.exit(1)
                    body = r.read(size)
                    if len(body) != size:
                        sys.exit(1)
                    with socket.socket(socket.AF_UNIX) as upstream:
                        upstream.connect('/model')
                        upstream.sendall(size.to_bytes(4,'big') + body)
                        while chunk := upstream.recv(16384):
                            conn.sendall(chunk)
        """;

    internal static ProcessStartInfo Launch(string binary, string socket, string model)
    {
        var info = StartInfo(binary, socket);
        foreach (var arg in new[] { "app-server", "--stdio", "--strict-config" }) info.ArgumentList.Add(arg);
        foreach (var setting in new[]
        {
            "model_provider=\"gua\"", $"model=\"{model}\"",
            "model_providers.gua={name=\"Gua\",base_url=\"http://127.0.0.1:39751/v1\",wire_api=\"responses\",request_max_retries=0,stream_max_retries=0}",
            "approval_policy=\"never\"", "sandbox_mode=\"read-only\"", "web_search=\"disabled\"",
            "features.shell_tool=false", "features.apps=false", "features.multi_agent=false", "features.hooks=false",
            "check_for_update_on_startup=false", "history.persistence=\"none\"",
        })
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(setting);
        }
        return info;
    }
}
