using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Exploration;

/// <summary>Run a single approved segment on Gua's existing timed executor. The shared
/// playback port transports SDK callbacks only. No Plan, Replay driver or repair runs here.
/// The host supplies separate work for immediate actions and approved read/wait operations.</summary>
public sealed class TimedExploreWork(
    Func<JsonObject, IReplayCalls, CancellationToken, ValueTask<ReplayReceipt>> playback,
    IExploreWork? immediate = null) : IExploreWork
{
    private bool timed;

    public async ValueTask<ExploreReceipt> ExecuteAsync(JsonObject decision, IExploreCalls calls, CancellationToken token)
    {
        timed = decision["mode"]?.GetValue<string>() == "timed";
        if (!timed) return await (immediate ?? throw new InvalidOperationException("ImmediateWorkUnavailable"))
            .ExecuteAsync(decision, calls, token).ConfigureAwait(false);
        if (calls is not ExploreCalls owner) throw new InvalidOperationException("ExploreOwnerRequired");
        var queued = new Callbacks(owner);
        var receipt = await playback(decision, queued, token).ConfigureAwait(false);
        if (receipt.OriginalException is RunFailureException failure) throw failure;
        if (!Enum.IsDefined(receipt.Status) || receipt.CompletedSteps < 0 || receipt.CompletedSteps > queued.Sent ||
            receipt.Status == ReplayReceiptStatus.Succeeded && (receipt.TimingViolation || receipt.CompletedSteps != queued.Sent ||
                !queued.DispatchClosed.IsCancellationRequested && queued.Sent != decision["segment"]!["inputs"]!.AsArray().Count))
            throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract));
        if (receipt.OriginalException is ExploreNotSentException && queued.Sent == 0 && receipt.NeutralConfirmed)
            return new(ExploreWorkStatus.NotSent, true);
        var status = receipt.Status switch
        {
            ReplayReceiptStatus.Succeeded => ExploreWorkStatus.Completed,
            ReplayReceiptStatus.Unconfirmed => ExploreWorkStatus.Unconfirmed,
            _ => ExploreWorkStatus.Failed
        };
        return new(status, receipt.NeutralConfirmed, receipt.OriginalException);
    }

    public void OnExecutionConfirmed()
    {
        if (!timed) immediate!.OnExecutionConfirmed();
    }

    private sealed class Callbacks(ExploreCalls calls) : IReplayCalls
    {
        internal int Sent { get; private set; }
        public CancellationToken DispatchClosed => calls.DispatchClosed;
        public void VerifyStepBoundary() => calls.VerifyStepBoundary();
        public ValueTask<(bool Found, T Result, bool Succeeded)> PollAsync<T>(int index,
            Func<(bool Found, T Result, bool Succeeded)> poll, CancellationToken token) => calls.ReadAsync(() =>
        {
            var reply = poll();
            if (reply.Found && !calls.AcceptTimedResult(index, reply.Succeeded))
                throw new InvalidOperationException("TimedResultExpired");
            return reply;
        }, token);
        public ValueTask<T> ReadAsync<T>(Func<T> read, CancellationToken token) => calls.ReadAsync(read, token);
        public ValueTask<T> SendAsync<T>(int index, Func<Action, ReplaySend<T>> send, CancellationToken token)
            => throw new InvalidOperationException("TimedGuardRequired");
        public async ValueTask<T> SendTimedAsync<T>(int index, Func<Action<Action>, ReplaySend<T>> send, CancellationToken token)
        {
            try
            {
                Action? rejection = null;
                var result = await calls.SendTimedAsync(index, before =>
                {
                    var reply = send(before);
                    if (reply.Enqueued) Sent++;
                    else rejection = reply.ConfirmRejection;
                    return new ExploreSend<T>(reply.Value, reply.Enqueued || rejection is not null);
                }, token).ConfigureAwait(false);
                if (rejection is not null)
                    await calls.ReadAsync(() =>
                    {
                        if (calls.AcceptTimedResult(index, false)) rejection();
                        return true;
                    }, token).ConfigureAwait(false);
                return result;
            }
            catch (ExploreDispatchClosedByGoalException) { throw new ReplayDispatchClosedException(); }
        }
    }
}
