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
        return GuardedActionDriver.ExecuteAsync(run, clock, feed, before =>
        {
            var capture = createRecording?.Invoke(click);
            return capture is null ? click.Click(targetId, before, caller) : capture.Start(before, run.Limits.WaitTimeout, caller);
        }, click.Poll, record, () => { verifyOwner(); connection.VerifySequenceDispatch(click); }, caller, waitForGoal);
    }
}

/// <summary>One Runner reservation per guarded request. Its result and a fresh
/// observation are independent inputs to the existing arbitration loop.</summary>
internal static class GuardedActionDriver
{
    internal static async ValueTask<bool> ExecuteAsync<T>(RunSession run, IClock clock, IRunObservationFeed feed,
        Func<Action, T> dispatch, Func<T> poll, Action<T> record, Action verifyOwner, CancellationToken caller,
        bool waitForGoal) where T : class, IGuardedReceipt<T>
    {
        var operation = run.ApproveOperation(1, run.Limits.WaitTimeout);
        if (operation is null) { run.Evaluate(cancelled: caller.IsCancellationRequested); return false; }
        try
        {
            // Synchronous public SDK send on the serialized owner. Its hook runs once,
            // immediately before actual transport, and checks the existing Run authority.
            void BeforeDispatch()
            {
                caller.ThrowIfCancellationRequested();
                verifyOwner();
                operation.BeginDispatch(0);
            }
            var receipt = dispatch(BeforeDispatch);
            record(receipt.AwaitConfirmation());
            if (receipt.DispatchBegan)
            {
                if (receipt.State != GuaRemoteDispatchState.Uncertain) operation.Actions!.ConfirmSent(0);
            }
            else operation.Actions!.ConfirmNotSent(0);
            async ValueTask<T> Settle(CancellationToken token)
            {
                while (receipt.State == GuaRemoteDispatchState.Enqueued)
                {
                    token.ThrowIfCancellationRequested();
                    // Poll only the dedicated guarded connection. A synchronous
                    // first poll must not prevent the monitor from arming its timer.
                    receipt = await Task.Run(poll, token).ConfigureAwait(false);
                    if (receipt.State == GuaRemoteDispatchState.Enqueued) await clock.DelayAsync(TimeSpan.FromMilliseconds(25), token);
                }
                return receipt;
            }
            IReadOnlyList<RunEvent> Events(T value) => value.State switch
            {
                GuaRemoteDispatchState.Uncertain => [new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host)],
                GuaRemoteDispatchState.Completed when value.Succeeded == true => [],
                _ => [new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host)]
            };
            var settled = await RunMonitor.AwaitAsync(run, clock, clock, feed, Settle, Events, caller, completed =>
            {
                if (completed.State != GuaRemoteDispatchState.Uncertain && !operation.ConfirmResult())
                {
                    record(completed.AwaitConfirmation());
                    throw new RunFailureException(new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host));
                }
                record(completed);
            });
            // Receipt confirmation does not end the approved observation opportunity.
            // Keep its original deadline and reservation open for asynchronous effects;
            // RunMonitor still owns Goal, cancellation and expiry arbitration.
            if (waitForGoal && run.Primary is null)
                await RunMonitor.AwaitAsync(run, clock, clock, feed,
                    async token => { await clock.DelayAsync(run.Limits.WaitTimeout, token); return true; }, _ => [], caller);
            return settled.Completed && settled.Value is { State: GuaRemoteDispatchState.Completed, Succeeded: true };
        }
        finally { operation.Complete(); }
    }
}
