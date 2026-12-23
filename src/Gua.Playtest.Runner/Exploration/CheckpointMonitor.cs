using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Exploration;

/// <summary>One history per Run, including Replay. Condition evaluation runs outside the publication
/// gate. The owner publishes completed trees individually with one shared capture boundary.</summary>
internal sealed class CheckpointMonitor(ProgressDefinitions definitions, int evidenceLimit)
{
    private sealed class Point(MilestoneDefinition definition, bool progress)
    {
        internal readonly bool Progress = progress;
        internal readonly MilestoneDefinition Definition = definition;
        internal ProgressTracker.MilestoneState? State;
        internal CheckpointReach? Initial;
        internal TimeSpan? First, Last;
        internal long Count, Missing, Unknown, OmittedLosses;
        internal long? GapGeneration;
        internal bool Evaluated, Gap;
        internal EvaluationCode? LastUnknown;
        internal readonly List<CheckpointReach> History = [];
        internal readonly List<CheckpointLoss> Losses = [];

        internal CheckpointResult Result()
        {
            var status = Initial is not null ? CheckpointStatus.InitiallyReached :
                Count != 0 ? CheckpointStatus.Reached :
                !Evaluated ? CheckpointStatus.NotEvaluated :
                Unknown != 0 || Missing != 0 || Gap ? CheckpointStatus.Indeterminate : CheckpointStatus.NotReached;
            return new(Definition.Id, status, Initial, First, Last, Count, Array.AsReadOnly(History.ToArray()),
                Missing, Unknown, LastUnknown, Gap, Array.AsReadOnly(Losses.ToArray()), OmittedLosses);
        }
    }

    private readonly Point[] points = definitions.Checkpoints.Select(p => new Point(p, definitions.Milestones.Contains(p))).ToArray();
    private int remaining = Math.Min(evidenceLimit, 1024);
    private int remainingLosses = Math.Min(evidenceLimit, 1024);
    private long observations;
    private TimeSpan lastEvidence;
    private bool improved, missing;
    internal ProgressDefinitions Definitions => definitions;
    internal bool ProgressDefined => definitions.Milestones.Count != 0;
    internal bool ProgressKnown { get; private set; }
    internal TimeSpan? NextEvaluationAt { get; private set; }
    internal TimeSpan? LastRealCapture { get; private set; }

    internal (bool Improved, bool Missing) TakeProgress()
    {
        var result = (improved, missing);
        improved = missing = false;
        return result;
    }

    internal readonly record struct Capture(TimeSpan Confirmed, TimeSpan Elapsed, TimeSpan ConditionElapsed,
        bool UsesConfirmationTime, long Number, (long? Number, bool Incomplete) PreviousAction, bool Initial);

    internal Capture BeginCapture(TimeSpan? realCapture, TimeSpan now, TimeSpan realOrigin,
        TimeSpan conditionElapsed, (long? Number, bool Incomplete) previousAction, bool initial)
    {
        if (realCapture.HasValue) LastRealCapture = realCapture;
        // A late pair may predate the previous unpaired delivery, even with ordered
        // captures. Keep the timeline monotone and identify both confirmation times.
        var useConfirmationTime = realCapture is null || realCapture < lastEvidence;
        var confirmed = useConfirmationTime ? now : realCapture!.Value;
        NextEvaluationAt = null;
        ProgressKnown = ProgressDefined;
        return new(confirmed, confirmed - realOrigin, conditionElapsed, useConfirmationTime,
            ++observations, previousAction, initial);
    }

    internal readonly record struct Sample(int Index, CheckpointUnit? Unit, ProgressTracker.MilestoneSample Value, bool Gap);

    // Yield each completed tree before starting the next, potentially slow, comparison.
    internal IEnumerable<Sample> Evaluate(CheckpointObservation? observation, IClock clock, TimeSpan origin, TimeSpan at)
    {
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var unit = observation?.Units.GetValueOrDefault(point.Definition.Id);
            point.State ??= new(point.Definition, clock, origin);
            var value = point.State.Evaluate(unit?.Condition, at);
            // A latched time condition can still be True during a cursor gap.
            var gap = unit?.Condition.Leaves.Values.Any(leaf => leaf?.Unavailable == EvaluationCode.Gap ||
                leaf?.Targets.Any(target => target is { ValueJson: null, Unavailable: EvaluationCode.Gap }) == true) == true;
            yield return new(i, unit, value, gap);
        }
    }

    internal void Commit(Capture capture, Sample sample)
    {
        var point = points[sample.Index];
        var evaluation = sample.Value.Condition;
        var result = evaluation.Evaluation;
        if (evaluation.NextEvaluationAt is { } next && (NextEvaluationAt is null || next < NextEvaluationAt))
            NextEvaluationAt = next;
        var unit = sample.Unit;
        var gap = sample.Gap || unit is not null && point.GapGeneration is { } previous && unit.GapGeneration != previous;
        if (unit is not null) point.GapGeneration = unit.GapGeneration;
        point.Gap |= gap;
        EvaluationCode? unknown = unit is not null && result.Truth == TruthValue.Unknown ? result.Code : null;
        var lost = unit is null || gap || unknown.HasValue;
        if (lost)
        {
            lastEvidence = capture.Confirmed;
            if (remainingLosses == 0) point.OmittedLosses++;
            else
            {
                point.Losses.Add(new(capture.Elapsed, capture.ConditionElapsed, capture.UsesConfirmationTime,
                    capture.Number, unit is null, gap, unknown));
                remainingLosses--;
            }
        }
        if (unit is null) point.Missing++;
        else
        {
            point.Evaluated = true;
            if (unknown.HasValue) { point.Unknown++; point.LastUnknown = unknown; }
        }
        if (point.Progress)
        {
            ProgressKnown &= !lost;
            missing |= !capture.Initial && lost;
            improved |= !capture.Initial && sample.Value.Improved;
        }
        if (!sample.Value.Arrived || unit is null) return;
        lastEvidence = capture.Confirmed;
        var reach = new CheckpointReach(capture.Elapsed, capture.ConditionElapsed, capture.UsesConfirmationTime,
            capture.Number, capture.PreviousAction.Number, unit.TraceObservationIds, unit.TraceReferencesIncomplete)
            { ActionReferenceIncomplete = capture.PreviousAction.Incomplete };
        point.First ??= capture.Elapsed;
        point.Last = capture.Elapsed;
        if (capture.Initial) point.Initial = reach;
        else
        {
            point.Count++;
            if (remaining > 0) { point.History.Add(reach); remaining--; }
        }
    }

    internal IReadOnlyList<CheckpointResult> Snapshot() => Array.AsReadOnly(points.Select(p => p.Result()).ToArray());
}
