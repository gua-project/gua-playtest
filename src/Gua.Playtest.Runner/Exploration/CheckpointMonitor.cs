using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Exploration;

/// <summary>One history per Run, including Replay. Condition evaluation runs outside the publication
/// gate. Only the owner commits a completed unit, before the corresponding primary can freeze.</summary>
internal sealed class CheckpointMonitor(ProgressDefinitions definitions, int evidenceLimit)
{
    private sealed class Point(MilestoneDefinition definition, bool progress)
    {
        internal readonly bool Progress = progress;
        internal readonly MilestoneDefinition Definition = definition;
        internal ProgressTracker.MilestoneState? State;
        internal CheckpointReach? Initial;
        internal TimeSpan? First, Last;
        internal long Count, Missing, Unknown;
        internal bool Evaluated, Gap;
        internal EvaluationCode? LastUnknown;
        internal readonly List<CheckpointReach> History = [];

        internal CheckpointResult Result()
        {
            var status = Initial is not null ? CheckpointStatus.InitiallyReached :
                Count != 0 ? CheckpointStatus.Reached :
                !Evaluated ? CheckpointStatus.NotEvaluated :
                Unknown != 0 || Missing != 0 ? CheckpointStatus.Indeterminate : CheckpointStatus.NotReached;
            return new(Definition.Id, status, Initial, First, Last, Count, Array.AsReadOnly(History.ToArray()),
                Missing, Unknown, LastUnknown, Gap);
        }
    }

    private readonly Point[] points = definitions.Checkpoints.Select(p => new Point(p, definitions.Milestones.Contains(p))).ToArray();
    private int remaining = Math.Min(evidenceLimit, 1024);
    private long observations;
    private TimeSpan lastReach;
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

    internal readonly record struct Sample(ProgressTracker.MilestoneSample Value, bool Missing, bool Gap);

    internal Sample[] Evaluate(CheckpointObservation? observation, IClock clock, TimeSpan origin, TimeSpan at)
    {
        var samples = new Sample[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var unit = observation?.Units.GetValueOrDefault(point.Definition.Id)?.Condition;
            point.State ??= new(point.Definition, clock, origin);
            var value = point.State.Evaluate(unit, at);
            // A latched time condition can still be True during a cursor gap.
            var gap = unit?.Leaves.Values.Any(leaf => leaf?.Unavailable == EvaluationCode.Gap ||
                leaf?.Targets.Any(target => target is { ValueJson: null, Unavailable: EvaluationCode.Gap }) == true) == true;
            samples[i] = new(value, unit is null, gap);
        }
        return samples;
    }

    internal EvaluationError Commit(Sample[] samples, CheckpointObservation? observation, TimeSpan? realCapture,
        TimeSpan now, TimeSpan realOrigin, TimeSpan conditionElapsed, long actions, bool initial)
    {
        if (realCapture.HasValue) LastRealCapture = realCapture;
        // A late pair may predate the previous unpaired delivery, even with ordered
        // captures. Keep the timeline monotone and identify both confirmation times.
        var useConfirmationTime = realCapture is null || realCapture < lastReach;
        var confirmed = useConfirmationTime ? now : realCapture!.Value;
        var elapsed = confirmed - realOrigin;
        observations++;
        NextEvaluationAt = null;
        ProgressKnown = ProgressDefined;
        var error = EvaluationError.None;
        for (var i = 0; i < points.Length; i++)
        {
            var point = points[i];
            var sample = samples[i];
            var evaluation = sample.Value.Condition;
            var result = evaluation.Evaluation;
            if (evaluation.NextEvaluationAt is { } next && (NextEvaluationAt is null || next < NextEvaluationAt))
                NextEvaluationAt = next;
            if (result.Error == EvaluationError.InvalidConfiguration || error == EvaluationError.None) error = result.Error;
            point.Gap |= sample.Gap;
            if (sample.Missing) point.Missing++;
            else
            {
                point.Evaluated = true;
                if (result.Truth == TruthValue.Unknown) { point.Unknown++; point.LastUnknown = result.Code; }
            }
            if (point.Progress)
            {
                ProgressKnown &= !sample.Missing && result.Truth != TruthValue.Unknown;
                improved |= !initial && sample.Value.Improved;
            }
            if (!sample.Value.Arrived || sample.Missing) continue;
            var unit = observation!.Units[point.Definition.Id];
            lastReach = confirmed;
            var reach = new CheckpointReach(elapsed, conditionElapsed, useConfirmationTime, observations, actions == 0 ? null : actions,
                unit.TraceObservationIds, unit.TraceReferencesIncomplete);
            point.First ??= elapsed;
            point.Last = elapsed;
            if (initial) point.Initial = reach;
            else
            {
                point.Count++;
                if (remaining > 0) { point.History.Add(reach); remaining--; }
            }
        }
        missing |= !initial && !ProgressKnown;
        return error;
    }

    internal IReadOnlyList<CheckpointResult> Snapshot() => Array.AsReadOnly(points.Select(p => p.Result()).ToArray());
}
