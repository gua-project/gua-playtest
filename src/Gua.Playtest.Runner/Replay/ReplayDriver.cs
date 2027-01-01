using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Runner.Replay;

/// <summary>Composes Replay with the existing execution owner, preparation certificate,
/// arbitration and cleanup. No Planner, route repair, snapshot restore or input scheduler.</summary>
public sealed class ReplayDriver
{
    private int used, dispatched, completed, checkpoints;
    private bool planCompleted;
    public async ValueTask<ReplayOutcome> ExecuteAsync(ResolvedReplay replay, RunLimits limits,
        IClock realClock, IClock conditionClock, OwnedCleanup cleanup, IReplayPlayback playback,
        Func<RunSession, OwnedCleanup, CancellationToken, ValueTask<ReplayPreparedHost>> prepare,
        CancellationToken cancellationToken = default,
        Func<RunSnapshot, CancellationToken, ValueTask<bool>>? confirmPrimary = null,
        Artifacts.RunArtifactStore? trialStore = null)
    {
        ArgumentNullException.ThrowIfNull(replay); ArgumentNullException.ThrowIfNull(playback);
        ArgumentNullException.ThrowIfNull(prepare);
        if (Interlocked.Exchange(ref used, 1) != 0) throw new InvalidOperationException("ReplayAlreadyUsed");
        var scenario = replay.CopyScenario();
        // A zero Scenario ceiling is enforced below before any action approval,
        // including an omitted onGoal plan; it must never be increased by composition.
        if ((scenario.Constraints.MaxActions != 0 && limits.MaxActions > scenario.Constraints.MaxActions) || limits.MaxDuration.TotalMilliseconds > scenario.Constraints.MaxDurationMilliseconds)
            throw new ArgumentException("ReplayLimitsMismatch");
        var run = new RunSession(limits, realClock, conditionClock, replay.Success, replay.Failure, replay.Completion, replay.ScenarioProgress);
        trialStore?.BindReplay(replay);
        IReplayObservationFeed? feed = null;
        RunSession.ApprovedOperation? active = null;
        var checkpointReady = false;
        void RegisterPoint(RunSession owner, TimeSpan timeout)
        {
            active = owner.ApproveObservation(Min(timeout, limits.WaitTimeout))
                ?? throw Failure(RunReason.WaitExpired, RunOrigin.Condition);
            checkpointReady = true;
        }
        var outcome = await RunExecutor.ExecuteAsync(run, realClock, cleanup, async (owner, owned, token) =>
        {
            var prepared = await prepare(owner, owned, token).ConfigureAwait(false);
            feed = prepared.Host.Feed as IReplayObservationFeed
                ?? throw Failure(RunReason.InvalidContract, RunOrigin.Contract, RunPhase.Preparation);
            if (replay.Initial is { } initial)
            {
                if (prepared.Initial is null) throw Failure(RunReason.ObservationContractViolation, RunOrigin.Contract, RunPhase.Preparation);
                var result = initial.Start(owner.AuthoritativeConditionClock, prepared.Host.Boundary.InitialObservation.CapturedAt)
                    .EvaluateAt(prepared.Initial, prepared.Host.Boundary.InitialObservation.CapturedAt);
                if (result.Evaluation.Error != EvaluationError.None) throw Failure(RunReason.ObservationContractViolation, RunOrigin.Contract, RunPhase.Preparation);
                if (result.Evaluation.Truth != TruthValue.True) throw Failure(RunReason.GoalImpossible, RunOrigin.Condition, RunPhase.Preparation);
            }
            return prepared.Host.Boundary;
        }, async (owner, token) =>
        {
            var cursor = 0;
            try
            {
                while (owner.Primary is null)
                {
                    var points = replay.Checkpoints.Where(p => p.BeforeStep == cursor).ToArray();
                    for (var pointIndex = 0; pointIndex < points.Length; pointIndex++)
                    {
                        var point = points[pointIndex];
                        if (!checkpointReady) { active?.Complete(); RegisterPoint(owner, point.Timeout); }
                        checkpointReady = false;
                        var pointOperation = active!;
                        var nextPoint = pointIndex + 1;
                        var handedOff = false;
                        if (!await CheckpointAsync(owner, feed!, point.Condition, pointOperation, point.Timeout, token, () =>
                        {
                            if (handedOff || !pointOperation.ResultConfirmed || nextPoint == points.Length) return;
                            handedOff = true;
                            pointOperation.Complete(); RegisterPoint(owner, points[nextPoint].Timeout);
                        }).ConfigureAwait(false)) return false;
                        checkpoints++;
                        if (!checkpointReady) { pointOperation.Complete(); active = null; }
                        if (cursor == replay.StepCount && nextPoint == points.Length) planCompleted = true;
                        if (owner.Primary is not null) return false;
                    }
                    if (cursor == replay.StepCount)
                    {
                        // Keep the final approved opportunity open through final checkpoints and
                        // finite Goal observation, even when the last action closed new approvals.
                        planCompleted = true;
                        if (!owner.GoalVerified && replay.Success is not null)
                        {
                            active?.Complete(); active = owner.ApproveObservation(limits.WaitTimeout);
                            if (active is not null)
                            {
                                var reached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                                await RunMonitor.AwaitAsync(owner, realClock, conditionClock, new GoalFeed(feed!, owner, reached),
                                    waitToken => new ValueTask<bool>(reached.Task.WaitAsync(waitToken)), _ => [], token,
                                    _ => active.ConfirmResult()).ConfigureAwait(false);
                            }
                        }
                        active?.Complete();
                        return true;
                    }
                    active?.Complete(); active = null;
                    // At most 1000 requests per Gua segment. Coverage remains contiguous and ordered.
                    var end = replay.BatchEnd(cursor);
                    // Every preceding step dispatched exactly once. An indivisible
                    // range can exceed the remaining budget even when it is nonzero.
                    if (end > Math.Min(scenario.Constraints.MaxActions, limits.MaxActions))
                        throw Failure(RunReason.ActionsExhausted, RunOrigin.Budget);
                    // Gua validates real-time leases against this window, so even
                    // the first compatibility check must use the effective ceiling.
                    var remaining = owner.RunningOrigin!.Value + limits.MaxDuration - owner.ReadAuthoritativeReal();
                    if (remaining <= TimeSpan.Zero) throw Failure(RunReason.MaxDuration, RunOrigin.Clock);
                    var batch = replay.Batch(cursor, end, Min(remaining, Min(limits.ActionTimeout, limits.WaitTimeout)));
                    var (simulation, cleanupTimeout) = CheckPlayback(playback, batch, true, token, cancellationToken);
                    // Replay gets its clock from playback. Reserve real cleanup time
                    // for simulation even when the Run has no Planner time boundary.
                    var segment = simulation ? SegmentWindow.Stepped(cleanupTimeout) : replay.RealtimeSegment(cursor, end);
                    if (!simulation) segment = new(segment.Duration + cleanupTimeout, segment.AfterFirstInput + cleanupTimeout);
                    active = owner.ApproveReplay(batch.Count, limits.WaitTimeout, segment);
                    if (active is null)
                    {
                        // Approval can close while the host is checking the batch.
                        // Arbitrate the deadline, cancellation or queued evidence
                        // before a bare incomplete return becomes a Runner failure.
                        owner.Evaluate(cancelled: cancellationToken.IsCancellationRequested);
                        return false;
                    }
                    var batchOperation = active;
                    if (cleanupTimeout > TimeSpan.Zero && batchOperation.ResultWindow < batch.Timeout)
                    {
                        // The Run limit can be stricter than the configured action limit.
                        // Keep Gua's execution and cleanup budgets inside the granted window.
                        batch = batch with { Timeout = batchOperation.ResultWindow };
                        if (CheckPlayback(playback, batch, false, token, cancellationToken) != (simulation, cleanupTimeout))
                            throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
                    }
                    if (batchOperation.DiagnosticClock.Before != 0)
                    {
                        RuntimeTiming.MarkAt(owner, "replay.approval.before", batchOperation.DiagnosticClock.Before,
                            batchOperation.DiagnosticClock.Elapsed, batchOperation.ResultDeadline.Ticks);
                        RuntimeTiming.MarkAt(owner, "replay.approval.after", batchOperation.DiagnosticClock.After,
                            batchOperation.DiagnosticClock.Elapsed, batchOperation.ResultDeadline.Ticks);
                    }
                    var pendingPoint = false;
                    using var calls = new ReplayCalls(owner, batchOperation, () => playback.Check(batch, starting: false),
                        () => dispatched++, count => completed = batch.BeforeStep + count);
                    var pump = new PumpFeed(feed!, calls, owner, () =>
                    {
                        if (!pendingPoint) return;
                        pendingPoint = false;
                        batchOperation.Complete();
                        RegisterPoint(owner, replay.Checkpoints.First(p => p.BeforeStep == end).Timeout);
                    });
                    var result = await RunMonitor.AwaitAsync(owner, realClock, conditionClock, pump,
                        workToken => PlayAsync(playback, batch, calls, workToken, cancellationToken), receipt => ReceiptEvents(receipt, batch.Count, calls,
                            batchOperation.Actions!.Deliveries.Count(x => x is DeliveryState.Sent or DeliveryState.Uncertain), batchOperation.DispatchClosedByGoal), token,
                        receipt =>
                        {
                            if (receipt?.OriginalException is { } exception) owner.RecordException(exception);
                            if (receipt is not null && receipt.CompletedSteps == batchOperation.Actions!.Deliveries.Count(x => x is DeliveryState.Sent or DeliveryState.Uncertain)
                                && receipt.Status != ReplayReceiptStatus.Unconfirmed)
                            {
                                batchOperation.ConfirmResult();
                                pendingPoint = batchOperation.ResultConfirmed && receipt.Status == ReplayReceiptStatus.Succeeded && receipt.NeutralConfirmed &&
                                    receipt.CompletedSteps == batch.Count && replay.Checkpoints.Any(p => p.BeforeStep == end);
                            }
                        }).ConfigureAwait(false);
                    if (batchOperation.ResultConfirmed && result.Value is { } received &&
                        received.CompletedSteps >= calls.ConfirmedCount && received.CompletedSteps <= batch.Count &&
                        received.CompletedSteps <= batchOperation.Actions!.Deliveries.Count(x => x is DeliveryState.Sent or DeliveryState.Uncertain))
                        completed = batch.BeforeStep + received.CompletedSteps;
                    if (result.Value is { Status: ReplayReceiptStatus.Succeeded, NeutralConfirmed: true } settled && batchOperation.ResultConfirmed)
                    {
                        cursor += settled.CompletedSteps;
                        if (cursor == replay.StepCount && !replay.Checkpoints.Any(p => p.BeforeStep == cursor)) planCompleted = true;
                    }
                    if (!result.Completed || result.Value?.Status != ReplayReceiptStatus.Succeeded || !batchOperation.ResultConfirmed) return false;
                    cursor = end;
                    if (cursor < replay.StepCount && !replay.Checkpoints.Any(p => p.BeforeStep == cursor))
                    { active.Complete(); active = null; }
                }
                return false;
            }
            finally { active?.Complete(); }
        }, cancellationToken, confirmPrimary, owner =>
        {
            var first = replay.Checkpoints.FirstOrDefault(p => p.BeforeStep == 0);
            if (first.Condition is not null) RegisterPoint(owner, first.Timeout);
        }).ConfigureAwait(false);
        // Initial onGoal may finish before the execution callback runs.
        if (outcome.Primary.Status == ResultStatus.Passed && replay.StepCount == 0 && replay.Checkpoints.Count == 0)
            planCompleted = true;
        return new(outcome, new(replay.StepCount, dispatched, completed, checkpoints, planCompleted,
            outcome.Primary.Status == ResultStatus.Passed && !planCompleted ? dispatched : null, run.GoalVerified), replay, trialStore?.RunId);
    }

