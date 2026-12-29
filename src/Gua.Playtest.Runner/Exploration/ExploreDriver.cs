using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Planning;

namespace Gua.Playtest.Runner.Exploration;

/// <summary>Running-only Explore orchestration, composed inside RunExecutor's execute callback.
/// Preparation, primary arbitration, budgets, approved dispatch and final cleanup remain their existing owners.</summary>
public static class ExploreDriver
{
    private sealed record State(ProgressDefinitions Definitions, ResourceLimits Limits, ProgressTracker Tracker)
    { public bool InputCleanupRegistered; }
    private static readonly ConditionalWeakTable<RunSession, State> States = new();

    private sealed class Feed(IExploreObservationFeed source, RunSession run,
        Action<ProgressObservation> validateProgress, Func<TimeSpan?> nextProgressEvaluation) : IRunObservationFeed, IRunConditionSchedule
    {
        private ExploreObservation? pending;
        private readonly object sync = new();
        public ExploreObservation? Latest;
        public ExploreCalls? Calls;
        public TaskCompletionSource<bool>? FullCapture;
        public TimeSpan? NextConditionEvaluationAt => nextProgressEvaluation();
        public async ValueTask<RunObservation> CaptureAsync(CancellationToken token)
        {
            if (Calls is { } calls)
            {
                calls.Pump();
                await calls.ObservationReady.WaitAsync(token).ConfigureAwait(false);
            }
            ExploreObservation frame;
            var full = FullCapture;
            try
            {
                frame = full is null ? await source.CaptureAsync(token).ConfigureAwait(false)
                    : await ((IExploreResynchronizingFeed)source).CaptureFullAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == token) { throw; }
            catch (Exception exception) { throw HostFailure(exception); }
            if (frame is null || frame.Run is null || frame.Progress is null || frame.Public is null ||
                frame.Progress.CapturedAt != frame.Run.CapturedAt)
                throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract));
            // Validate the private part before the same capture can freeze Goal success.
            // Recovery still starts only after the complete approved work boundary.
            validateProgress(frame.Progress);
            lock (sync)
            {
                if (full is not null)
                {
                    FullCapture = null;
                    full.TrySetResult(frame.Public.ObservationId != Latest!.Public.ObservationId);
                }
                pending = frame; Latest = frame;
            }
            return frame.Run;
        }
        public ExploreObservation? Drain()
        { lock (sync) { var result = pending; pending = null; return result; } }
        public async ValueTask WaitForChangeAsync(CancellationToken token)
        {
            if (Calls is not { } calls) { await SourceChangeAsync(token).ConfigureAwait(false); return; }
            using var obsolete = CancellationTokenSource.CreateLinkedTokenSource(token);
            var change = SourceChangeAsync(obsolete.Token).AsTask();
            var pending = calls.WaitAsync(obsolete.Token).AsTask();
            try { await await Task.WhenAny(change, pending).ConfigureAwait(false); }
            catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == obsolete.Token)
            { throw new OperationCanceledException("ExploreWaitCancelled", exception, token); }
            finally
            {
                FiniteOperation.CancelSafely(obsolete, run.RecordException);
                // Owner samples read the actual registered task, independently of
                // notification delivery. A late continuation only observes diagnostics.
                _ = change.ContinueWith(t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                _ = pending.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
            }
        }
        private ValueTask SourceChangeAsync(CancellationToken token)
        {
            Task returned;
            try { returned = source.WaitForChangeAsync(token).AsTask(); }
            catch (Exception exception) { returned = Task.FromException(exception); }
            run.TrackOwnedProviderTask(returned, new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), token);
            // Observe late raw faults even if the owner closes before classification.
            return ClassifySourceChangeAsync(returned, token);
        }
        private static async ValueTask ClassifySourceChangeAsync(Task returned, CancellationToken token)
        {
            try { await returned.ConfigureAwait(false); }
            catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == token) { throw; }
            catch (Exception exception) { throw HostFailure(exception); }
        }
        private static RunFailureException HostFailure(Exception exception) => exception as RunFailureException ??
            new(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception);
    }

    public static async ValueTask<bool> ExecuteRunningAsync(RunSession run, PlannerGate gate,
        IPlanner<PlannerInputDocument, PlannerReply> planner, IExploreObservationFeed observations,
        IExploreWork work, ProgressDefinitions definitions, ResourceLimits limits, ExploreObservation initial,
        Func<CancellationToken, ValueTask<bool>> releaseOwnedInputs, OwnedCleanup cleanup, CancellationToken cancellationToken = default,
        Action<ProgressSummary>? recordProgress = null)
    {
        if (run.State != ExecutionState.Running) throw new InvalidOperationException("RunStateInvalid");
        if (!gate.Matches(run, limits)) throw new ArgumentException("EffectiveLimitsMismatch");
        State state;
        try
        {
            if (initial is null || initial.Run is null || initial.Progress is null || initial.Public is null ||
                initial.Run.CapturedAt != initial.Progress.CapturedAt || initial.Progress.CapturedAt < TimeSpan.Zero ||
                initial.Progress.CapturedAt > run.AuthoritativeConditionClock.Elapsed)
                throw new ArgumentException("ProgressCaptureInvalid");
            state = States.GetValue(run, _ => new(definitions, limits,
                new ProgressTracker(definitions, limits, run.AuthoritativeConditionClock, initial.Progress, run.CheckpointMonitor)));
        }
        catch (ArgumentException exception) when (exception.Message == "ProgressCaptureInvalid")
        { throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), exception); }
        if (!ReferenceEquals(state.Definitions, definitions) || state.Limits != limits)
            throw new ArgumentException("ExploreHistoryCannotBeReplaced");
        var tracker = state.Tracker;
        var feed = new Feed(observations, run, progress =>
        {
            ProgressSummary sample;
            try { sample = tracker.ObserveSample(progress); }
            catch (ArgumentException exception) when (exception.Message == "ProgressCaptureInvalid")
            { throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), exception); }
            if (sample.Defined || run.CheckpointMonitor?.ProgressDefined != true)
                recordProgress?.Invoke(sample);
            if (sample.ObservationViolation)
                run.PostProviderException(new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)));
        }, () => tracker.NextEvaluationAt) { Latest = initial };
        var summary = tracker.Initial;
        recordProgress?.Invoke(summary);
        if (summary.ObservationViolation)
            run.Evaluate(candidates: [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)]);
        while (run.Primary is null)
        {
            run.Evaluate(cancelled: cancellationToken.IsCancellationRequested);
            if (run.Primary is not null) break;
            if (run.GameTime is { Active: false })
                throw new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Clock));
            if (gate.RequiresResynchronization())
            {
                if (!await RecoverObservationAsync().ConfigureAwait(false)) return false;
                UpdateProgress();
            }
            if (run.Primary is not null) break;
            tracker.BeginRecovery();
            PlannerRequest? request;
            try { request = gate.Begin(feed.Latest!.Public, tracker.Phase == ExplorePhase.Recovering); }
            catch (ArgumentException exception) when (exception.Message is "ObservationOutsidePublicScope" or "ProjectedPlannerInputInvalid")
            {
                run.RecordException(exception);
                run.Evaluate(candidates: [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)],
                    cancelled: cancellationToken.IsCancellationRequested);
                return false;
            }
            if (request is null)
            {
                run.Evaluate(cancelled: cancellationToken.IsCancellationRequested);
                if (run.Primary is null) run.Evaluate(candidates: [new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host)]);
                break;
            }
            var turn = await PlannerTurn.AwaitAsync(gate, request, run, run.AuthoritativeRealClock,
                run.AuthoritativeConditionClock, feed, planner, releaseOwnedInputs, cancellationToken).ConfigureAwait(false);
            if (turn.Interrupted)
            {
                if (!turn.OwnedInputsReleased)
                    cleanup.Register(CleanupStage.InputRelease, _ => ValueTask.FromResult(false));
                return false;
            }
            UpdateProgress();
            if (run.Primary is not null) return false;
            if (turn.Adoption?.Approved is not { } approved)
            {
                if (turn.Adoption?.RetryAllowed == true) continue;
                if (turn.Adoption?.TerminalEvent is { } terminal) run.Evaluate(candidates: [terminal]);
                return false;
            }
            var decision = approved.CopyDecision();
            var kind = decision["kind"]!.GetValue<string>();
            if (kind == "execute" && !state.InputCleanupRegistered)
            {
                // The trusted owner-scoped callback is also the final fallback when work cannot
                // acknowledge neutral inputs. Register before any approved action can acquire them.
                cleanup.Register(CleanupStage.InputRelease, releaseOwnedInputs);
                state.InputCleanupRegistered = true;
            }
            using var calls = new ExploreCalls(approved);
            feed.Calls = calls;
            ExploreReceipt? receipt = null;
            try
            {
                var result = await RunMonitor.AwaitAsync(run, run.AuthoritativeRealClock,
                    run.AuthoritativeConditionClock, feed,
                    token => ExecuteWorkAsync(decision, calls, token),
                    result => Events(result, approved.UnguardedSendFailure), cancellationToken,
                    completed =>
                    {
                        if (completed.OriginalException is { } exception) run.RecordException(exception);
                        // A negative host result also needs timely acceptance.
                        // Events still submits ActionFailed for arbitration.
                        if (completed.Status is ExploreWorkStatus.Completed or ExploreWorkStatus.Failed && completed.InputsNeutral &&
                            approved.ConfirmResult() && kind == "execute")
                            work.OnExecutionConfirmed();
                    }).ConfigureAwait(false);
                if (result.Completed) receipt = result.Value;
                if (run.Primary is null && run.HasSuccessCondition && !run.GoalVerified &&
                    receipt is { Status: ExploreWorkStatus.Completed, InputsNeutral: true } && run.Budget.Exhaustion.HasValue)
                {
                    // Confirmation above settles actual work immediately. Keep its EXISTING
                    // operation open through the remaining final observation opportunity.
                    // No approval, reservation or deadline is created/rebased here. The monitor
                    // still owns failure/cancel/original deadline/Goal arbitration.
                    await RunMonitor.AwaitAsync(run, run.AuthoritativeRealClock, run.AuthoritativeConditionClock,
                        feed, UntilWindowCloses, _ => [], cancellationToken).ConfigureAwait(false);
                }
            }
            finally { feed.Calls = null; }
            var completion = approved.Complete();
            if (run.Primary is not null) return false;
            if (receipt is null) return false;
            if (!receipt.InputsNeutral || completion is PlannerFeedbackCode.SentUnconfirmed or PlannerFeedbackCode.PartialExecution)
            {
                run.Evaluate(candidates: [new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host)]); return false;
            }
            if (receipt.Status == ExploreWorkStatus.NotSent || completion == PlannerFeedbackCode.NotSent) continue;
            bool reported = kind == "finish" && decision["report"]?.GetValue<string>() is "stuck" or "cannotProceed";
            UpdateProgress(kind == "execute" ? decision : null, reported);
            // Only the machine arbiter establishes success; stuck is an entry to finite recovery.
            run.Evaluate(cancelled: cancellationToken.IsCancellationRequested);
            if (kind == "finish" && !reported) return true;
        }
        return false;

        static async ValueTask<bool> UntilWindowCloses(CancellationToken token)
        { await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false); return true; }

        async ValueTask<bool> RecoverObservationAsync()
        {
            // One owner-controlled attempt, after the preceding operation has
            // settled. No extra decision, dispatch, recovery or replacement deadline.
            if (observations is not IExploreResynchronizingFeed ||
                run.ApproveObservation(run.Limits.WaitTimeout) is not { } opportunity)
            {
                run.Evaluate(cancelled: cancellationToken.IsCancellationRequested);
                if (run.Primary is null) run.Evaluate(candidates: [new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host)]);
                return false;
            }
            var lost = feed.Latest!.Public.ObservationId;
            var captured = feed.FullCapture = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var result = await RunMonitor.AwaitAsync(run, run.AuthoritativeRealClock, run.AuthoritativeConditionClock,
                    feed, token => new ValueTask<bool>(captured.Task.WaitAsync(token)),
                    fresh => fresh ? [] : [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)],
                    cancellationToken, fresh => { if (fresh) opportunity.ConfirmResult(); }).ConfigureAwait(false);
                if (!result.Completed || !result.Value || run.Primary is not null) return false;
                // The monitor may have joined another observation after the full
                // snapshot. That final projection must not restore the lost basis.
                if (feed.Latest!.Public.ObservationId == lost)
                    run.Evaluate(candidates: [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)]);
                else if (gate.RequiresResynchronization())
                    run.Evaluate(candidates: [new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host)]);
                return run.Primary is null;
            }
            finally { opportunity.Complete(); }
        }

        void UpdateProgress(JsonObject? action = null, bool reported = false)
        {
            var frame = feed.Drain();
            if (frame is not null)
            {
                summary = tracker.ObserveBoundary(frame.Progress, action, reported);
                recordProgress?.Invoke(summary);
                if (summary.ObservationViolation)
                    run.Evaluate(candidates: [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)]);
            }
        }

        async ValueTask<ExploreReceipt> ExecuteWorkAsync(JsonObject proposal, ExploreCalls ownerCalls, CancellationToken token)
        {
            var kind = proposal["kind"]!.GetValue<string>();
            if (kind == "finish") return new(ExploreWorkStatus.Completed, true);
            if (kind == "wait" && proposal["durationMilliseconds"] is { } duration)
            {
                if (run.Stepping)
                {
                    // A finite neutral window advances exactly one approved quantum.
                    // Never delay against a stopped simulation clock.
                    await run.GameTime!.StepAsync(token, ownerCalls.VerifyStepBoundary).ConfigureAwait(false);
                    return new(ExploreWorkStatus.Completed, true);
                }
                var span = TimeSpan.FromMilliseconds(duration.GetValue<long>());
                var boundary = run.AuthoritativeConditionClock.Elapsed + span;
                await run.AuthoritativeConditionClock.DelayAsync(span, token).ConfigureAwait(false);
                if (run.AuthoritativeConditionClock.Elapsed < boundary)
                    throw new RunFailureException(new(RunReason.InvalidContract, RunPhase.Execution, RunOrigin.Clock));
                return new(ExploreWorkStatus.Completed, true);
            }
            try
            {
                var result = await work.ExecuteAsync((JsonObject)proposal.DeepClone(), ownerCalls, token).ConfigureAwait(false);
                // Timed work owns its entire interval, including the normal release.
                // A single instantaneous input leaves no hold to carry into the step.
                if (run.Stepping && kind == "execute" && proposal["mode"]?.GetValue<string>() == "single" &&
                    result is { Status: ExploreWorkStatus.Completed, InputsNeutral: true } &&
                    !ownerCalls.DispatchClosed.IsCancellationRequested)
                {
                    // An adapter can catch a guard failure or report success without a send.
                    // Only the owner's accounting can authorize a tick after one input.
                    if (!await ownerCalls.SingleSentAsync(token).ConfigureAwait(false))
                        return result with { Status = ExploreWorkStatus.Unconfirmed };
                    await run.GameTime!.StepAsync(token, ownerCalls.VerifyStepBoundary).ConfigureAwait(false);
                }
                return result;
            }
            catch (ExploreNotSentException) { return new(ExploreWorkStatus.NotSent, true); }
            catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == token) { throw; }
            catch (Exception exception) { throw exception as RunFailureException ?? new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception); }
        }
    }

    private static IReadOnlyList<RunEvent> Events(ExploreReceipt receipt, RunEvent? dispatchFailure)
    {
        if (!Enum.IsDefined(receipt.Status)) return [new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract)];
        if (dispatchFailure is not null) return [dispatchFailure];
        if (receipt.Status == ExploreWorkStatus.Failed) return [new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host)];
        if (receipt.Status == ExploreWorkStatus.Unconfirmed || !receipt.InputsNeutral)
            return [new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host)];
        return [];
    }
}
