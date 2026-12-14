using Gua.Cloud.Client;

namespace Gua.Playtest.Cli;

internal static class CloudCredentialCommand
{
    internal static bool TryEndpoint(string origin, string project,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out RunnerEndpoint? endpoint)
    {
        try { endpoint = new(origin, project); return true; }
        catch (ArgumentException) { endpoint = null; return false; }
    }

    internal static Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken cancellation)
    {
        Task<int> Result(int exit, string code) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);

        if (args is not ["cloud-auth", "forget", "--origin", var origin, "--project", var project]
            || !TryEndpoint(origin, project, out var endpoint))
            return Result(2, "CloudAuthArgumentsInvalid");
        if (!OperatingSystem.IsWindows()) return Result(2, "CloudCredentialStoreUnavailable");
        if (cancellation.IsCancellationRequested) return Result(4, "CloudAuthInterrupted");
        try
        {
            new WindowsRunnerCredentials().Forget(endpoint);
            return Result(0, "LocalCloudCredentialForgotten");
        }
        catch (IOException) { return Result(2, "CloudCredentialStoreUnavailable"); }
    }
}
