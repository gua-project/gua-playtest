using System.Text.Json;
using Gua.Core;
using Gua.Playtest.Core;
using Gua.Testing;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Gua owns relative delays, waits, strict target resolution and correlated
/// completion. Each step borrows a fresh single-attempt guard from the prepared owner.</summary>
public sealed class GuaGuardedUiReplay(GuardedUiReplayPolicy policy, Func<GuardedUiClick> owner,
    Action<CancellationToken> advance, Action verifyOwner, Action<GuardedUiClick> verifyDispatch,
    Action<int, GuardedUiReceipt> record, TimeSpan pollInterval,
    Func<CancellationToken, Action, ValueTask>? step = null) : IReplayPlayback
{
    private int next;
    private ReplayBatch? approved;
    public ReplayCheck Check(ReplayBatch batch, bool starting = true)
    {
        if (starting || !ReferenceEquals(approved, batch))
        {
            if (batch.BeforeStep != Volatile.Read(ref next) || !policy.Supports(batch) ||
                pollInterval <= TimeSpan.Zero || pollInterval > TimeSpan.FromSeconds(1)) return ReplayCheck.Unsupported;
            approved = batch;
        }
        verifyOwner();
        return ReplayCheck.Approved;
    }

    public ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token)
    {
        // Only a fully confirmed batch makes its next contiguous range available.
        if (batch.BeforeStep < 0 || Interlocked.CompareExchange(ref next, -1, batch.BeforeStep) != batch.BeforeStep)
            throw new InvalidOperationException("GuardedReplayAlreadyUsed");
        return new(Task.Run(async () =>
        {
            var recording = policy.Parse(batch);
            if (pollInterval <= TimeSpan.Zero || pollInterval > TimeSpan.FromSeconds(1)) throw new ArgumentOutOfRangeException(nameof(pollInterval));
            using var gate = new UiReplayGate(calls, token);
            var context = new Context(policy, owner, advance, verifyOwner, verifyDispatch, record, batch.BeforeStep,
                recording, calls, gate, token, step);
            try
            {
                await GuaReplayer.ReplayAsync(context, recording, new GuaReplayOptions
                {
                    TimingMode = GuaReplayTimingMode.PreferConditions, ActionTimeout = batch.Timeout,
                    PollInterval = pollInterval, FailOnCoordinateFallback = true, SecretResolver = policy.ResolveSecret
                }, gate.Token).ConfigureAwait(false);
                if (context.Completed == batch.Count) Volatile.Write(ref next, checked(batch.BeforeStep + batch.Count));
                return new ReplayReceipt(ReplayReceiptStatus.Succeeded, context.Completed, true);
            }
            catch (ReplayDispatchClosedException)
            { return new ReplayReceipt(ReplayReceiptStatus.Succeeded, context.Completed, true); }
            catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == gate.Token)
            { throw new OperationCanceledException(token); }
            catch (Exception error) when (gate.Omitted(error))
            { return new ReplayReceipt(ReplayReceiptStatus.Succeeded, context.Completed, true); }
            catch (GuaActionException error)
            {
                var status = context.Uncertain || error.Kind is not (GuaActionFailureKind.Failed or GuaActionFailureKind.Rejected)
                    ? ReplayReceiptStatus.Unconfirmed : ReplayReceiptStatus.Failed;
                return new ReplayReceipt(status, context.Completed, true, error);
            }
            catch (GuaAssertionException error)
            { return new ReplayReceipt(ReplayReceiptStatus.Failed, context.Completed, true, error); }
            catch (Exception error) when (error is not OperationCanceledException && context.Uncertain)
            { return new ReplayReceipt(ReplayReceiptStatus.Unconfirmed, context.Completed, true, error); }
        }, token));
    }

    private sealed class Context(GuardedUiReplayPolicy policy, Func<GuardedUiClick> owner, Action<CancellationToken> advance,
        Action verify, Action<GuardedUiClick> verifyDispatch, Action<int, GuardedUiReceipt> record, int start,
        GuaRecording recording, IReplayCalls calls, UiReplayGate gate, CancellationToken token,
        Func<CancellationToken, Action, ValueTask>? step) : IGuaContext
    {
        private GuardedUiClick? active;
        private bool pending;
        private readonly UiReplayWait wait = new(recording, policy.Supplies);
        private string? source;
        public int Completed { get; private set; }
        public bool Uncertain => active?.Receipt?.State == GuaRemoteDispatchState.Uncertain;
        private GuardedUiClick CurrentOwner()
        {
            // A consistent tree from another session still cannot authorize
            // this prepared dispatch. Advancing may replace the guard only.
            var click = owner();
            if (step is not null && !click.CanStep) throw new InvalidOperationException("ReplayStepOwnerRequired");
            source ??= click.SourceId;
            if (source != click.SourceId) throw new InvalidDataException("ReplayTreeChanged");
            wait.RequireEpoch(click.SessionEpoch);
            return click;
        }

        private T Read<T>(Func<IGuaContext, ulong, T> read) => calls.ReadAsync(() =>
        {
            gate.CheckRead();
            verify();
            var current = CurrentOwner();
            return current.ReadForRecording(context => read(context, current.MinimumFrame));
        }, token).AsTask().GetAwaiter().GetResult();

        public GuaVersion GetVersion() => Read((c, _) => c.GetVersion());
        public GuaContextStatus GetContextStatus() => Read((c, _) => c.GetContextStatus());
        public string GetUiTreeJson()
        {
            wait.BeforeTreeRead();
            // Once the host has rejected the action, this read is diagnostic
            // only. Keep SDK fallback outside the Runner's failure channel.
            if (active?.Receipt is { State: GuaRemoteDispatchState.Rejected }
                or { State: GuaRemoteDispatchState.Completed, Succeeded: false })
                throw new JsonException("ReplayDiagnosticUnavailable");
            return Read((c, minimumFrame) => wait.ReadTree(c, policy, minimumFrame));
        }

        public GuaQueryResult Query(GuaSelector selector)
        {
            // Target resolution follows the wait. Failure diagnostics can ask
            // for a tree too, including after the last action.
            wait.Resolved();
            var target = recording.Steps[Completed].Target!;
            if (selector != BridgeSelectors.Ui(GuardedUiReplayPolicy.Selector(target)))
                throw new InvalidOperationException("ReplaySelectorChanged");
            return Read((c, _) => wait.CheckQuery(c.Query(selector)));
        }

        public GuaActionError EnqueueAction(GuaActionRequest request, out ulong requestId)
        {
            var index = Completed;
            if (pending || index >= recording.Steps.Count || string.IsNullOrEmpty(request.NodeId) ||
                !policy.MatchesSupply(recording.Steps[index], request))
                throw new InvalidOperationException("ReplayDuplicateOrChangedSend");
            // A role/name selector can resolve to the preparation-only load
            // control even when the Recording never mentioned its ID.
            if (request.NodeId == policy.SetupTargetId)
            {
                requestId = 0;
                return GuaActionError.Unsupported;
            }
            var selector = GuardedUiReplayPolicy.Selector(recording.Steps[index].Target!);
            var absolute = start + index;
            var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var receipt = calls.SendGuardedAsync(index, published.Task, beforeSend =>
            {
                verify();
                if (absolute != 0) advance(token);
                var click = active = CurrentOwner();
                if (click.Receipt is not null) throw new InvalidOperationException("GuardedReplayAlreadyUsed");
                ObservationCallDiagnostics.Replay(30);
                GuardedUiReceipt result;
                try
                {
                    result = click.Dispatch(selector, request, () =>
                    {
                        verifyDispatch(click);
                        beforeSend();
                        gate.BeginSend();
                        pending = true;
                    }, token, published, absolute, wait);
                }
                catch { ObservationCallDiagnostics.Replay(35); throw; }
                ObservationCallDiagnostics.Replay(31, result.RequestId ?? 0, (int)result.State);
                if (result is { DispatchBegan: true, State: GuaRemoteDispatchState.Rejected })
                {
                    record(absolute, result.AwaitConfirmation());
                    return new ReplaySend<GuardedUiReceipt>(result, false)
                    { ConfirmRejection = () => record(absolute, result) };
                }
                record(absolute, result);
                return new ReplaySend<GuardedUiReceipt>(result,
                    result.State is GuaRemoteDispatchState.Enqueued or GuaRemoteDispatchState.Completed);
            }, token).AsTask().GetAwaiter().GetResult();
            requestId = receipt.RequestId ?? 0;
            return receipt.State is GuaRemoteDispatchState.Enqueued or GuaRemoteDispatchState.Completed && requestId != 0
                ? GuaActionError.None : GuaActionError.Unsupported;
        }

        public bool TryPollActionEvent(ulong requestId, out GuaActionEvent result)
        {
            var click = active ?? throw new InvalidOperationException("ReplaySendRequired");
            GuardedUiReceipt? reply = null;
            var value = calls.PollGuardedAsync(Completed, () =>
            {
                verify();
                ObservationCallDiagnostics.Replay(32, requestId);
                GuardedUiReceipt receipt;
                try { receipt = click.Poll(); }
                catch { ObservationCallDiagnostics.Replay(36, requestId); throw; }
                ObservationCallDiagnostics.Replay(33, receipt.RequestId ?? 0, (int)receipt.State);
                if (receipt.State == GuaRemoteDispatchState.Completed)
                {
                    reply = receipt;
                    record(start + Completed, receipt.AwaitConfirmation());
                }
                else if (receipt.State != GuaRemoteDispatchState.Enqueued) record(start + Completed, receipt);
                var found = click.TryRecordingEvent(requestId, out var completion);
                ObservationCallDiagnostics.Replay(34, requestId, found ? 1 : 0);
                return (found, completion, found && completion.Succeeded);
            }, () =>
            {
                // Confirmation belongs to the owner even if cancellation
                // prevents the scheduler from receiving the return value.
                if (reply is not null) record(start + Completed, reply);
            }, token).AsTask().GetAwaiter().GetResult();
            result = value.Result;
            if (value.Found)
            {
                Completed++;
                pending = false;
                if (result.Succeeded)
                {
                    // Worker thread, after the existing owner has accepted the
                    // correlated completion and before any subsequent wait/read.
                    if (step is not null && !calls.DispatchClosed.IsCancellationRequested)
                        step(token, calls.VerifyStepBoundary).AsTask().GetAwaiter().GetResult();
                    wait.Succeeded(Completed);
                    gate.Succeeded();
                }
            }
            return value.Found;
        }

        public GuaNodeState GetNodeState(string id) => throw new NotSupportedException("ReplayUsesExplicitQuery");
        public string FindNodeById(string id) => throw new NotSupportedException("ReplayUsesExplicitQuery");
        public string FindNodeByRole(string role, string? name = null) => throw new NotSupportedException("ReplayUsesExplicitQuery");
        public string FindNodeByText(string text) => throw new NotSupportedException("ReplayUsesExplicitQuery");
        public bool EnqueueClick(string id) => throw new NotSupportedException("ReplayRequiresCorrelation");
        public bool TryPollActionEvent(out GuaActionEvent result) => throw new NotSupportedException("ReplayRequiresCorrelation");
        public bool TryPollEvent(out GuaEvent result) => throw new NotSupportedException("ReplayCannotConsumeOtherEvents");
    }
}
