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
    private readonly GuardedSubmission submission = new();
    internal Task ObservationReady => submission.Ready;
    public CancellationToken DispatchClosed => dispatchClosed.Token;
    public void VerifyStepBoundary() => operation.VerifyStepBoundary();
    private int next;
    public ValueTask<T> ReadAsync<T>(Func<T> callback, CancellationToken token)
        => InvokeAsync(() =>
        {
            try { return callback(); }
            catch (Exception error) when (error is ReplayObservationTypeMismatchException or ReplayPrivateObservationException)
            {
                throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), error);
            }
        }, token);
    public int ConfirmedCount { get; private set; }
    internal bool InitialTimingRefused { get; private set; }
    public ValueTask<(bool Found, T Result, bool Succeeded)> PollAsync<T>(int index,
        Func<(bool Found, T Result, bool Succeeded)> callback, CancellationToken token)
        => InvokeAsync(() =>
        {
            RequirePending(index);
            return AcceptPoll(index, callback());
        }, token);
    public async ValueTask<(bool Found, T Result, bool Succeeded)> PollGuardedAsync<T>(int index,
        Func<(bool Found, T Result, bool Succeeded)> callback, Action accepted, CancellationToken token)
    {
        var pending = await InvokeAsync(() =>
        {
            RequirePending(index);
            return Task.Run(() => GuardedCall(callback), token);
        }, token).ConfigureAwait(false);
        var result = await pending.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!result.Found) return result;
        return await InvokeAsync(() => AcceptPoll(index, result, accepted), token).ConfigureAwait(false);
    }
    private void RequirePending(int index)
    {
        if (index < 0 || index >= next || operation.HasReplayReceipt(index) || operation.Actions!.Deliveries[index] != DeliveryState.Sent)
            throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
    }
    private (bool Found, T Result, bool Succeeded) AcceptPoll<T>(int index, (bool Found, T Result, bool Succeeded) result,
        Action? accepted = null)
    {
        if (!result.Found) return result;
        if (operation.ConfirmReplayAction(index, result.Succeeded) is not { } count)
            return (false, default!, false);
        ConfirmedCount = count;
        try { accepted?.Invoke(); }
        finally { progress?.Invoke(count); }
        return result;
    }
    public ValueTask<T> SendAsync<T>(int index, Func<Action, ReplaySend<T>> callback, CancellationToken token)
        => SendCore(index, begin => callback(() => begin(null)), token);
    public ValueTask<T> SendGuardedAsync<T>(int index, Task published, Func<Action, ReplaySend<T>> callback, CancellationToken token)
        => SendCore(index, begin => callback(() => begin(null)), token, published);

    public ValueTask<T> SendTimedAsync<T>(int index, Func<Action<Action>, ReplaySend<T>> callback, CancellationToken token)
        => SendCore(index, begin => callback(verify => begin(verify ?? throw Failure(RunReason.InvalidContract, RunOrigin.Contract))), token);

    private ValueTask<T> SendCore<T>(int index, Func<Action<Action?>, ReplaySend<T>> callback, CancellationToken token, Task? published = null)
    {
        Exception? stopped = null;
        bool began = false, timed = false;
        ReplaySend<T> Submit()
        {
            try { return CheckAndSubmit(); }
            catch (RunFailureException error) when (index == 0 && !began && !ReferenceEquals(error, stopped) &&
                error.Cause is { Phase: RunPhase.Execution, Reason: RunReason.ActionFailed, Origin: RunOrigin.Budget }
                    or { Phase: RunPhase.Execution, Reason: RunReason.WaitExpired, Origin: RunOrigin.Host })
            {
                // InvokeAsync/GuardedCall posts the typed cause before returning the fault to playback.
                InitialTimingRefused = true;
                throw;
            }
        }
        ReplaySend<T> CheckAndSubmit()
        {
            if (operation.DispatchClosedByGoal) throw new ReplayDispatchClosedException();
            if (index != next || index < 0 || index >= operation.Actions!.Deliveries.Count)
                throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
            ReplayDriver.RequireApproval(check());
            token.ThrowIfCancellationRequested();
            try { return callback(Begin); }
            catch (ReplayPrivateObservationException error) when (!began)
            {
                // The final selector is resolved inside the dispatch guard.
                throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract), error);
            }
            catch (ReplayAdmissionException error) when (!began && error.Check != ReplayCheck.Approved)
            { throw ReplayDriver.Refusal(error.Check, error); }

            void Begin(Action? verify)
            {
                if (began || published?.IsCompleted == true) throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
                token.ThrowIfCancellationRequested();
                ReplayDriver.RequireApproval(check());
                token.ThrowIfCancellationRequested();
                operation.BeginDispatch(index, verify is null ? null : () =>
                {
                    try { verify(); }
                    catch (Exception exception) { stopped = exception; throw; }
                }, replay: true);
                began = true; timed = verify is not null; next++; dispatched();
            }
        }
        T Account(ReplaySend<T> receipt)
        {
            if (receipt.Enqueued && !began)
            {
                // This is evidence of a possible side effect, never retrospective send authority.
                // Consume the attempt before immediately rejecting the missing boundary contract.
                operation.RecordUnconfirmedSend(index); dispatched();
                throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
            }
            if (receipt.ConfirmRejection is { } confirm)
            {
                if (!began || receipt.Enqueued || published is null && !timed)
                    throw Failure(RunReason.InvalidContract, RunOrigin.Contract);
                // The request reached the host but did not enqueue. It consumes
                // the attempt and cannot advance ConfirmedCount or plan progress.
                operation.Actions!.ConfirmSent(index);
                if (operation.ConfirmReplayAction(index, false) is not null) confirm();
            }
            else if (receipt.Enqueued) operation.Actions!.ConfirmSent(index);
            return receipt.Value;
        }
        if (published is null) return InvokeAsync(() => Account(Submit()), token, exception => ReferenceEquals(exception, stopped));
        return AwaitReply();
        async ValueTask<T> AwaitReply()
        {
            var pending = await InvokeAsync(() => submission.Start(published, () => GuardedCall(Submit), token), token).ConfigureAwait(false);
            var reply = await pending.WaitAsync(token).ConfigureAwait(false);
            return await InvokeAsync(() => Account(reply), token).ConfigureAwait(false);
        }
    }

    private T GuardedCall<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) { PostFailure(error); throw; }
    }
    private void PostFailure(Exception exception)
    {
        if (exception is not (OperationCanceledException or ReplayDispatchClosedException))
            run.PostProviderException(exception is RunFailureException ? exception
                : new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host), exception));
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
                if (run.State != Core.Contracts.ExecutionState.Running || !operation.IsOpen || run.CheckReplayClosure())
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
                if (schedulerStop?.Invoke(exception) != true) PostFailure(exception);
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
