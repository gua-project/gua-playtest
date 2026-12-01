using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

internal sealed record CloudDeliveryPolicy(bool Enabled, string Origin, string Project, string RunnerId,
    string StateDirectory, string DeviceId, string DeviceOs, string Trigger, string BuildId, string ScenarioId, string DefinitionVersion)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static async Task<CloudDeliveryPolicy> LoadAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        using var input = File.OpenRead(path);
        if (input.Length > 16384) throw new InvalidDataException();
        var policy = await JsonSerializer.DeserializeAsync<CloudDeliveryPolicy>(input, Json, token);
        if (policy is null || !policy.Valid()) throw new InvalidDataException();
        return policy;
    }

    private bool Valid()
    {
        static bool Id(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z");
        return Origin is not null && Project is not null && CloudCredentialCommand.TryTarget(Origin, Project, out _)
            && Id(RunnerId) && Id(BuildId) && Id(ScenarioId) && Id(DefinitionVersion)
            && DeviceId is not null && Regex.IsMatch(DeviceId, @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z")
            && DeviceOs is "Windows" or "Linux" or "macOS" or "Android" or "iOS" or "Other"
            && Trigger is "manual" or "automatic" && Path.IsPathFullyQualified(StateDirectory ?? "");
    }

    internal string DirectoryPath => Path.Combine(StateDirectory, Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with { Enabled = true }, Json))));
}

internal static class CloudDelivery
{
    internal static async Task<byte[]> ProjectAsync(CloudDeliveryPolicy policy, RunStartIdentity start, JsonElement run, int exit)
    {
        var identity = start.Identity;
        var details = run.GetProperty("details");
        var id = details.GetProperty("runId").GetString();
        var connection = details.GetProperty("connection").GetString();
        if (id != start.RunId || !Guid.TryParseExact(id, "N", out _) || identity.BuildId != policy.BuildId
            || identity.ScenarioId != policy.ScenarioId || identity.DefinitionVersion != policy.DefinitionVersion
            || details.GetProperty("effectiveEnvironmentSha256").GetString() != identity.EnvironmentSha256
            || details.TryGetProperty("scenarioSha256", out var scenario) && scenario.GetString() != identity.ScenarioSha256
            || connection is not ("ready" or "timed_out" or "connection_failed" or "authentication_failed" or "build_mismatch"))
            throw new InvalidDataException();
        var read = await DashboardIndex.ReadStoredSummaryAsync(details.GetProperty("artifactDirectory").GetString()!);
        if (read.BuildId != identity.BuildId || read.EnvironmentSha256 != identity.EnvironmentSha256
            || read.ScenarioId != identity.ScenarioId || read.DefinitionVersion != identity.DefinitionVersion
            || read.ScenarioSha256 != identity.ScenarioSha256 || read.Result is not { } saved || saved.RunId != id
            || saved.Status.ToString() != run.GetProperty("status").GetString() || saved.Reason != run.GetProperty("code").GetString()
            || details.TryGetProperty("phase", out var cliPhase) && cliPhase.GetString() != saved.Phase
            || details.TryGetProperty("origin", out var cliOrigin) && cliOrigin.GetString() != saved.Origin
            || !Enum.TryParse<RunReason>(saved.Reason, out var reason) || reason.ToString() != saved.Reason
            || !Enum.TryParse<RunOrigin>(saved.Origin, out var origin) || origin.ToString() != saved.Origin
            || !Enum.TryParse<RunPhase>(saved.Phase, out var phase) || phase.ToString() != saved.Phase
            || !Enum.IsDefined(reason) || !Enum.IsDefined(origin) || !Enum.IsDefined(phase)) throw new InvalidDataException();
        bool passed = saved.Status == Core.Contracts.ResultStatus.Passed;
        var complete = saved.PostProcessing.Complete;
        // A Replay publishes result.json before the separate Plan trial. Its storage failure finishes postprocessing.
        if (details.TryGetProperty("trialState", out var trial) && trial.ValueEquals("SaveFailed"))
        {
            if (!passed || !complete || !details.GetProperty("driver").ValueEquals("guarded-ui-replay")
                || details.GetProperty("trialId").ValueKind != JsonValueKind.Null
                || !details.GetProperty("progress").GetProperty("planCompleted").GetBoolean()) throw new InvalidDataException();
            complete = false;
        }
        if (complete != details.GetProperty("postProcessingComplete").GetBoolean()) throw new InvalidDataException();
        var expectedExit = passed && !complete ? 11
            : new PrimaryResult(saved.Status, new(reason, phase, origin)).ExitCode;
        if (exit != expectedExit || passed != (reason == RunReason.GoalSatisfied) || passed && connection != "ready")
            throw new InvalidDataException();
        var status = saved.Status.ToString();
        return JsonSerializer.SerializeToUtf8Bytes(new {
            schemaVersion = 1, runId = id, trigger = policy.Trigger, buildId = policy.BuildId, commitSha = (string?)null,
            scenarioId = policy.ScenarioId, definitionVersion = policy.DefinitionVersion,
            scenarioSha256 = identity.ScenarioSha256, environmentSha256 = identity.EnvironmentSha256,
            device = new { id = policy.DeviceId, os = policy.DeviceOs }, connection,
            result = new { runId = id, status, reason = saved.Reason, origin = saved.Origin, postProcessingComplete = complete },
            cli = new { runId = id, status, reason = saved.Reason, postProcessingComplete = complete, exitCode = exit }, report = (object?)null
        });
    }

    internal static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 8192 };

    internal static async Task SendAsync(CloudDeliveryPolicy policy, string policyPath, HttpClient client, Func<string> credential,
        string id, byte[] bytes, CancellationToken ct)
    {
        var root = policy.Origin.TrimEnd('/') + "/api/v1/projects/" + policy.Project + "/runner/";
        async Task RequireCurrentPermission()
        {
            if (!policy.Enabled || await CloudDeliveryPolicy.LoadAsync(policyPath, ct) != policy)
                throw new InvalidDataException();
        }
        await RequireCurrentPermission();
        using var exchange = new HttpRequestMessage(HttpMethod.Post, root + "token?scope=runs:write");
        exchange.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential());
        using var tokenResponse = await client.SendAsync(exchange, ct);
        if (tokenResponse.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
        using var grant = JsonDocument.Parse(await tokenResponse.Content.ReadAsByteArrayAsync(ct));
        if (grant.RootElement.GetProperty("id").GetString() != policy.RunnerId
            || grant.RootElement.GetProperty("scope").GetString() != "runs:write") throw new InvalidDataException();
        using var submit = new HttpRequestMessage(HttpMethod.Post, root + "runs") { Content = new ByteArrayContent(bytes) };
        submit.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var access = grant.RootElement.GetProperty("accessToken").GetString();
        if (string.IsNullOrWhiteSpace(access)) throw new InvalidDataException();
        submit.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        await RequireCurrentPermission();
        using var receipt = await client.SendAsync(submit, ct);
        if (receipt.StatusCode is not (HttpStatusCode.Created or HttpStatusCode.OK)) throw new HttpRequestException();
        using var reply = JsonDocument.Parse(await receipt.Content.ReadAsByteArrayAsync(ct));
        if (reply.RootElement.GetProperty("runId").GetString() != id) throw new InvalidDataException();
    }
}
