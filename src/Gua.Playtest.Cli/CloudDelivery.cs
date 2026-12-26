using Gua.Cloud.Client;
using Gua.Execution.Cloud;
using Gua.Playtest.Core.Contracts;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

internal sealed record CloudDeliveryPolicy(bool Enabled, string Origin, string Project, string RunnerId,
    string StateDirectory, string DeviceId, string DeviceOs, string Trigger, string BuildId, string ScenarioId, string DefinitionVersion,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OrganizationId = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false, RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict
    };

    internal static async Task<CloudDeliveryPolicy> LoadAsync(string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(path)) throw new InvalidDataException();
        using var input = File.OpenRead(path);
        return await ReadAsync(input, token);
    }

    internal static async Task<CloudDeliveryPolicy> ReadAsync(Stream input, CancellationToken token)
    {
        if (input.Length > 16384) throw new InvalidDataException();
        var policy = await JsonSerializer.DeserializeAsync<CloudDeliveryPolicy>(input, Json, token);
        if (policy is null || !policy.Valid()) throw new InvalidDataException();
        return policy;
    }

    internal bool Valid()
    {
        static bool Id(string? value) => value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z");
        return Origin is not null && Project is not null && CloudCredentialCommand.TryEndpoint(Origin, Project, out _)
            && Id(RunnerId) && Id(BuildId) && Id(ScenarioId) && Id(DefinitionVersion)
            && (OrganizationId is null || HeadlessRunner.Id(OrganizationId))
            && DeviceId is not null && Regex.IsMatch(DeviceId, @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z")
            && DeviceOs is "Windows" or "Linux" or "macOS" or "Android" or "iOS" or "Other"
            && Trigger is "manual" or "automatic" && Path.IsPathFullyQualified(StateDirectory ?? "");
    }

    internal string DirectoryPath => Path.Combine(StateDirectory, Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with { Enabled = true }, Json))));
}

internal static class CloudDelivery
{
    private sealed record Device(string Id, string Os);
    private sealed record Result(string RunId, string Status, string Reason, string Origin, bool PostProcessingComplete);
    private sealed record CliResult(string RunId, string Status, string Reason, bool PostProcessingComplete, int ExitCode);
    private sealed record Summary(int SchemaVersion, string RunId, string Trigger, string BuildId, string? CommitSha,
        string ScenarioId, string DefinitionVersion, string ScenarioSha256, string EnvironmentSha256,
        Device Device, string Connection, Result Result, CliResult Cli, string? Report);

    // The legacy v1 outbox stores bytes. The checksum detects file damage but cannot
    // authorize arbitrary fields. Apply the same closed projection on every retry.
    internal static void CheckSummary(JsonElement body, CloudDeliveryPolicy policy, string id, JobAttempt? job = null, int? exit = null)
    {
        var run = body.Deserialize<Summary>(CloudDeliveryPolicy.Json) ?? throw new InvalidDataException();
        var source = job?.Assignment.Source;
        static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        static bool Known<T>(string? value, out T parsed) where T : struct, Enum =>
            Enum.TryParse(value, out parsed) && Enum.IsDefined(parsed) && value == parsed.ToString();
        if (run.SchemaVersion != 1 || run.RunId != id || run.Report != null || run.ScenarioId != policy.ScenarioId
            || run.DefinitionVersion != policy.DefinitionVersion || run.Device != new Device(policy.DeviceId, policy.DeviceOs)
            || !Digest(run.EnvironmentSha256) || !Digest(run.ScenarioSha256)
            || run.Connection is not ("ready" or "timed_out" or "connection_failed" or "authentication_failed" or "build_mismatch")
            || run.Result is not { } result || run.Cli is not { } cli || result.RunId != id || cli.RunId != id
            || !Known(result.Status, out ResultStatus status) || !Known(result.Reason, out RunReason reason)
            || !Known(result.Origin, out RunOrigin origin)
            || cli.Status != result.Status || cli.Reason != result.Reason || cli.PostProcessingComplete != result.PostProcessingComplete
            || (exit.HasValue && exit != cli.ExitCode) || (job != null && job.RunId != id)
            || !RunArtifactStore.StatusConsistent(new(status, new(reason, RunPhase.Execution, origin)))
            || status == ResultStatus.Passed && run.Connection != "ready"
            || cli.ExitCode != ExpectedExit(status, reason, origin, result.PostProcessingComplete)
            || run.Trigger != (job == null ? policy.Trigger : source == null ? "manual" : "automatic")
            || (source == null ? run.BuildId != policy.BuildId :
                run.BuildId is not { Length: 71 } || !run.BuildId.StartsWith("sha256-", StringComparison.Ordinal)
                || !Digest(run.BuildId[7..]) || !string.Equals(source.CommitSha, run.CommitSha, StringComparison.OrdinalIgnoreCase))
            || (job == null ? run.CommitSha != null : run.CommitSha is not { Length: 40 } || !run.CommitSha.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException();
    }

    // Phase is not projected in v1 and does not affect the CLI exit code.
    private static int ExpectedExit(ResultStatus status, RunReason reason, RunOrigin origin, bool complete) =>
        status == ResultStatus.Passed && !complete ? 11 : new PrimaryResult(status, new(reason, RunPhase.Execution, origin)).ExitCode;

    internal static async Task<byte[]> ProjectAsync(CloudDeliveryPolicy policy, RunStartIdentity start, JsonElement run, int exit, string? commitSha = null, string? trigger = null)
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
        var expectedExit = ExpectedExit(saved.Status, reason, origin, complete);
        if (exit != expectedExit || passed != (reason == RunReason.GoalSatisfied) || passed && connection != "ready")
            throw new InvalidDataException();
        var status = saved.Status.ToString();
        var summary = new Summary(1, id, trigger ?? policy.Trigger, policy.BuildId, commitSha,
            policy.ScenarioId, policy.DefinitionVersion, identity.ScenarioSha256, identity.EnvironmentSha256,
            new(policy.DeviceId, policy.DeviceOs), connection, new(id, status, saved.Reason, saved.Origin, complete),
            new(id, status, saved.Reason, complete, exit), null);
        return JsonSerializer.SerializeToUtf8Bytes(summary, CloudDeliveryPolicy.Json);
    }

    internal static RunnerCloudClient Client(CloudDeliveryPolicy policy) =>
        new(new RunnerEndpoint(policy.Origin, policy.Project), policy.RunnerId, RunnerPermissions.SubmitRuns);

    internal static async Task<IAsyncDisposable?> AuthorizeAsync(CloudDeliveryPolicy policy, string policyPath,
        string id, JsonElement body, CancellationToken ct, JobAttempt? job = null, int? exit = null)
    {
        if (!policy.Enabled || !Path.IsPathFullyQualified(policyPath)) throw new InvalidDataException();
        CheckSummary(body, policy, id, job, exit);
        // On Windows, deny changes and replacement for the whole exchange and POST. The QA
        // client performs both under its registration lock, with no callback between requests.
        var permission = new FileStream(policyPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (await CloudDeliveryPolicy.ReadAsync(permission, ct) != policy) throw new InvalidDataException();
            return permission;
        }
        catch { await permission.DisposeAsync(); throw; }
    }
}
