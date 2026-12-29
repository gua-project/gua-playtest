using Gua.Playtest.Core;
using Gua.Playtest.Runner.Replay;

namespace Gua.Playtest.Runner.Execution;

/// <summary>One approved two-edge action, using the same serialized Gua callbacks
/// and Goal arbitration as Replay. There is no separate input scheduler.</summary>
public static class StepInput
{
    public static async ValueTask<bool> ExecuteAsync(RunSession run, IClock clock, IRunObservationFeed feed,
        TimeSpan cleanup, Func<TimeSpan, IReplayCalls, CancellationToken, ValueTask<ReplayReceipt>> play, CancellationToken token)
    {
        if (!run.Stepping || run.GameTime?.Active != true || cleanup <= TimeSpan.Zero)
            throw new RunFailureException(new(RunReason.InvalidContract, RunPhase.Execution, RunOrigin.Contract));
        var operation = run.ApproveReplay(2, run.Limits.WaitTimeout, SegmentWindow.Stepped(cleanup));
        if (operation is null) return false;
        try
        {
            using var calls = new ReplayCalls(run, operation,
                () => run.GameTime.Active ? ReplayCheck.Approved : ReplayCheck.Unsupported, () => { });
            var pump = new ReplayDriver.PumpFeed(feed, calls, run, () => { });
            int Sent() => operation.Actions!.Deliveries.Count(x => x is DeliveryState.Sent or DeliveryState.Uncertain);
            var settled = await RunMonitor.AwaitAsync(run, clock, clock, pump,
                ct => play(operation.ResultWindow, calls, ct),
                receipt => ReplayDriver.ReceiptEvents(receipt, 2, calls.ConfirmedCount, Sent(), operation.DispatchClosedByGoal),
                token, receipt =>
                {
                    if (receipt?.OriginalException is { } error) run.RecordException(error);
                    if (receipt is not null && receipt.CompletedSteps == Sent() && receipt.Status != ReplayReceiptStatus.Unconfirmed)
                        operation.ConfirmResult();
                }).ConfigureAwait(false);
            return settled.Completed && operation.ResultConfirmed &&
                settled.Value is { Status: ReplayReceiptStatus.Succeeded, NeutralConfirmed: true };
        }
        finally { operation.Complete(); }
    }
}
