using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Gua.Playtest.Cli;
using Gua.Testing;
using Xunit;

namespace Gua.Playtest.Foundation.Tests;

[Collection("Preparation owner timing")]
public sealed class ReplayProfileTests
{
    [Theory]
    [InlineData("Player", "player")]
    [InlineData("Debug", "debug")]
    public async Task Launch_configuration_matches_actual_native_child_profile(string requested, string expected)
        => await WithProfileAsync(requested, "scripted-ui-click-host", (actual, _, _) =>
        {
            Assert.Equal(expected, actual);
            if (requested == "Debug") Assert.DoesNotContain("GUA_OBSERVATION_PROFILE", ReplayRunCommand.ChildEnvironment(12345, requested).Keys);
            return Task.CompletedTask;
        });

    internal static async Task WithProfileAsync(string requested, string mode, Func<string, string, string, Task> check)
    {
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var root = Path.Combine(repository, "artifacts/tests/replay-profile", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        var configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        var probe = Path.Combine(repository, "tests/Gua.Playtest.ProcessProbe/bin", configuration, "net10.0/Gua.Playtest.ProcessProbe.dll");
        using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
        var launch = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        launch.Environment.Remove("GUA_OBSERVATION_PROFILE");
        foreach (var item in ReplayRunCommand.ChildEnvironment(port, requested)) launch.Environment[item.Key] = item.Value;
        var pid = Path.Combine(root, "pid");
        launch.ArgumentList.Add(probe); launch.ArgumentList.Add(mode); launch.ArgumentList.Add(pid);
        using var child = Process.Start(launch)!;
        var stdout = child.StandardOutput.ReadToEndAsync(); var stderr = child.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            // Read the actual host document without supplying an expected profile.
            // The assertion must detect an omitted Player setting, not just compare dictionaries.
            var actual = await ReadInitialProfileAsync(() =>
            {
                Assert.False(child.HasExited, "Native profile probe exited before connection");
                using var context = new GuaWebSocketContext($"ws://127.0.0.1:{port}", TimeSpan.FromSeconds(1));
                return context.GetObserveSnapshotJson();
            }, deadline.Token);
            await check(actual, $"ws://127.0.0.1:{port}", pid);
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(Path.Combine(root, "stdout.txt"), await stdout.WaitAsync(TimeSpan.FromSeconds(5)));
            await File.WriteAllTextAsync(Path.Combine(root, "stderr.txt"), await stderr.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    private static async Task<string> ReadInitialProfileAsync(Func<string> read, CancellationToken deadline)
    {
        while (true)
        {
            deadline.ThrowIfCancellationRequested();
            // The context owns a one-second request timeout. During startup even ConnectAsync
            // can report it as cancellation. Only retry this read, never the test or an action.
            string json;
            try { json = read(); }
            catch (Exception error) when (error is OperationCanceledException or TimeoutException
                or WebSocketException or HttpRequestException or SocketException or IOException)
            {
                await Task.Delay(10, deadline);
                continue;
            }
            deadline.ThrowIfCancellationRequested();
            using var snapshot = JsonDocument.Parse(json);
            return snapshot.RootElement.GetProperty("document").GetProperty("profile").GetString()
                ?? throw new JsonException("Native profile was null.");
        }
    }

    [Fact]
    public async Task A_probe_connection_timeout_does_not_cancel_the_remaining_startup_budget()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var attempts = 0;
        var profile = await ReadInitialProfileAsync(() => ++attempts == 1
            ? throw new TaskCanceledException()
            : """{"document":{"profile":"debug"}}""", deadline.Token);
        Assert.Equal(2, attempts);
        Assert.Equal("debug", profile);
    }

    [Fact]
    public async Task A_malformed_probe_profile_is_not_retried()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<JsonException>(() => ReadInitialProfileAsync(() => ++attempts == 1
            ? """{"document":{"profile":null}}"""
            : """{"document":{"profile":"player"}}""", CancellationToken.None));
        Assert.Equal(1, attempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_probe_deadline_rejects_both_timeout_and_late_success(bool returnsSnapshot)
    {
        using var deadline = new CancellationTokenSource();
        var attempts = 0;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadInitialProfileAsync(() =>
        {
            attempts++;
            deadline.Cancel();
            return returnsSnapshot ? """{"document":{"profile":"player"}}""" : throw new TaskCanceledException();
        }, deadline.Token));
        Assert.Equal(deadline.Token, error.CancellationToken);
        Assert.Equal(1, attempts);
    }

    [Fact]
    public void Undefined_profile_cannot_select_a_child_policy()
        => Assert.Throws<ArgumentException>(() => ReplayRunCommand.ChildEnvironment(12345, "Other"));
}
