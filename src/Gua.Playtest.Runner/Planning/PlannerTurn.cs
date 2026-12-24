using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Planning;

public enum PlannerReplyStatus { Completed, UsageLimit, ConnectionFailure, OutputInvalid }
public sealed record PlannerReply(PlannerReplyStatus Status, byte[]? CompletedJson = null);
public sealed record PlannerTurnResult(PlannerAdoption? Adoption, bool Interrupted, bool OwnedInputsReleased);

/// <summary>Monitor while the Planner proposes. Terminal Run authority closes before bounded owned-input
/// release, then Planner cancellation. Adapter returns only completed JSON or a typed safe failure.</summary>
public static class PlannerTurn
{
    public static async ValueTask<PlannerTurnResult> AwaitAsync(PlannerGate gate, PlannerRequest request,
        RunSession run, IClock realClock, IClock conditionClock, IRunObservationFeed feed,
        IPlanner<Core.Contracts.PlannerInputDocument, PlannerReply> planner,
        Func<CancellationToken, ValueTask<bool>> releaseOwnedInputs, CancellationToken cancellationToken = default)
    {
        if (!gate.Owns(run, request) || request.ResponseConfirmed || !request.TryStartTurn())
            throw new ArgumentException("PlannerRequestOwnerMismatch");
        realClock = run.AuthoritativeRealClock;
        conditionClock = run.AuthoritativeConditionClock;
        // Do not let RunMonitor cancel the actual Planner before owner-scoped input release.
        using var plannerCancellation = new CancellationTokenSource();
        PlannerAdoption? adoption = null;
        try
        {
            try
            {
                var result = await RunMonitor.AwaitAsync(run, realClock, conditionClock, feed,
                    _ => ProposeAsync(planner, request.CopyInput(), plannerCancellation.Token), Events, cancellationToken,
                    reply => { if (reply.Status == PlannerReplyStatus.Completed) gate.ConfirmResponse(request); }).ConfigureAwait(false);
                if (result.Completed)
                {
                    var reply = result.Value!;
                    adoption = gate.Adopt(request, reply.CompletedJson ?? [], cancellationToken);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        // Cancellation can arrive after the monitor's final unit or during
                        // current authority checks. Retain a ready adoption failure too.
                        run.Evaluate(candidates: adoption.TerminalEvent is { } ready ? [ready] : [], cancelled: true);
                    }
                    else
                    {
                        if (adoption.TerminalEvent is not { } terminal) return new(adoption, false, true);
                        // The preceding monitor already synchronized and arbitrated its units.
                        // A ready terminal adoption error must not open another capture window
                        // after its permit has closed or wait until the global Run deadline.
                        run.Evaluate(candidates: [terminal], cancelled: cancellationToken.IsCancellationRequested);
                    }
                }
            }
            catch (Exception exception)
            {
                // Adoption can fail after the monitor's last clock read. The arbiter must
                // consume queued clock/contract evidence and close authority before cleanup.
                run.RecordException(exception);
                run.Evaluate(candidates: [exception is RunFailureException failure ? failure.Cause :
                    new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Runner)],
                    cancelled: cancellationToken.IsCancellationRequested);
            }
            // RunSession is already closed. Late results cannot pass gate.Adopt, even if cancellation is ignored.
            var released = false;
            try
            {
                // Only cleanup uses a fresh physical clock: a rejected execution clock must
                // neither skip the owned-input release attempt nor make it unbounded.
                released = await FiniteOperation.RunAsync(new MonotonicClock(), run.Limits.CleanupTimeout,
                    releaseOwnedInputs, CancellationToken.None, run.RecordException).ConfigureAwait(false);
            }
            catch (Exception exception) { run.RecordException(exception); /* Driver maps false to postprocessing evidence. */ }
            gate.Interrupt(request);
            return new(adoption, true, released);
        }
        finally
        {
            // Cancellation is a notification, never permission for a hung provider
            // callback to retain the owner. Observe late faults without reopening the Run.
            var interrupt = plannerCancellation.CancelAsync();
            try { await interrupt.WaitAsync(run.Limits.CleanupTimeout).ConfigureAwait(false); }
            catch (Exception exception)
            {
                run.RecordException(interrupt.Exception ?? exception);
                _ = interrupt.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private static ValueTask<PlannerReply> ProposeAsync(
        IPlanner<PlannerInputDocument, PlannerReply> planner, PlannerInputDocument input, CancellationToken token)
        // Even a provider that blocks before returning its ValueTask must leave
        // the serialized owner free to observe failure, stop and deadlines.
        => new(Task.Run(async () =>
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var reply = await planner.DecideAsync(input, token).ConfigureAwait(false);
            if (reply is null || !Enum.IsDefined(reply.Status)) return new PlannerReply(PlannerReplyStatus.OutputInvalid);
            // The backend may reuse its buffer during the post-response observation
            // join. Freeze only a bounded, complete reply, never a partial stream.
            if (reply.Status != PlannerReplyStatus.Completed) return new(reply.Status);
            return new(reply.Status, reply.CompletedJson is { Length: <= PlannerExchange.MaxBytes } bytes
                ? (byte[])bytes.Clone() : []);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { return new(PlannerReplyStatus.ConnectionFailure); }
    }, token));

    public static IReadOnlyList<RunEvent> Events(PlannerReply reply) => reply.Status switch
    {
        PlannerReplyStatus.Completed => [],
        PlannerReplyStatus.UsageLimit => [new(RunReason.PlannerUsageLimit, RunPhase.Execution, RunOrigin.Planner)],
        PlannerReplyStatus.ConnectionFailure => [new(RunReason.PlannerConnectionFailure, RunPhase.Execution, RunOrigin.Planner)],
        _ => [new(RunReason.PlannerOutputInvalid, RunPhase.Execution, RunOrigin.Planner)]
    };

}