    internal static void RequireApproval(ReplayCheck check)
    {
        if (check != ReplayCheck.Approved)
            throw Refusal(check);
    }

    internal static RunFailureException Refusal(ReplayCheck check, Exception? error = null) =>
        new(new(RunReason.ActionFailed, RunPhase.Execution,
            check == ReplayCheck.InsufficientTime ? RunOrigin.Budget : RunOrigin.Host), error);

    private static (bool Simulation, TimeSpan Cleanup) CheckPlayback(IReplayPlayback playback, ReplayBatch batch,
        bool starting, CancellationToken token, CancellationToken caller)
    {
        try
        {
            RequireApproval(playback.Check(batch, starting));
            var cleanup = playback.CleanupTimeout;
            if (cleanup < TimeSpan.Zero) throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
            if (cleanup >= batch.Timeout) throw Failure(RunReason.ActionFailed, RunOrigin.Budget);
            return (playback.UsesSimulationClock, cleanup);
        }
        catch (RunFailureException) { throw; }
        catch (OperationCanceledException interrupted) when (token.IsCancellationRequested &&
            (interrupted.CancellationToken == token || caller.IsCancellationRequested && interrupted.CancellationToken == caller))
        { throw; }
        catch (Exception exception)
        { throw new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception); }
    }

    private static async ValueTask<ReplayReceipt> PlayAsync(IReplayPlayback playback, ReplayBatch batch, IReplayCalls calls,
        CancellationToken workToken, CancellationToken callerToken)
    {
        try { return await playback.PlayAsync(batch, calls, workToken).ConfigureAwait(false); }
        catch (RunFailureException) { throw; }
        catch (OperationCanceledException interrupted) when (workToken.IsCancellationRequested && interrupted.CancellationToken == workToken)
        { throw; }
        catch (OperationCanceledException interrupted) when (workToken.IsCancellationRequested && callerToken.IsCancellationRequested && interrupted.CancellationToken == callerToken)
        { throw new OperationCanceledException("ReplayPlaybackInterrupted", interrupted, workToken); }
        catch (Exception exception)
        { throw new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception); }
    }

    internal static IReadOnlyList<RunEvent> ReceiptEvents(ReplayReceipt? receipt, int count, ReplayCalls calls, int actual, bool goalClosed)
    {
        if (receipt is null || !Enum.IsDefined(receipt.Status) || receipt.CompletedSteps < calls.ConfirmedCount || receipt.CompletedSteps > count || receipt.CompletedSteps > actual ||
            receipt.Status == ReplayReceiptStatus.Succeeded && (receipt.TimingViolation || receipt.CompletedSteps != (goalClosed ? actual : count)))
            return [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)];
        if (receipt.TimingViolation)
        {
            var late = new RunEvent(RunReason.ReplayTimingViolation, RunPhase.Execution, RunOrigin.Clock);
            return receipt.Status == ReplayReceiptStatus.Unconfirmed
                ? [new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host), late] : [late];
        }
        if (receipt.Status == ReplayReceiptStatus.Unconfirmed) return [new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host)];
        // A neutral, unsent failure can be the scheduler's reply to our own refusal.
        // Adding a second Host failure in the same evaluation would outrank its actual cause.
        if (calls.InitialTimingRefused && actual == 0 && receipt.NeutralConfirmed && receipt.Status == ReplayReceiptStatus.Failed) return [];
        if (receipt.Status == ReplayReceiptStatus.Failed || !receipt.NeutralConfirmed) return [new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host)];
        return [];
    }

    private static async ValueTask<bool> CheckpointAsync(RunSession run, IReplayObservationFeed feed,
        PreparedCondition condition, RunSession.ApprovedOperation operation, TimeSpan timeout, CancellationToken token, Action beforeCapture)
    {
        var session = condition.Start(run.AuthoritativeConditionClock);
        var completion = new TaskCompletionSource<IReadOnlyList<RunEvent>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var boundary = Min(run.AuthoritativeRealClock.Elapsed + timeout, operation.Deadline);
        var checkpointFeed = new CheckpointFeed(feed, run, condition, session, completion, boundary, beforeCapture);
        var result = await RunMonitor.AwaitAsync(run, run.AuthoritativeRealClock, run.AuthoritativeConditionClock, checkpointFeed,
            waitToken => new ValueTask<IReadOnlyList<RunEvent>>(completion.Task.WaitAsync(waitToken)), events => events, token,
            events => { if (events.Count == 0) operation.ConfirmResult(); }).ConfigureAwait(false);
        return operation.ResultConfirmed && completion.Task.IsCompletedSuccessfully && completion.Task.Result.Count == 0 &&
            (result.Completed || run.Primary?.Status == ResultStatus.Passed);
    }
    private sealed class CheckpointFeed(IReplayObservationFeed feed, RunSession run, PreparedCondition condition, ConditionSession session,
        TaskCompletionSource<IReadOnlyList<RunEvent>> completion, TimeSpan deadline, Action beforeCapture) : IRunObservationFeed, IRunConditionSchedule
    {
        private TimeSpan? next;
        public TimeSpan? NextConditionEvaluationAt => next;
        public async ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            beforeCapture();
            ReplayObservation unit;
            try
            {
                unit = await FiniteOperation.RunUntilAsync(run.AuthoritativeRealClock, deadline,
                    captureToken => feed.CaptureAsync(condition, captureToken), token, run.PostException).ConfigureAwait(false);
            }
            catch (Exception exception) when (FiniteOperation.IsDeadline(exception))
            {
                throw new RunFailureException(new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Condition), exception);
            }
            ConditionEvaluation evaluated;
            try
            {
                if (unit?.Run is null || unit.Checkpoint is null) throw new ArgumentException("ReplayObservationMissing");
                evaluated = session.EvaluateAt(unit.Checkpoint, unit.Run.CapturedAt);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            {
                throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), exception);
            }
            next = evaluated.NextEvaluationAt;
            IReadOnlyList<RunEvent>? events = evaluated.Evaluation.Error != EvaluationError.None
                ? [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)]
                : evaluated.Evaluation.Truth == TruthValue.True ? []
                : evaluated.Completion == ConditionCompletion.Expired || run.AuthoritativeRealClock.Elapsed >= deadline
                    ? [new(RunReason.WaitExpired, RunPhase.Execution, RunOrigin.Condition)] : null;
            if (events is not null)
            {
                // Private checkpoint validation belongs to this same captured unit. Post its
                // terminal evidence before OnGoal can arbitrate, independent of task delivery.
                foreach (var evidence in events) run.PostProviderException(new RunFailureException(evidence));
                completion.TrySetResult(events);
            }
            return unit.Run;
        }
        public ValueTask WaitForChangeAsync(CancellationToken token) => WaitAnyAsync(run, token,
            feed.WaitForChangeAsync,
            cancellation => DelayValidatedAsync(run.AuthoritativeRealClock, deadline, cancellation));
    }
    private static async ValueTask DelayValidatedAsync(IClock clock, TimeSpan target, CancellationToken token)
    {
        await clock.DelayAsync(Positive(target - clock.Elapsed), token).ConfigureAwait(false);
        if (clock.Elapsed >= target) return;
        await FiniteOperation.DelayIndependentAsync(target - clock.Elapsed, token).ConfigureAwait(false);
        if (clock.Elapsed < target) throw new ClockProviderException();
    }
    private sealed class GoalFeed(IRunObservationFeed feed, RunSession run, TaskCompletionSource<bool> reached) : IRunObservationFeed
    {
        public ValueTask<RunObservation> CaptureAsync(CancellationToken token) => feed.CaptureAsync(token);
        public ValueTask WaitForChangeAsync(CancellationToken token)
        {
            if (!run.GoalVerified) return feed.WaitForChangeAsync(token);
            reached.TrySetResult(true); return ValueTask.CompletedTask;
        }
    }
    internal sealed class PumpFeed(IRunObservationFeed feed, ReplayCalls calls, RunSession run, Action beforeCapture) : IRunObservationFeed
    {
        public async ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            beforeCapture();
            calls.Pump(token);
            await calls.ObservationReady.WaitAsync(token).ConfigureAwait(false);
            return await feed.CaptureAsync(token).ConfigureAwait(false);
        }
        public ValueTask WaitForChangeAsync(CancellationToken token) => WaitAnyAsync(run, token, feed.WaitForChangeAsync, calls.WaitAsync);
    }
    private static async ValueTask WaitAnyAsync(RunSession run, CancellationToken token, params Func<CancellationToken, ValueTask>[] waits)
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token);
        var tasks = new List<Task>(waits.Length);
        try
        {
            foreach (var wait in waits) tasks.Add(wait(cancelled.Token).AsTask());
            await (await Task.WhenAny(tasks).ConfigureAwait(false)).ConfigureAwait(false);
        }
        finally
        {
            // Faults already present at the wake boundary are authoritative monitoring
            // failures. Faults caused only by cancellation of obsolete waits stay diagnostics.
            var failed = tasks.Where(task => task.IsFaulted).ToHashSet();
            foreach (var task in failed)
                foreach (var exception in task.Exception!.InnerExceptions)
                    run.PostProviderException(exception is RunFailureException ? exception :
                        new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception));
            FiniteOperation.CancelSafely(cancelled, run.PostException);
            foreach (var task in tasks.Where(task => !failed.Contains(task)))
                _ = task.ContinueWith(fault =>
                {
                    foreach (var exception in fault.Exception!.InnerExceptions) run.PostProviderException(exception);
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
    private static TimeSpan Positive(TimeSpan value) => value > TimeSpan.Zero ? value : TimeSpan.Zero;
    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
    private static RunFailureException Failure(RunReason reason, RunOrigin origin, RunPhase phase = RunPhase.Execution)
        => new(new(reason, phase, origin));
}
