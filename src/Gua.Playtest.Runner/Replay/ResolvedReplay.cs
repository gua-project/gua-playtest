using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;

namespace Gua.Playtest.Runner.Replay;

/// <summary>Loads explicit pinned references once. Playback never reopens their paths.</summary>
public sealed class ResolvedReplay
{
    private readonly JsonObject recording;
    private readonly ScenarioDocument scenario;
    private readonly ReplayPlanDocument plan;
    public string PlanSha256 { get; }
    public string ScenarioSha256 { get; }
    public string RecordingSha256 { get; }
    public int StepCount => recording["steps"]!.AsArray().Count;
    public string Timing => plan.Timing;
    public CompletionPolicy Completion => plan.Completion == "afterPlan" ? CompletionPolicy.AfterPlan : CompletionPolicy.OnGoal;
    public PreparedCondition? Success { get; }
    public PreparedCondition? Failure { get; }
    public PreparedCondition? Initial { get; }
    public ProgressDefinitions ScenarioProgress { get; }
    internal IReadOnlyList<(int BeforeStep, PreparedCondition Condition, TimeSpan Timeout)> Checkpoints { get; }

    internal ResolvedReplay(ValidatedFile planFile, ValidatedFile scenarioFile, ValidatedFile recordingFile,
        AssertionOptions options, EnumCatalogSnapshot? catalog)
    {
        plan = planFile.CopyJson().Deserialize<ReplayPlanDocument>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        if (plan.Scenario.Sha256 != scenarioFile.Sha256 || plan.Recording.Sha256 != recordingFile.Sha256)
            throw new ArgumentException("ReplayInputChanged");
        scenario = scenarioFile.CopyJson().Deserialize<ScenarioDocument>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        recording = recordingFile.CopyJson();
        PlanSha256 = planFile.Sha256; ScenarioSha256 = scenarioFile.Sha256; RecordingSha256 = recordingFile.Sha256;
        Success = Prepare(scenario.Goal.Success); Failure = Prepare(scenario.Goal.Failure); Initial = Prepare(plan.Initial);
        ScenarioProgress = ProgressDefinitions.FromScenarioCheckpoints(scenario, options, catalog);
        Checkpoints = Array.AsReadOnly(plan.Checkpoints.Select(c => (checked((int)c.BeforeStep),
            Prepare(c.Condition)!, TimeSpan.FromMilliseconds(c.TimeoutMilliseconds))).ToArray());
        if (plan.Timing == "recorded" || recording["steps"]!.AsArray().Any(step => step!["action"]!.GetValue<string>() == "game_input"))
        {
            var start = 0;
            foreach (var boundary in Checkpoints.Select(p => p.BeforeStep).Append(StepCount).Distinct().Order())
            {
                // Public playback establishes a new origin per segment. Automatic chunks
                // cannot preserve a recorded common origin across delayed receipts.
                if (boundary - start > 1000) throw new ArgumentException("ReplayAutomaticTimingUnsupported");
                start = boundary;
            }
        }
        long previous = -1;
        foreach (var step in recording["steps"]!.AsArray())
        {
            var offset = ReadOffset(step!);
            if (offset < previous || offset > 86400000) throw new ArgumentException("ReplayOffsetsInvalid");
            previous = offset;
        }
        PreparedCondition? Prepare(JsonObject? condition) => condition is null ? null : PreparedCondition.Create(condition, options, catalog);
    }

    public static async ValueTask<ResolvedReplay> LoadAsync(string planPath, IEnumerable<string> allowedRoots,
        AssertionOptions options, EnumCatalogSnapshot? catalog = null, CancellationToken cancellationToken = default)
    {
        var report = await new StaticContractValidator(allowedRoots).ValidateFileAsync(planPath, cancellationToken).ConfigureAwait(false);
        if (!report.IsValid || report.Document is not ReplayPlanDocument)
            throw new ArgumentException(report.IsValid ? "ReplayPlanRequired" : report.Code);
        var entryPath = Path.GetFullPath(planPath);
        var planFile = report.Files.Values.SingleOrDefault(f => string.Equals(f.Path, entryPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            ?? report.Files.Values.Single(f => f.CopyJson()["kind"]?.GetValue<string>() == "replayPlan");
        var json = planFile.CopyJson();
        // The static validator already canonicalized symlinks/roots; select by the exact pinned
        // content identity from its retained set, never by rereading a mutable reference.
        var scenarioFile = report.Files.Values.First(f => f.Sha256 == json["scenario"]!["sha256"]!.GetValue<string>());
        var recordingFile = report.Files.Values.First(f => f.Sha256 == json["recording"]!["sha256"]!.GetValue<string>());
        return new(planFile, scenarioFile, recordingFile, options, catalog);
    }

    public ScenarioDocument CopyScenario() => scenario with
    {
        Goal = scenario.Goal with { Success = Clone(scenario.Goal.Success), Failure = Clone(scenario.Goal.Failure) },
        Checkpoints = scenario.Checkpoints?.Select(point => point with { Condition = (JsonObject)point.Condition.DeepClone() }).ToArray(),
        Constraints = scenario.Constraints with { AllowedActionIds = scenario.Constraints.AllowedActionIds?.ToArray() }, Setup = Clone(scenario.Setup)
    };
    public JsonObject CopyRecording() => (JsonObject)recording.DeepClone();
    internal int BatchEnd(int start) => Math.Min(start + 1000,
        Checkpoints.Select(point => point.BeforeStep).FirstOrDefault(step => step > start, StepCount));
    internal IEnumerable<Core.ReplayBatch> Batches(TimeSpan timeout)
    {
        for (var start = 0; start < StepCount;)
        {
            var end = BatchEnd(start);
            yield return Batch(start, end, timeout);
            start = end;
        }
    }
    internal SegmentWindow RealtimeSegment(int start, int end)
    {
        var steps = recording["steps"]!.AsArray();
        if (steps[start]!["action"]!.GetValue<string>() != "game_input") return default;
        long origin = start == 0 ? 0 : ReadOffset(steps[start - 1]!);
        return SegmentWindow.FromOffsets(ReadOffset(steps[start]!) - origin, ReadOffset(steps[end - 1]!) - origin);
    }
    internal Core.ReplayBatch Batch(int start, int end, TimeSpan timeout)
    {
        var steps = recording["steps"]!.AsArray();
        var json = new JsonObject { ["schemaVersion"] = recording["schemaVersion"]!.DeepClone(),
            ["steps"] = new JsonArray(Enumerable.Range(start, end - start).Select(i => steps[i]!.DeepClone()).ToArray()) };
        return new(start, end - start, json.ToJsonString(), Timing, start == 0 ? 0 : ReadOffset(steps[start - 1]!), timeout);
    }
    private static long ReadOffset(JsonNode step) => Core.ReplayBatch.ReadOffset(step);
    private static JsonObject? Clone(JsonObject? node) => node is null ? null : (JsonObject)node.DeepClone();
}
