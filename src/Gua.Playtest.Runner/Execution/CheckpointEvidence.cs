using System.Collections.ObjectModel;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Runner.Conditions;

namespace Gua.Playtest.Runner.Execution;

/// <summary>One private condition tree and its own Game State references, in leaf order.</summary>
public sealed class CheckpointUnit
{
    public string Id { get; }
    public ConditionObservationUnit Condition { get; }
    public IReadOnlyList<string> TraceObservationIds { get; }
    public bool TraceReferencesIncomplete { get; }
    /// <summary>Provider's gap counter for this tree. A changed generation reports
    /// loss even if the original capture was superseded before delivery.</summary>
    public long GapGeneration { get; init; }

    public CheckpointUnit(string id, ConditionObservationUnit condition, IEnumerable<string?>? traceObservationIds = null)
    {
        Id = id;
        Condition = condition ?? throw new ArgumentNullException(nameof(condition));
        const int maxReferences = 16;
        var ids = (traceObservationIds ?? []).Take(maxReferences + 1).ToArray();
        var retained = ids.Take(maxReferences).Where(id => id is { Length: > 0 and <= 128 }).Cast<string>().ToArray();
        TraceObservationIds = Array.AsReadOnly(retained);
        TraceReferencesIncomplete = retained.Length == 0 || retained.Length != ids.Length || ids.Length < condition.Leaves.Count;
    }
}

/// <summary>Private, tree-local maps for the same boundary as RunObservation.
/// A separate clock needs its own paired timestamp.</summary>
public sealed class CheckpointObservation
{
    public IReadOnlyDictionary<string, CheckpointUnit> Units { get; }
    public TimeSpan? RealCapturedAt { get; }

    public CheckpointObservation(IEnumerable<CheckpointUnit> units, TimeSpan? realCapturedAt = null)
    {
        var copy = units.Take(101).ToDictionary(unit => unit.Id, StringComparer.Ordinal);
        if (copy.Count > 100) throw new ArgumentException("CheckpointObservationLimit");
        Units = new ReadOnlyDictionary<string, CheckpointUnit>(copy);
        RealCapturedAt = realCapturedAt;
    }
}

public enum CheckpointStatus { NotEvaluated, Indeterminate, NotReached, InitiallyReached, Reached }

/// <summary>One-based Run-local capture and dispatch ordinals. Dispatch does not imply application.
/// For missing real timestamps or pairs older than a prior unpaired confirmation,
/// RunElapsed is the owner confirmation time.</summary>
public sealed record CheckpointReach(TimeSpan RunElapsed, TimeSpan ConditionElapsed, bool UsesConfirmationTime,
    long ObservationNumber, long? PreviousActionNumber, IReadOnlyList<string> TraceObservationIds,
    bool TraceReferencesIncomplete)
{
    /// <summary>The previous attempt could not be identified at the source capture time.</summary>
    public bool ActionReferenceIncomplete { get; init; }
}

/// <summary>When a loss was observed. A resubscription may only become known at the next
/// accepted unit. No inference is made about an unseen event's exact time or value.</summary>
public sealed record CheckpointLoss(TimeSpan RunElapsed, TimeSpan ConditionElapsed, bool UsesConfirmationTime,
    long ObservationNumber, bool Missing, bool Gap, EvaluationCode? UnknownCode);

/// <summary>Immutable private Run evidence, in Scenario definition order. Initial is outside the
/// runtime count and history budget. First/last include Initial and survive history truncation.</summary>
public sealed record CheckpointResult(string Id, CheckpointStatus Status, CheckpointReach? Initial,
    TimeSpan? FirstConfirmedAt, TimeSpan? LastConfirmedAt, long ReachCount, IReadOnlyList<CheckpointReach> Reaches,
    long MissingSamples, long UnknownSamples, EvaluationCode? LastUnknownCode, bool HadGap,
    IReadOnlyList<CheckpointLoss> Losses, long OmittedLosses)
{
    public bool InitiallyReached => Initial is not null;
    public long OmittedReaches => ReachCount - Reaches.Count;
    public bool HistoryTruncated => OmittedReaches != 0;
    public bool LossHistoryTruncated => OmittedLosses != 0;
}
