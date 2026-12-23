using System.Text;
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
    Action<int, GuardedUiReceipt> record, TimeSpan pollInterval) : IReplayPlayback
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
                recording, calls, gate, token);
            try
            {
                await GuaReplayer.ReplayAsync(context, recording, new GuaReplayOptions
                {
                    TimingMode = GuaReplayTimingMode.PreferConditions, ActionTimeout = batch.Timeout,
                    PollInterval = pollInterval, FailOnCoordinateFallback = true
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
        GuaRecording recording, IReplayCalls calls, UiReplayGate gate, CancellationToken token) : IGuaContext
    {
        private GuardedUiClick? active;
        private bool pending;
        private string? valueWaitId = ValueWaitId(recording.Steps[0]);
        private static string? ValueWaitId(GuaRecordingStep step) =>
            GuardedUiReplayPolicy.WaitRead(step.WaitCondition) is { Field: "value" } read ? read.Id : null;
        public int Completed { get; private set; }
        public bool Uncertain => active?.Receipt?.State == GuaRemoteDispatchState.Uncertain;
        private T Read<T>(Func<IGuaContext, T> read) => calls.ReadAsync(() =>
        {
            gate.CheckRead();
            verify();
            return owner().ReadForRecording(read);
        }, token).AsTask().GetAwaiter().GetResult();

        public GuaVersion GetVersion() => Read(c => c.GetVersion());
        public GuaContextStatus GetContextStatus() => Read(c => c.GetContextStatus());
        public string GetUiTreeJson() => Read(c =>
        {
            var before = c.GetContextStatus();
            var json = c.GetUiTreeJson();
            var after = c.GetContextStatus();
            if (Encoding.UTF8.GetByteCount(json) > policy.MaxBytes || !GuaDistribution.ValidateJson("ui-tree.schema.json", json))
                throw new InvalidDataException("ReplayTreeInvalid");
            using var document = JsonDocument.Parse(json);
            var tree = document.RootElement;
            var nodes = tree.GetProperty("nodes");
            if (nodes.GetArrayLength() > policy.MaxNodes ||
                nodes.EnumerateArray().Select(n => n.GetProperty("id").GetString()).Distinct(StringComparer.Ordinal).Count() != nodes.GetArrayLength() ||
                before.SessionEpoch != after.SessionEpoch || before.Revision != after.Revision ||
                tree.GetProperty("revision").GetUInt64() != after.Revision ||
                tree.TryGetProperty("sessionEpoch", out var epoch) && epoch.GetUInt64() != after.SessionEpoch)
                throw new InvalidDataException("ReplayTreeChanged");
            // Of the wait fields, only value permits several scalar types in
            // the UI schema. Gua 1.4.1 would stringify a number or boolean.
            if (valueWaitId is { } id && nodes.EnumerateArray().Any(n => n.GetProperty("id").ValueEquals(id) &&
                n.TryGetProperty("value", out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
                throw new ReplayObservationTypeMismatchException();
            return json;
        });

        public GuaQueryResult Query(GuaSelector selector)
        {
            // Target resolution follows the wait. Failure diagnostics can ask
            // for a tree too, including after the last action.
            valueWaitId = null;
            var target = recording.Steps[Completed].Target!;
            if (selector != BridgeSelectors.Ui(GuardedUiReplayPolicy.Selector(target)))
                throw new InvalidOperationException("ReplaySelectorChanged");
            return Read(c => c.Query(selector));
        }

        public GuaActionError EnqueueAction(GuaActionRequest request, out ulong requestId)
        {
            var index = Completed;
            if (pending || index >= recording.Steps.Count || string.IsNullOrEmpty(request.NodeId) || request.Sensitive)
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
                var click = active = owner();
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
                    }, token, published, absolute);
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
                    if (Completed < recording.Steps.Count) valueWaitId = ValueWaitId(recording.Steps[Completed]);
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
