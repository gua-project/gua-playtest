using System.Diagnostics;
using System.Reflection;
using System.Text.Json;

namespace Gua.Playtest.Cli;

// QA 1.0 providers inherit the console of their host (including git, editor and Xcode
// output). Run them in a private copy of this CLI. Never redirect global handles in the
// calling process or put command arguments, secrets or the result on a shared stdout.
internal static class QaToolHost
{
    internal static ProcessStartInfo Create(string operation)
    {
        var assembly = typeof(QaToolHost).Assembly;
        bool ownHost = Assembly.GetEntryAssembly() == assembly;
        var exe = ownHost ? Environment.ProcessPath! : Path.ChangeExtension(assembly.Location,
            OperatingSystem.IsWindows() ? "exe" : null);
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(assembly.Location);
        start.ArgumentList.Add(operation);
        return start;
    }

    internal static async Task<int> RunAsync<T>(ProcessStartInfo start, T request, Stream stdout, Stream stderr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException();
        var drain = Task.WhenAll(LogAsync(process.StandardOutput.BaseStream, stdout, ct),
            LogAsync(process.StandardError.BaseStream, stderr, ct));
        try
        {
            await JsonSerializer.SerializeAsync(process.StandardInput.BaseStream, request, cancellationToken: ct);
            process.StandardInput.Close();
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
            process.StandardOutput.Close();
            process.StandardError.Close();
            try { await drain; }
            catch (Exception e) when (ct.IsCancellationRequested && e is IOException or ObjectDisposedException or OperationCanceledException) { }
        }
    }

    private static async Task LogAsync(Stream source, Stream destination, CancellationToken ct)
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
