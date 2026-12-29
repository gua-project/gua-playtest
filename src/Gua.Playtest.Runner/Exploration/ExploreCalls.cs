using System.Threading.Channels;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Planning;

namespace Gua.Playtest.Runner.Exploration;

// Raised only by the owner's first guard. Later refusals cannot refund a prefix.
internal sealed class ExploreNotSentException : Exception;

/// <summary>One bounded worker-to-owner queue; no alternate lifecycle, budget or adoption logic.</summary>
internal sealed class ExploreCalls(ApprovedDecision decision) : IExploreCalls, IDisposable
{
    private readonly Channel<Action> queue = Channel.CreateBounded<Action>(new BoundedChannelOptions(1)
    { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource closed = new();
    private readonly CancellationTokenSource goal = new();
    internal CancellationToken DispatchClosed => goal.Token;
    internal ValueTask<bool> SingleSentAsync(CancellationToken token) => Enqueue(() => decision.SingleSent, token);
    internal void VerifyStepBoundary() => decision.VerifyStepBoundary();
    internal bool AcceptTimedResult(int index, bool success) => decision.AcceptTimedResult(index, success);
    private readonly GuardedSubmission submission = new();
    internal Task ObservationReady => submission.Ready;
    public ValueTask<T> ReadAsync<T>(Func<T> read, CancellationToken token) => Enqueue(read, token);
    public async ValueTask<T> PollGuardedAsync<T>(Func<T> poll, CancellationToken token)
    {
        var pending = await Enqueue(() => Task.Run(poll, token), token).ConfigureAwait(false);
        var result = await pending.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return result;
    }
    public ValueTask<T> SendAsync<T>(int index, Func<Action, ExploreSend<T>> send, CancellationToken token)
        => SendCore(index, null, begin => send(() => begin(null)), token);
    public ValueTask<T> SendGuardedAsync<T>(int index, Task published, Func<Action, ExploreSend<T>> send, CancellationToken token)
        => SendCore(index, published, begin => send(() => begin(null)), token);
    internal ValueTask<T> SendTimedAsync<T>(int index, Func<Action<Action>, ExploreSend<T>> send, CancellationToken token)
        => SendCore(index, null, begin => send(verify => begin(verify ?? throw new InvalidOperationException("MissingScheduleGuard"))), token);
    private ValueTask<T> SendCore<T>(int index, Task? published, Func<Action<Action?>, ExploreSend<T>> send, CancellationToken token)
    {
        bool began = false;
        ExploreSend<T> Submit()
        {
            if (decision.DispatchClosedByGoal) throw new ExploreDispatchClosedByGoalException();
            return send(verify =>
            {
                if (began || published?.IsCompleted == true) throw new InvalidOperationException("ExploreSendRepeated");
                token.ThrowIfCancellationRequested();
                var code = decision.BeginDispatch(index, verify);
                if (code != PlannerFeedbackCode.Approved)
                {
                    if (decision.DispatchClosedByGoal) throw new ExploreDispatchClosedByGoalException();
                    if (index == 0 && code is not (PlannerFeedbackCode.ResponseClosed or PlannerFeedbackCode.HostFailure or PlannerFeedbackCode.InputsNotNeutral))
                        throw new ExploreNotSentException();
                    if (decision.Deliveries.Any(d => d is DeliveryState.Sent or DeliveryState.Uncertain))
                        throw new RunFailureException(new(RunReason.ActionUnconfirmed, RunPhase.Execution, RunOrigin.Host));
                    throw new RunFailureException(new(RunReason.ActionFailed, RunPhase.Execution, RunOrigin.Host));
                }
                began = true;
            });
        }
        T Account(ExploreSend<T> reply)
        {
            if (reply.Sent && !began)
            {
                decision.RecordUnconfirmedSend(index);
                throw new RunFailureException(decision.UnguardedSendFailure!);
            }
            if (reply.Sent) decision.ConfirmSent(index);
            return reply.Value;
        }
        if (published is null) return Enqueue(() => Account(Submit()), token);
        return AwaitReply();
        async ValueTask<T> AwaitReply()
        {
            var pending = await Enqueue(() => submission.Start(published, Submit, token), token).ConfigureAwait(false);
            var reply = await pending.WaitAsync(token).ConfigureAwait(false);
            return await Enqueue(() => Account(reply), token).ConfigureAwait(false);
        }
    }

    private async ValueTask<T> Enqueue<T>(Func<T> action, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, closed.Token);
        var callToken = linked.Token;
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await queue.Writer.WriteAsync(() =>
            {
                if (callToken.IsCancellationRequested) { completion.TrySetCanceled(callToken); return; }
                try { completion.TrySetResult(action()); }
                catch (Exception exception) { completion.TrySetException(exception); }
            }, linked.Token).ConfigureAwait(false);
            return await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (token.IsCancellationRequested && exception.CancellationToken == callToken)
        { throw new OperationCanceledException("ExploreCallCancelled", exception, token); }
    }
    public void Pump()
    {
        NotifyGoalClosure();
        // A completed callback may wake a worker that immediately queues the next segment request.
        // Bound this drain; monitoring takes a fresh capture between subsequent batches.
        for (int count = 0; count < 1000 && ObservationReady.IsCompleted && queue.Reader.TryRead(out var call); count++) call();
    }
    public async ValueTask WaitAsync(CancellationToken token)
    { NotifyGoalClosure(); await queue.Reader.WaitToReadAsync(token).ConfigureAwait(false); }
    private void NotifyGoalClosure()
    {
        if (decision.DispatchClosedByGoal && !goal.IsCancellationRequested) goal.Cancel();
    }
    public void Dispose()
    {
        closed.Cancel(); queue.Writer.TryComplete();
        // Keep the CTS valid for workers still unwinding cancellation; no late queue call is pumped.
    }
}
