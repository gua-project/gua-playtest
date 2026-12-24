using System.Text.Json.Nodes;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Conditions;

namespace Gua.Playtest.Runner.Exploration;

public enum MetricDirection { Minimize, Maximize }

/// <summary>Stable configuration identity, never a resolved Runtime ID. Private host input, not Planner feedback.</summary>
public sealed record MilestoneDefinition(string Id, PreparedCondition Condition);

public sealed class MetricDefinition
{
    public string Id { get; }
    public MetricDirection Direction { get; }
    public double MinImprovement { get; }
    public string ReadJson { get; }
    internal PreparedAssertion Validator { get; }
    public MetricDefinition(string id, JsonObject read, MetricDirection direction, double minImprovement,
        AssertionOptions options)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128 || !Enum.IsDefined(direction) ||
            !double.IsFinite(minImprovement) || minImprovement <= 0)
            throw new ArgumentException("ProgressDefinitionInvalid");
        var type = read["valueType"]?["type"]?.GetValue<string>();
        if (type is not ("integer" or "number")) throw new ArgumentException("MetricTypeInvalid");
        Id = id; Direction = direction; MinImprovement = minImprovement; ReadJson = read.ToJsonString();
        Validator = PreparedAssertion.Create(new JsonObject
        {
            ["kind"] = "assertion", ["quantifier"] = "one", ["operator"] = "equals",
            ["read"] = read.DeepClone(), ["expected"] = new JsonObject { ["type"] = type, ["value"] = 0 }
        }, options);
    }
}

public sealed class ProgressDefinitions
{
    public IReadOnlyList<MilestoneDefinition> Milestones { get; }
    public IReadOnlyList<MetricDefinition> Metrics { get; }
    /// <summary>All Scenario conditions in display order. Only the opted-in subset belongs to Milestones.</summary>
    public IReadOnlyList<MilestoneDefinition> Checkpoints { get; private init; } = [];
    /// <summary>Bind optional private metrics without losing the shared Scenario checkpoint sessions.</summary>
    public ProgressDefinitions WithMetrics(IEnumerable<MetricDefinition> metrics)
        => new(Milestones, Metrics.Concat(metrics)) { Checkpoints = Checkpoints };
    /// <summary>Private definitions only. The host still owns read authorization and observation coverage.</summary>
    public static ProgressDefinitions FromScenarioCheckpoints(ScenarioDocument scenario, AssertionOptions options,
        EnumCatalogSnapshot? catalog = null)
    {
        var points = scenario.Checkpoints ?? [];
        if (points.Length > 100 || points.Any(p => p is null || string.IsNullOrWhiteSpace(p.Id) ||
                p.Id.Length > 128 || p.Condition is null) ||
            points.Select(p => p.Id).Distinct(StringComparer.Ordinal).Count() != points.Length)
            throw new ArgumentException("CheckpointDefinitionInvalid");
        var all = points.Select(p => new MilestoneDefinition(p.Id, PreparedCondition.Create(p.Condition, options, catalog))).ToArray();
        return new(all.Where((_, index) => points[index].UseForStagnation), []) { Checkpoints = Array.AsReadOnly(all) };
    }

    public ProgressDefinitions(IEnumerable<MilestoneDefinition> milestones, IEnumerable<MetricDefinition> metrics)
    {
        var m = milestones.ToArray(); var n = metrics.ToArray();
        if (m.Length + n.Length > 1000 || m.Any(x => x is null || x.Condition is null ||
                string.IsNullOrWhiteSpace(x.Id) || x.Id.Length > 128) || n.Any(x => x is null) ||
            m.Select(x => x.Id).Concat(n.Select(x => x.Id)).Distinct(StringComparer.Ordinal).Count() != m.Length + n.Length)
            throw new ArgumentException("ProgressDefinitionInvalid");
        Milestones = Array.AsReadOnly(m); Metrics = Array.AsReadOnly(n);
    }
}

/// <summary>Every private read belongs to this capture boundary. Missing entries remain Unknown.
/// A comparable situation is a host-certified semantic projection; exclude volatile revision/frame/animation
/// and replaceable runtime IDs. Null means no valid comparison, not an empty situation.</summary>
public sealed record ProgressObservation(TimeSpan CapturedAt,
    IReadOnlyDictionary<string, ConditionObservationUnit> Milestones,
    IReadOnlyDictionary<string, ConditionLeafObservation> Metrics,
    JsonObject? ComparableSituation = null);

public enum ExplorePhase { Exploring, SuspectedStall, Recovering }
public enum StallSignal { None, ProgressNotUpdated, ComparableRepetition, PlannerReported }
public sealed record ProgressSummary(bool Defined, bool Known, bool Improved, bool ObservationViolation,
    StallSignal Signal, ExplorePhase Phase);
