using System.ComponentModel;
using System.Text.Json;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

internal static class PipelineUpload
{
    internal static async Task<int> CompleteAsync(string provider, string runJson, int runExit, TextWriter output,
        TextWriter diagnostics, bool json, CancellationToken token)
    {
        using var document = JsonDocument.Parse(runJson);
        var run = document.RootElement;
        var delivery = "Skipped";
        if (run.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
            && details.TryGetProperty("postProcessingComplete", out var complete) && complete.ValueKind == JsonValueKind.True
            && details.TryGetProperty("runId", out var id) && details.TryGetProperty("artifactDirectory", out var directory))
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(5));
            try
            {
                await LocalToolProcess.RunAsync(provider, ["--run-id", id.GetString()!, "--artifact-directory", directory.GetString()!], deadline.Token);
                delivery = "Succeeded";
            }
            catch (OperationCanceledException) { delivery = token.IsCancellationRequested ? "Interrupted" : "TimedOut"; }
            catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException or InvalidOperationException)
            { delivery = "Failed"; }
        }
        if (delivery is "Failed" or "TimedOut" or "Interrupted") await diagnostics.WriteLineAsync("PipelineUpload" + delivery);
        if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { run, runExit, upload = delivery }));
        else await output.WriteLineAsync($"Run exit {runExit}, upload {delivery}");
        if (runExit != 0) return runExit;
        return delivery == "Succeeded" ? 0 : delivery == "Interrupted" ? 4 : 12;
    }
}
