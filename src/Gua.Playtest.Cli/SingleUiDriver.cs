using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

/// <summary>Trusted explicit one-operation driver, not a Planner or Replay engine.</summary>
internal static class SingleUiDriver
{
    internal static async ValueTask<bool> ExecuteAsync(RunSession run, IClock clock, GuaObservationConnection connection, IRunObservationFeed feed,
        string targetId, Action<GuardedUiReceipt> record, Action verifyOwner, CancellationToken caller,
        Func<GuardedUiClick, GuardedClickRecording>? createRecording = null)
    {
        await ExecuteStepAsync(run, clock, connection, feed, targetId, record, verifyOwner, caller, createRecording, true);
        return false;
    }

    internal static ValueTask<bool> ExecuteStepAsync(RunSession run, IClock clock, GuaObservationConnection connection, IRunObservationFeed feed,
        string targetId, Action<GuardedUiReceipt> record, Action verifyOwner, CancellationToken caller,
        Func<GuardedUiClick, GuardedClickRecording>? createRecording, bool waitForGoal)
    {
        var click = connection.Click ?? throw new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host));
        return GuardedActionDriver.ExecuteAsync(run, clock, feed, connection.Dispatch.Click, before =>
        {
            var capture = createRecording?.Invoke(click);
            return capture is null ? click.Click(targetId, before, caller) : capture.Start(before, run.Limits.WaitTimeout, caller);
        }, click.Poll, record, () => { verifyOwner(); connection.VerifySequenceDispatch(click, caller); }, caller, waitForGoal,
            connection.RetireAfterConfirmation(click));
    }
}

/// <summary>One Runner reservation per guarded request. Its result and a fresh
/// observation are independent inputs to the existing arbitration loop.</summary>
internal static class GuardedActionDriver
{
    internal static async ValueTask<bool> ExecuteAsync<T>(RunSession run, IClock clock, IRunObservationFeed feed,
        GuardedDispatchProgress<T> progress, Func<Action, T> dispatch, Func<T> poll, Action<T> record, Action verifyOwner, CancellationToken caller,
        bool waitForGoal, Action? retireDispatch = null) where T : class, IGuardedReceipt<T>
    {
        var operation = run.ApproveOperation(1, run.Limits.WaitTimeout);
        if (operation is null) { run.Evaluate(cancelled: caller.IsCancellationRequested); return false; }
        try
        {
            // The SDK uses the observation channel during preflight, then only
            // its dedicated guarded channel. The worker owns dispatch until the
            // guard publishes the irreversible attempt. After that handoff it
            // has no Run authority and monitoring need not wait for enqueue.
            void BeforeDispatch()
            {
                caller.ThrowIfCancellationRequested();
                verifyOwner();
                operation.BeginDispatch(0);
            }
            var submission = new GuardedSubmission();
            var send = submission.Start(progress.Published, () => dispatch(BeforeDispatch), caller);
            try
            {
                await FiniteOperation.RunUntilAsync(run.AuthoritativeRealClock, operation.ResultDeadline,
                    async _ => { await submission.Ready.ConfigureAwait(false); return true; }, caller, run.RecordException);
            }
            catch (TimeoutException error) when (FiniteOperation.IsDeadline(error))
            {
                run.Evaluate(cancelled: caller.IsCancellationRequested);
                return false;
            }
            catch (OperationCanceledException error) when (caller.IsCancellationRequested && error.CancellationToken == caller)
            {
                run.Evaluate(cancelled: true);
                return false;
            }
            async ValueTask<T> PollUntilComplete(CancellationToken token)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    // Poll only the dedicated guarded connection. A synchronous
                    // first poll must not prevent the monitor from arming its timer.
                    var receipt = await Task.Run(poll, token).ConfigureAwait(false);
                    if (run.Stepping && receipt is { State: GuaRemoteDispatchState.Completed, Succeeded: true } &&
                        !operation.DispatchClosedByGoal)
                    {
                        // Preserve the one-shot host reply even if stepping or owner verification fails.
                        record(receipt.AwaitConfirmation());
                        await run.GameTime!.StepAsync(token, operation.VerifyStepBoundary).ConfigureAwait(false);
                    }
                    if (receipt.State != GuaRemoteDispatchState.Enqueued) return receipt;
                    await clock.DelayAsync(TimeSpan.FromMilliseconds(25), token);
                }
            }
            IReadOnlyList<RunEvent> Events(T value) => value.State switch
            {
                GuaRemoteDispatchState.Enqueued => [],
                GuaRemoteDispatchState.Uncertain => [new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host)],
                GuaRemoteDispatchState.Completed when value.Succeeded == true => [],
                _ => [new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host)]
            };
            void Finish(T completed)
            {
                if (completed.State != GuaRemoteDispatchState.Uncertain && !operation.ConfirmResult())
                {
                    record(completed.AwaitConfirmation());
                    throw new RunFailureException(new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host));
                }
                record(completed);
            }
            // Adopt enqueue on the serialized owner before polling. Its request
            // ID and Sent accounting survive even a blocked completion poll.
            var settled = await RunMonitor.AwaitAsync(run, clock, clock, feed, _ => new ValueTask<T>(send), Events, caller, receipt =>
            {
                if (!receipt.DispatchBegan) operation.Actions!.ConfirmNotSent(0);
                else if (receipt.State != GuaRemoteDispatchState.Uncertain) operation.Actions!.ConfirmSent(0);
                if (receipt.State == GuaRemoteDispatchState.Enqueued) record(receipt);
                else Finish(receipt);
            });
            if (settled.Completed && settled.Value?.State == GuaRemoteDispatchState.Enqueued)
                settled = await RunMonitor.AwaitAsync(run, clock, clock, feed, PollUntilComplete, Events, caller, Finish);
            // Receipt confirmation does not end the approved observation opportunity.
            // Keep its original deadline and reservation open for asynchronous effects;
            // RunMonitor still owns Goal, cancellation and expiry arbitration.
            if (run.Primary is null && (waitForGoal || run.Budget.Exhaustion.HasValue))
                await RunMonitor.AwaitAsync(run, clock, clock, feed,
                    async token =>
                    {
                        // The bridge broadcasts Player snapshots to all sockets. An idle
                        // dispatch socket can stall EndFrame while we wait for the Goal.
                        // Only retire the final, confirmed owner. Keep observation open.
                        // Exhausting the budget also makes this the last permitted input.
                        if (retireDispatch is not null && settled.Completed &&
                            settled.Value is { State: GuaRemoteDispatchState.Completed, Succeeded: true })
                            await Task.Run(retireDispatch, token).ConfigureAwait(false);
                        await clock.DelayAsync(run.Limits.WaitTimeout, token);
                        return true;
                    }, _ => [], caller);
            return settled.Completed && settled.Value is { State: GuaRemoteDispatchState.Completed, Succeeded: true };
        }
        finally { operation.Complete(); }
    }
}
