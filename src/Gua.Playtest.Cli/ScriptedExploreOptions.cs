using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Exploration;

namespace Gua.Playtest.Cli;

/// <summary>The proposal stream has no authority over the host policy, selectors or launch.
/// Only the decision bodies cross from the script into the public Planner adapter.</summary>
internal sealed class ScriptedExploreOptions
{
    internal const string ScriptOption = "--planner-script", PolicyOption = "--explore-policy";
    internal const string ButtonOption = "--allow-button", KeyOption = "--allow-key";
    internal const string Refusal = "ExploreConfigurationInvalid";
    internal sealed record Script(int SchemaVersion, JsonObject[] Decisions);
    internal sealed record Metric(string Id, JsonObject Read, string Direction, double MinImprovement);
    internal sealed record Policy(int SchemaVersion, JsonObject[]? PublicReads = null,
        JsonObject[]? PublicWaitConditions = null, Metric[]? Metrics = null, JsonObject[]? SituationReads = null);

    // ContractJson.Inspect rejects duplicate keys at every depth before binding.
    // Preserve the same JsonElement-backed nodes as the contract loader. The
    // streaming duplicate-checking JsonNode converter creates primitive wrappers
    // that the pinned JsonSchema.Net evaluator cannot read as System.Object.
    private static readonly JsonSerializerOptions Binding = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = PlannerExchange.MaxDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly Policy policy;
    internal Script Proposals { get; }
    internal string[] Targets { get; }
    internal string[] Buttons { get; }
    internal string[] Keys { get; }
    internal JsonObject[] Reads { get; }
    internal JsonObject[] Waits => policy.PublicWaitConditions ?? [];
    internal PreparedCondition[] PreparedWaits { get; }
    internal PrivateProgressReads Progress { get; }

    internal static async Task<ScriptedExploreOptions> LoadAsync(ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options, List<string> roots, AssertionOptions assertions, CancellationToken token)
    {
        async Task<T> Read<T>(string option)
        {
            var path = StaticPathAuthority.File(options[option].Single(), roots, "RuntimeInputOutsideRoots");
            var bytes = await AuthoringFiles.ReadBytesAsync(path, PlannerExchange.MaxBytes, token);
            var decoded = ContractJson.Inspect(bytes, ".json").Document ?? throw new InvalidDataException(Refusal);
            return decoded.Deserialize<T>(Binding) ?? throw new InvalidDataException(Refusal);
        }
        try
        {
            var script = await Read<Script>(ScriptOption);
            var policy = options.ContainsKey(PolicyOption) ? await Read<Policy>(PolicyOption) : new Policy(1);
            return new(script, policy, scenario, environment, options, assertions);
        }
        catch (InvalidDataException e) when (e.Message == "RuntimeInputOutsideRoots") { throw; }
        catch (Exception e) when (e is JsonException or InvalidDataException or ArgumentException or InvalidOperationException or OverflowException or AssertionConfigurationException)
        { throw new InvalidDataException(Refusal, e); }
    }

