using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Reflection;
using Gua.Cloud.Client;
using Gua.Playtest.Cli;

namespace Gua.Playtest.Foundation.Tests;

// The 1.0.0 package exposes HTTP injection only to its own tests. Keep the version-specific
// seam here, so these regressions exercise its real grants, request serialization and receipts.
internal static class CloudClientFixture
{
    private sealed class Credential : IRunnerCredentialSource
    {
        public byte[] Read(RunnerEndpoint endpoint) => "credential"u8.ToArray();
    }

    internal static RunnerCloudClient Open(HttpMessageHandler handler, string directory,
        RunnerPermissions permission = RunnerPermissions.SubmitRuns, string project = "project") =>
        (RunnerCloudClient)Activator.CreateInstance(typeof(RunnerCloudClient), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [new RunnerEndpoint("https://cloud.example", project), "runner", permission,
                new Credential(), handler, directory], null)!;

    internal static byte[] Summary(string runId, CloudDeliveryPolicy policy, string? commitSha = null) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, runId, trigger = policy.Trigger, buildId = policy.BuildId, commitSha,
            scenarioId = policy.ScenarioId, definitionVersion = policy.DefinitionVersion,
            scenarioSha256 = new string('a', 64), environmentSha256 = new string('b', 64),
            device = new { id = policy.DeviceId, os = policy.DeviceOs }, connection = "ready",
            result = new { runId, status = "Passed", reason = "GoalSatisfied", origin = "Condition", postProcessingComplete = true },
            cli = new { runId, status = "Passed", reason = "GoalSatisfied", postProcessingComplete = true, exitCode = 0 },
            report = (object?)null
        });

    internal static HttpResponseMessage Grant(string scope, string accessToken = "short-lived", string id = "runner",
        bool expired = false) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { id, scope, accessToken,
                expiresAt = DateTimeOffset.UtcNow.AddMinutes(expired ? -5 : 5).ToUnixTimeSeconds() })
        };
}
