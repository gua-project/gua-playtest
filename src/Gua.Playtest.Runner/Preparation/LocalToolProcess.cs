using System.Diagnostics;

namespace Gua.Playtest.Runner.Preparation;

public static class LocalToolProcess
{
    public static async Task RunAsync(string tool, string[] arguments, CancellationToken token)
    {
        var info = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        token.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new IOException("LocalToolUnavailable");
        process.StandardInput.Close();
        // Drain without buffering output or forwarding device details to logs.
        var output = Task.WhenAll(process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token),
            process.StandardError.BaseStream.CopyToAsync(Stream.Null, token));
        try
        {
            await process.WaitForExitAsync(token);
            await output.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await output; } catch (OperationCanceledException) { }
            throw;
        }
        if (process.ExitCode != 0) throw new IOException("LocalToolFailed");
    }
}