    internal ScriptedExploreOptions(Script script, Policy policy, ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options, AssertionOptions assertions)
    {
        if (script.SchemaVersion != 1 || script.Decisions is not { Length: >= 1 and <= 1000 } ||
            script.Decisions.Any(d => d is null) || policy.SchemaVersion != 1 ||
            environment.Profile != "Player" || environment.Connection.Credential is not null || environment.Navigation is not null)
            throw new InvalidDataException(Refusal);
        Proposals = script;
        this.policy = policy;
        var effective = EffectiveExecution.Resolve(scenario, environment);
        var limits = effective.Limits;
        ProgressTracker.ValidateLimits(limits);
        bool Allowed(string id) => effective.ActionIds.Contains(id, StringComparer.Ordinal);
        string[] Approved(string option, Func<string, bool> permitted)
        {
            var values = options.GetValueOrDefault(option) ?? [];
            if (values.Count > 64 || values.Any(value => !permitted(value)) || values.Distinct(StringComparer.Ordinal).Count() != values.Count)
                throw new InvalidDataException(Refusal);
            return values.ToArray();
        }
        Targets = Approved("--target-id", id => Allowed("click") && ApprovedUiSetup.ValidTarget(id));
        Buttons = Approved(ButtonOption, id => GameInputSequence.ValidTarget(id, false) && Allowed(id));
        Keys = Approved(KeyOption, id => environment.Permissions.RawInput && Allowed(GuardedGameInput.PhysicalKeyAction) &&
            GameInputSequence.ValidTarget(id, true));

        var reads = new List<JsonObject>();
        foreach (var read in Targets.SelectMany(ScriptedUiExplore.PublicReads).Concat(policy.PublicReads ?? []))
        {
            if (read is null || !environment.Permissions.Reads.Any(item => JsonNode.DeepEquals(item, read)) ||
                !ScriptedUiExplore.PublicUiReadAllowed(read)) throw new InvalidDataException(Refusal);
            if (!reads.Any(item => JsonNode.DeepEquals(item, read))) reads.Add(read);
            if (reads.Count > Math.Min(limits.MaxObservationNodes, 1000)) throw new InvalidDataException(Refusal);
        }
        Reads = reads.ToArray();
        if (Waits.Length > 1000 || Waits.Any(w => w is null)) throw new InvalidDataException(Refusal);
        PreparedWaits = Waits.Select(wait =>
        {
            var prepared = PreparedCondition.Create(wait, assertions);
            // A UI point sample proves no positive continuous hold. A missing
            // target is never disclosed as a complete negative selector search.
            if (HasHold(wait) || prepared.Leaves.Any(leaf =>
                !Reads.Any(read => JsonNode.DeepEquals(read, RuntimeConditionReads.Read(JsonNode.Parse(leaf.DefinitionJson)!.AsObject())))))
                throw new InvalidDataException(Refusal);
            return prepared;
        }).ToArray();
        var metrics = policy.Metrics ?? [];
        var situations = policy.SituationReads ?? [];
        if (metrics.Length + situations.Length > Math.Min(1000, limits.MaxObservationNodes) ||
            metrics.Any(m => m is null || m.Read is null) || situations.Any(s => s is null) ||
            metrics.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != metrics.Length ||
            metrics.Any(m => scenario.Checkpoints?.Any(p => p.Id == m.Id) == true)) throw new InvalidDataException(Refusal);
        var privateReads = metrics.Select(m => m.Read).Concat(situations).ToArray();
        // After validation these are all exact standard UI fields. Optional explicit
        // match:"exact" and a different claimed value type do not create a new field.
        static (string Target, string Field) Field(JsonObject read) =>
            (read["target"]!["selector"]!["id"]!["value"]!.GetValue<string>(), read["field"]!.GetValue<string>());
        if (!RuntimeConditionReads.Permitted(scenario, environment, RuntimeReadLane.ScriptedExplore, progressReads: privateReads) ||
            privateReads.Select(Field).Intersect(Reads.Select(Field)).Any() ||
            situations.Any(r => Field(r).Field is "id" or "parentId") ||
            situations.Length > 0 && limits.StagnationRepeatLimit > ProgressTracker.MaxHistory ||
            metrics.Length + (scenario.Checkpoints?.Count(p => p.UseForStagnation) ?? 0) > 1000)
            throw new InvalidDataException(Refusal);
        Progress = new(privateReads, metrics.Select(m => new MetricDefinition(m.Id, m.Read, m.Direction switch
        {
            "minimize" => MetricDirection.Minimize, "maximize" => MetricDirection.Maximize,
            _ => throw new InvalidDataException(Refusal)
        }, m.MinImprovement, assertions)).ToArray());
    }

    private static bool HasHold(JsonObject node) => node["kind"]!.GetValue<string>() switch
    {
        "time" => node["forMilliseconds"] is { } hold && ConditionStructure.ReadNonnegativeInteger(hold, 86400000) > 0 ||
            HasHold(node["condition"]!.AsObject()),
        "all" or "any" => node["conditions"]!.AsArray().Any(child => HasHold(child!.AsObject())),
        _ => false
    };

    internal void Describe(JsonObject configuration, PersistenceRedactor redactor)
    {
        string Digest(object value)
        {
            var copy = redactor.RedactPlannerInput(JsonSerializer.SerializeToElement(value, Binding));
            return Convert.ToHexStringLower(SHA256.HashData(System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(copy)));
        }
        // Keep raw proposals and private progress definitions out of runtime copies and diagnostics.
        configuration["plannerScriptSha256"] = Digest(Proposals);
        configuration["explorePolicySha256"] = Digest(policy);
        configuration["targets"] = JsonSerializer.SerializeToNode(Targets);
        configuration["buttons"] = JsonSerializer.SerializeToNode(Buttons);
        configuration["keys"] = JsonSerializer.SerializeToNode(Keys);
        configuration["stagnationLimitsSource"] = "environment.limits";
    }
}

/// <summary>Slots are metric reads followed by the explicitly comparable situation fields.
/// Only the private judgement connection receives this binding.</summary>
internal sealed record PrivateProgressReads(JsonObject[] Reads, MetricDefinition[] Metrics)
{
    internal ProgressObservation Project(TimeSpan capturedAt, Func<int, ConditionLeafObservation> sample)
    {
        var metrics = new Dictionary<string, ConditionLeafObservation>(StringComparer.Ordinal);
        for (int i = 0; i < Metrics.Length; i++) metrics.Add(Metrics[i].Id, sample(i));
        JsonObject? situation = null;
        for (int i = Metrics.Length; i < Reads.Length; i++)
        {
            var leaf = sample(i);
            if (!leaf.SearchComplete || leaf.Unavailable.HasValue || leaf.Targets is not [{ ValueJson: { } value }])
            { situation = null; break; }
            situation ??= new();
            // Include only the original typed values. Frame, revision, runtime IDs and time are volatile.
            situation.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture), JsonNode.Parse(value));
        }
        return new(capturedAt, new Dictionary<string, ConditionObservationUnit>(), metrics, situation);
    }
}
