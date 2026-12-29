using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Gua.Execution;

namespace Gua.Playtest.Runner.Preparation;

/// <summary>Bridge QA's scoped session to the Playtest preparation and ordered cleanup callbacks.</summary>
public sealed class SystemProcessLauncher : IProcessLauncher
{
    // Games inherit ordinary host settings. Planner credentials are host-only,
    // including when a library caller supplies the same name in the overlay.
    private static readonly HashSet<string> PlannerCredentialNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "OPENAI_API_KEY", "OPENAI_ADMIN_KEY", "OPENAI_ACCESS_TOKEN", "AZURE_OPENAI_API_KEY",
        "CODEX_API_KEY", "CODEX_AUTH_TOKEN", "CHATGPT_AUTH_TOKEN"
    };

    internal static bool IsPlannerCredential(string name) => PlannerCredentialNames.Contains(name);
    internal static void RemovePlannerCredentials(ProcessStartInfo start)
    {
        foreach (var name in start.Environment.Keys.Where(PlannerCredentialNames.Contains).ToArray())
            start.Environment.Remove(name);
    }

    private readonly Guid deviceId;
    private readonly string? expectedHash;
    private readonly string[] privateVariables = [];
    private readonly LocalPlaytestLaunch? playtest;
    internal IOwnedProcessIdentity? Process { get; private set; }

    public SystemProcessLauncher() => deviceId = Guid.NewGuid();

    internal SystemProcessLauncher(Uri endpoint, string expectedHash, IEnumerable<string>? privateVariables = null,
        LocalPlaytestLaunch? playtest = null)
    {
        deviceId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri)).AsSpan(0, 16));
        this.expectedHash = expectedHash;
        this.privateVariables = privateVariables?.ToArray() ?? [];
        this.playtest = playtest;
    }

    public ValueTask<IOwnedProcess> LaunchAsync(LaunchCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Never block the deadline owner on file access or OS process creation.
        return new(Task.Run(() => LaunchAsyncCore(command, cancellationToken), CancellationToken.None));
    }

    private async Task<IOwnedProcess> LaunchAsyncCore(LaunchCommand command, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (!Path.IsPathFullyQualified(command.Executable) || !File.Exists(command.Executable) ||
            !Path.IsPathFullyQualified(command.WorkingDirectory) || !Directory.Exists(command.WorkingDirectory))
            throw new IOException("LaunchConfigurationUnavailable");
        var name = Path.GetFileName(command.Executable);
        using var image = File.OpenRead(command.Executable);
        var hash = expectedHash ?? Convert.ToHexString(await SHA256.HashDataAsync(image, token));
        var host = new ExecutionHost(Path.Combine(DeviceReservation.DirectoryPath, "desktop"), Path.GetDirectoryName(command.Executable)!);
        var ready = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lifetime = host.RunAsync(new ExistingProduct(new Product(name, name, hash)), new Device(deviceId, command, privateVariables, playtest),
            new StartMode.Launch(), (context, _) =>
            {
                ready.SetResult((Session)context.Session);
                // The Run always settles input and observation ownership before process teardown.
                return release.Task;
            }, TimeSpan.FromDays(1), token);
        if (await Task.WhenAny(ready.Task, lifetime) == lifetime) await lifetime;
        var session = await ready.Task;
        return Process = new Owned(session, release, lifetime, token);
    }

    private sealed class Device(Guid id, LaunchCommand command, string[] privateVariables, LocalPlaytestLaunch? playtest) : IDeviceProvider
    {
        public Guid DeviceId => id;
        public IDeviceSession Open() => new Session(command, privateVariables, playtest);
    }

    // QA 1.0 LocalProcessDevice assumes the executable directory, inherits the console and
    // kills a process tree. Playtest requires per-game settings and ownership of one handle.
    private sealed class Session(LaunchCommand command, string[] privateVariables, LocalPlaytestLaunch? playtest) : ILaunchedProcessSession
    {
        private Process? child;
        public int ProcessId { get; private set; }
        public bool HasExited => child == null || child.HasExited;
        public Task DeployAsync(VerifiedProduct product, CancellationToken token) => Task.CompletedTask;

        public Task StartAsync(StartMode mode, VerifiedProduct product, CancellationToken token)
        {
            if (mode is not StartMode.Launch) throw new NotSupportedException();
            var start = new ProcessStartInfo(product.EntryPoint)
            {
                WorkingDirectory = command.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (var argument in command.Arguments) start.ArgumentList.Add(argument);
            // A bound Replay value may only travel as a sensitive Gua action.
            foreach (var variable in privateVariables) start.Environment.Remove(variable);
            if (command.EnvironmentVariables is { } environment)
            {
                if (environment.Count > 32 || environment.Any(pair => string.IsNullOrWhiteSpace(pair.Key) ||
                    pair.Key.Length > 128 || pair.Key.Contains('=') || pair.Key.Contains('\0') || pair.Value is null ||
                    pair.Value.Length > 4096 || pair.Value.Contains('\0')))
                    throw new ArgumentException("LaunchEnvironmentInvalid");
                foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
            }
            RemovePlannerCredentials(start);
            LocalPlaytestLaunch.Configure(start, playtest);
            token.ThrowIfCancellationRequested();
            child = System.Diagnostics.Process.Start(start) ?? throw new IOException("ProcessCreationFailed");
            ProcessId = child.Id;
            Drain(child.StandardOutput);
            Drain(child.StandardError);
            return Task.CompletedTask;
        }

        private static void Drain(StreamReader reader) =>
            _ = reader.BaseStream.CopyToAsync(Stream.Null).ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        public async Task<int> WaitForExitAsync(CancellationToken token)
        {
            var process = child ?? throw new InvalidOperationException();
            await process.WaitForExitAsync(token);
            return process.ExitCode;
        }

        public async ValueTask DisposeAsync()
        {
            if (child is not { } process) return;
            try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            child = null;
            process.Dispose();
        }
    }

    private sealed class Owned(Session session, TaskCompletionSource<bool> release, Task lifetime, CancellationToken acquisition)
        : IOwnedProcessIdentity
    {
        public int ProcessId => session.ProcessId;
        public bool HasExited => session.HasExited;
        public ValueTask WaitForExitAsync(CancellationToken token) => new(session.WaitForExitAsync(token));
        public async ValueTask<bool> ShutdownAsync(CancellationToken token)
        {
            release.TrySetResult(true);
            try { await lifetime.WaitAsync(token); }
            // QA checks its original acquisition token again *after* the callback returns.
            // The cleanup owner has a separate deadline. Propagate every actual release fault.
            catch (OperationCanceledException) when (acquisition.IsCancellationRequested && lifetime.IsCanceled && !token.IsCancellationRequested) { }
            return session.HasExited;
        }
    }
}
