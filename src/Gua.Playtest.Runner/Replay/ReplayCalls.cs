using System.Threading.Channels;
using Gua.Playtest.Core;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Replay;

/// <summary>Gua may resume on workers; only this queue's owner pump touches Run authority/transport.
/// Closing cancels pending callbacks and leaves sent/uncertain requests consumed.</summary>
internal sealed class ReplayCalls(RunSession run, RunSession.ApprovedOperation operation,
    Func<ReplayCheck> check, Action dispatched, Action<int>? progress = null) : IReplayCalls, IDisposable
{
    private sealed record Call(Action Execute, Action Cancel);
    private readonly Channel<Call> channel = Channel.CreateBounded<Call>(new BoundedChannelOptions(1)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource closed = new();
    private readonly CancellationTokenSource dispatchClosed = new();
    public CancellationToken DispatchClosed => dispatchClosed.Token;
    private int next;
    public ValueTask<T> ReadAsync<T>(Func<T> callback, CancellationToken token)
        => InvokeAsync(() =>
        {
            try { return callback(); }
            catch (ReplayObservationTypeMismatchException error)
            {
                throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), error);
            }
        }, token);
    public int ConfirmedCount { get; private set; }
    public ValueTask<(bool Found, T Result, bool Succeeded)> PollAsync<T>(int index,
        Func<(bool Found, T Result, bool Succeeded)> callback, CancellationToken token)
        => InvokeAsync(() =>
        {
            if (index < 0 || index >= next || operation.HasReplayReceipt(index) || operation.Actions!.Deliveries[index] != DeliveryState.Sent)
                throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
            var result = callback();
            if (result.Found)
            {
                if (operation.ConfirmReplayAction(index, result.Succeeded) is not { } count)
                    return (false, default(T)!, false);
                ConfirmedCount = count;
                progress?.Invoke(count);
            }
            return result;
        }, token);
    public ValueTask<T> SendAsync<T>(int index, Func<Action, ReplaySend<T>> callback, CancellationToken token)
        => SendCore(index, begin => callback(() => begin(null)), token);

    public ValueTask<T> SendTimedAsync<T>(int index, Func<Action<Action>, ReplaySend<T>> callback, CancellationToken token)
        => SendCore(index, begin => callback(verify => begin(verify ?? throw Failure(RunReason.InvalidContract, RunOrigin.Contract))), token);

    private ValueTask<T> SendCore<T>(int index, Func<Action<Action?>, ReplaySend<T>> callback, CancellationToken token)
    {
        Exception? stopped = null;
        return InvokeAsync(() =>
        {
            if (operation.DispatchClosedByGoal) throw new ReplayDispatchClosedException();
            if (index != next || index < 0 || index >= operation.Actions!.Deliveries.Count)
                throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
            if (check() != ReplayCheck.Approved) throw Failure(RunReason.ActionFailed, RunOrigin.Host);
            token.ThrowIfCancellationRequested();
            bool began = false;
            var receipt = callback(verify =>
            {
                if (began) throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
                token.ThrowIfCancellationRequested();
                if (check() != ReplayCheck.Approved) throw Failure(RunReason.ActionFailed, RunOrigin.Host);
                operation.BeginDispatch(index, verify is null ? null : () =>
                {
                    try { verify(); }
                    catch (Exception exception) { stopped = exception; throw; }
                });
                began = true; next++; dispatched();
            });
            if (receipt.Enqueued && !began)
            {
                // This is evidence of a possible side effect, never retrospective send authority.
                // Consume the attempt before immediately rejecting the missing boundary contract.
                operation.RecordUnconfirmedSend(index); dispatched();
                throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
            }
            if (receipt.Enqueued) operation.Actions.ConfirmSent(index);
            return receipt.Value;
        }, token, exception => ReferenceEquals(exception, stopped));
    }

    private async ValueTask<T> InvokeAsync<T>(Func<T> callback, CancellationToken token, Func<Exception, bool>? schedulerStop = null)
    {
        long timing = RuntimeTiming.NextOperation();
        RuntimeTiming.Mark(run, "replay.queue.request", timing);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closed.Token);
        var effectiveToken = linked.Token;
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var call = new Call(() =>
        {
            try
            {
                RuntimeTiming.Mark(run, "replay.queue.invoke", timing);
                effectiveToken.ThrowIfCancellationRequested();
                if (run.State != Core.Contracts.ExecutionState.Running || !operation.IsOpen || run.HasPendingTerminalEvidence)
                    throw Failure(RunReason.ActionFailed, RunOrigin.Host);
                var value = callback();
                RuntimeTiming.Mark(run, "replay.queue.return", timing);
                completion.TrySetResult(value);
            }
            catch (Exception exception)
            {
                RuntimeTiming.Mark(run, "replay.queue.fault", timing, detail: exception is OperationCanceledException ? 1 : 0);
                // Return Gua's own stop to its scheduler for classification and bounded
                // cleanup. Transport/admission faults still reach arbitration immediately.
                if (exception is not (OperationCanceledException or ReplayDispatchClosedException) && schedulerStop?.Invoke(exception) != true)
                    run.PostProviderException(exception is RunFailureException ? exception
                    : new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception));
                completion.TrySetException(exception);
            }
        }, () => completion.TrySetCanceled(token.IsCancellationRequested ? token : closed.Token));
        try
        {
            await channel.Writer.WriteAsync(call, effectiveToken).ConfigureAwait(false);
            RuntimeTiming.Mark(run, "replay.queue.admitted", timing);
            // Capture the token value before disposal; a cancelled queued callback may outlive
            // this waiter, and may only test the captured token before invoking transport.
            using var cancellation = effectiveToken.Register(() => completion.TrySetCanceled(token.IsCancellationRequested ? token : closed.Token));
            var result = await completion.Task.ConfigureAwait(false);
            RuntimeTiming.Mark(run, "replay.queue.delivered", timing);
            return result;
        }
        catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == effectiveToken)
        { throw new OperationCanceledException("ReplayCallerCancelled", exception, token); }
    }
    public void Pump(CancellationToken token)
    {
        NotifyGoalClosure();
        if (!channel.Reader.TryRead(out var call)) return;
        if (token.IsCancellationRequested || closed.IsCancellationRequested) call.Cancel(); else call.Execute();
    }
    public async ValueTask WaitAsync(CancellationToken token)
    {
        NotifyGoalClosure();
        _ = await channel.Reader.WaitToReadAsync(token).ConfigureAwait(false);
    }
    private void NotifyGoalClosure()
    {
        if (operation.DispatchClosedByGoal && !dispatchClosed.IsCancellationRequested)
            FiniteOperation.CancelSafely(dispatchClosed, run.PostException);
    }
    public void Dispose()
    {
        closed.Cancel(); channel.Writer.TryComplete();
        while (channel.Reader.TryRead(out var call)) call.Cancel();
        // Late provider callbacks may still hold this revocation token; do not dispose its source.
    }
    private static RunFailureException Failure(RunReason reason, RunOrigin origin) => new(new(reason, RunPhase.Execution, origin));
}
