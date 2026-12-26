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
        return await WriteAsync(run, runExit, delivery, output, diagnostics, json);
    }

    internal static async Task<int> PrepareAttemptAsync(HeadlessRunner.Attempt attempt, CloudDeliveryPolicy policy,
        string file, string sha, RunStartIdentity? start, string runJson, int runExit, string? productBuildId = null)
    {
        try
        {
            if (start is not null && start.RunId == attempt.RunId)
            {
                using var document = JsonDocument.Parse(runJson);
                var projection = attempt.Source is null ? policy : policy with { BuildId = productBuildId ?? throw new InvalidDataException() };
                var payload = await CloudDelivery.ProjectAsync(projection, start, document.RootElement, runExit,
                    sha.ToLowerInvariant(), attempt.Source is null ? "manual" : "automatic");
                attempt.Pending = new(policy, file, payload, QaRunSource.From(document.RootElement));
                return runExit;
            }
        }
        catch (Exception error) when (CloudOutbox.DeliveryError(error)) { }
        return runExit == 0 ? 12 : runExit;
    }

    internal static async Task<int> CloudAsync(CloudDeliveryPolicy policy, string policyPath, RunStartIdentity? start, string runJson,
        int runExit, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token)
    {
        using var document = JsonDocument.Parse(runJson);
        var run = document.RootElement;
        string delivery = "Skipped";
        if (start is not null)
        {
            try
            {
                var payload = await CloudDelivery.ProjectAsync(policy, start, run, runExit);
                using var client = CloudDelivery.Client(policy);
                var outbox = new CloudOutbox(policy, policyPath, client, TimeProvider.System);
                // The Run has settled. Finish the approved local handoff even if the
                // caller interrupted delivery. The network step still observes cancellation.
                await outbox.EnqueueAsync(start.RunId, payload, QaRunSource.From(run), CancellationToken.None);
                delivery = await outbox.DeliverAsync(start.RunId, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { delivery = "Interrupted"; }
            catch (Exception ex) when (CloudOutbox.DeliveryError(ex)) { delivery = "Failed"; }
        }
        return await WriteAsync(run, runExit, delivery, output, diagnostics, json);
    }

    private static async Task<int> WriteAsync(JsonElement run, int runExit, string delivery, TextWriter output,
        TextWriter diagnostics, bool json)
    {
        if (delivery is "Queued" or "Failed" or "TimedOut" or "Interrupted") await diagnostics.WriteLineAsync("PipelineUpload" + delivery);
        if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { run, runExit, upload = delivery }));
        else await output.WriteLineAsync($"Run exit {runExit}, upload {delivery}");
        if (runExit != 0) return runExit;
        return delivery == "Succeeded" ? 0 : delivery == "Interrupted" ? 4 : 12;
    }
}
