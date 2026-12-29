using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Runtime;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Explicit ceilings from the effective Environment, not latency defaults.
/// Lease and execution/cleanup safety remain real-time even with a controlled simulation clock.</summary>
public sealed record GuaReplayTimingPolicy(long MaxSegmentMilliseconds, long MaxLatenessMilliseconds,
    long CleanupMilliseconds, GuaSegmentClock Clock, bool RequireApplicationTimes, bool RequireSameTickApplication);

/// <summary>Imports v2 through Gua and delegates scheduling, offsets, ordering, holds and cleanup
/// to its public Timed Segment executor. No Playtest scheduler or invented host capability.
/// The caller registers owner-scoped fallback input cleanup during host preparation.</summary>
public sealed class GuaTimedReplay : IReplayPlayback
{
    public bool UsesSimulationClock => policy.Clock == GuaSegmentClock.Simulation;
    public TimeSpan CleanupTimeout => TimeSpan.FromMilliseconds(policy.CleanupMilliseconds);
    /// <summary>Latest finished segment, suitable for GuaRecordingTrace.AttachTimedResult.
    /// Contains no input payloads. Only the Runner can decide the Run verdict.</summary>
    public GuaTimedSegmentResult? LastResult { get; private set; }
    private readonly IGuaTimedSegmentHost host;
    private readonly Func<ReplayBatch, bool, ReplayCheck> admit;
    private readonly GuaReplayTimingPolicy policy;
    private readonly Func<string, GuaGameInputValueType?>? valueType;
    private readonly Func<string, JsonElement?>? secretResolver;
    public GuaTimedReplay(IGuaTimedSegmentHost host, Func<ReplayBatch, bool, ReplayCheck> admit,
        GuaReplayTimingPolicy policy, Func<string, GuaGameInputValueType?>? valueType = null,
        Func<string, JsonElement?>? secretResolver = null)
    {
        ArgumentNullException.ThrowIfNull(host); ArgumentNullException.ThrowIfNull(admit); ArgumentNullException.ThrowIfNull(policy);
        if (policy.MaxSegmentMilliseconds is < 0 or > 60000 || policy.MaxLatenessMilliseconds is < 0 or > 60000 ||
            policy.CleanupMilliseconds is <= 0 or > 60000 || !Enum.IsDefined(policy.Clock)) throw new ArgumentException("ReplayTimingPolicyInvalid");
        this.host = host; this.admit = admit; this.policy = policy; this.valueType = valueType; this.secretResolver = secretResolver;
    }
    public ReplayCheck Check(ReplayBatch batch, bool starting = true)
    {
        Exception? providerFault = null;
        GuaTimedSegment? segment;
        try
        {
            segment = Import(batch, valueType is null ? null : name =>
            {
                try { return valueType(name); }
                catch (Exception exception) { providerFault = exception; throw; }
            });
        }
        catch (Exception exception) when (providerFault is null && exception is (JsonException or InvalidDataException or ArgumentException or
            OverflowException or InvalidOperationException or KeyNotFoundException or FormatException))
        { return ReplayCheck.Unsupported; }
        if (segment is null) return ReplayCheck.InsufficientTime;
        if (host is GuaGameTime.StepHost step && !step.Supports(segment)) return ReplayCheck.Unsupported;
        if (secretResolver is null && segment.Inputs.Any(input => input.Sensitive)) return ReplayCheck.SecretUnavailable;
        if (!host.OrderedApplication || segment.Clock == GuaSegmentClock.Simulation && string.IsNullOrWhiteSpace(host.SimulationScope) ||
            (segment.RequireApplicationTimes || segment.RequireSameTickApplication) && !host.ApplicationTimes ||
            segment.RequireSameTickApplication && !host.SameTickApplication) return ReplayCheck.Unsupported;
        return admit(batch, starting);
    }
    public ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token)
        => PlayAsync(batch, calls, token, null);

    internal ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token,
        IGuaSegmentRealtime? realtime)
        => PlaySegmentAsync(host, calls, batch.Count, () => Import(batch) ?? throw new InvalidDataException("ReplayWindowExceeded"),
            () => admit(batch, false), policy,
            secretResolver, result => LastResult = result, token, realtime);

    // Common Gua scheduling and cleanup only. Explore supplies an already
    // approved segment directly, never a fabricated Recording or Replay Plan.
    internal static ValueTask<ReplayReceipt> PlaySegmentAsync(IGuaTimedSegmentHost host, IReplayCalls calls,
        int inputCount, Func<GuaTimedSegment> segment, Func<ReplayCheck> admit, GuaReplayTimingPolicy policy,
        Func<string, JsonElement?>? secretResolver, Action<GuaTimedSegmentResult?> record, CancellationToken token,
        IGuaSegmentRealtime? realtime = null)
        => new(Task.Run(async () =>
        {
            record(null);
            using var schedule = CancellationTokenSource.CreateLinkedTokenSource(token);
            if (host is GuaGameTime.StepHost step) step.Bind(schedule.Token, calls.DispatchClosed);
            var queued = new QueuedHost(host, calls, admit, token, schedule, inputCount);
            using var goal = calls.DispatchClosed.Register(queued.StopUnsent);
            Exception? secretFault = null;
            GuaTimedSegmentResult result;
            try
            {
                result = await GuaTimedSegmentReplay.ReplayAsync(queued, segment(), secretResolver is null ? null : name =>
                {
                    try { return secretResolver(name); }
                    catch (Exception exception) { secretFault = exception; throw; }
                }, schedule.Token, realtime).ConfigureAwait(false);
            }
            catch when (secretFault is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(secretFault).Throw();
                throw;
            }
            catch (OperationCanceledException error) when (error.CancellationToken == schedule.Token && token.IsCancellationRequested)
            { throw new OperationCanceledException(token); }
            result = result with { Inputs = Array.AsReadOnly(result.Inputs.ToArray()) };
            record(result);
            if (host is GuaGameTime.StepHost controlled) controlled.RecordSegment(result);
            var count = result.Inputs.Count(i => i.ResultReceivedMilliseconds is not null && i.Succeeded is not null);
            var stopped = queued.GoalStopped && result.Outcome == GuaSegmentOutcome.Failed ||
                result.Outcome == GuaSegmentOutcome.Cancelled && calls.DispatchClosed.IsCancellationRequested && !token.IsCancellationRequested;
            var goalPrefixSucceeded = stopped && queued.OriginalException is null &&
                result.NeutralConfirmed && result.CleanupSucceeded &&
                result.Inputs.Where(i => i.SentMilliseconds is not null).All(i => i.Succeeded == true && i.ResultReceivedMilliseconds is not null) &&
                PrefixApplicationValid(result.Inputs, policy);
            var status = queued.RejectionConfirmed ? ReplayReceiptStatus.Failed
                : result.Outcome == GuaSegmentOutcome.Succeeded || goalPrefixSucceeded ? ReplayReceiptStatus.Succeeded
                : result.Inputs.Any(i => i.SentMilliseconds is not null && i.ResultReceivedMilliseconds is null)
                    ? ReplayReceiptStatus.Unconfirmed : ReplayReceiptStatus.Failed;
            return new ReplayReceipt(status, count, result.NeutralConfirmed && result.CleanupSucceeded, queued.OriginalException)
                { TimingViolation = result.Outcome == GuaSegmentOutcome.Late };
        }, token));
    private static bool PrefixApplicationValid(IReadOnlyList<GuaTimedInputResult> inputs, GuaReplayTimingPolicy policy)
    {
        double? previous = null; long previousOffset = -1;
        foreach (var input in inputs.Where(i => i.SentMilliseconds is not null))
        {
            if (input.HostAppliedMilliseconds is not { } applied)
            { if (policy.RequireApplicationTimes || policy.RequireSameTickApplication) return false; continue; }
            if (!double.IsFinite(applied) || applied < input.ScheduledMilliseconds ||
                applied - input.ScheduledMilliseconds > policy.MaxLatenessMilliseconds ||
                previous is { } prior && (applied < prior || policy.RequireSameTickApplication &&
                    input.ScheduledMilliseconds == previousOffset && applied != prior)) return false;
            previous = applied; previousOffset = input.ScheduledMilliseconds;
        }
        return true;
    }
    private GuaTimedSegment? Import(ReplayBatch batch, Func<string, GuaGameInputValueType?>? importValueType = null)
    {
        if (batch.Timing is not ("recorded" or "conditionSynchronized") || batch.OffsetBaseMilliseconds < 0)
            throw new InvalidDataException("ReplayTimingInvalid");
        var json = JsonNode.Parse(batch.RecordingJson)!.AsObject();
        var steps = json["steps"]!.AsArray();
        if (steps.Count != batch.Count || batch.Count is < 1 or > 1000) throw new InvalidDataException("ReplayRangeInvalid");
        foreach (var step in steps)
        {
            var offset = ReplayBatch.ReadOffset(step);
            if (offset < batch.OffsetBaseMilliseconds) throw new InvalidDataException("ReplayTimingInvalid");
            step!["relativeMilliseconds"] = offset - batch.OffsetBaseMilliseconds;
        }
        var duration = steps[^1]!["relativeMilliseconds"]!.GetValue<long>();
        if (duration > policy.MaxSegmentMilliseconds) throw new InvalidDataException("ReplaySegmentTooLong");
        var execution = checked((long)batch.Timeout.TotalMilliseconds - policy.CleanupMilliseconds);
        // Gua's public importer requires a strictly larger execution window.
        // Distinguish this budget refusal from malformed input or missing capabilities.
        if (execution <= duration + policy.MaxLatenessMilliseconds) return null;
        var segment = GuaTimedSegmentImport.FromRecording(json.ToJsonString(), duration, policy.MaxLatenessMilliseconds,
            execution, policy.CleanupMilliseconds, importValueType ?? valueType) with
        {
            Clock = policy.Clock, RequireApplicationTimes = policy.RequireApplicationTimes,
            RequireSameTickApplication = policy.RequireSameTickApplication
        };
        // Public playback requests may not tunnel reset/general cleanup commands. The
        // executor's own owner-scoped safety cleanup stays separate from Plan play requests.
        if (segment.Inputs.Any(i => i.Kind == GuaGameInputKind.Cleanup || i.Operation == GuaGameInputOperation.Reset))
            throw new InvalidDataException("ReplayOperationForbidden");
        GuaTimedSegmentFile.Validate(segment); return segment;
    }
    private sealed class QueuedHost(IGuaTimedSegmentHost host, IReplayCalls calls, Func<ReplayCheck> admit, CancellationToken token,
        CancellationTokenSource schedule, int count) : IGuaTimedSegmentValueHost
    {
        private int next, outstanding;
        private readonly Dictionary<ulong, int> sent = [];
        private bool cleaning;
        private bool dispatchingOnOwner;
        public Exception? OriginalException { get; private set; }
        public bool GoalStopped { get; private set; }
        public bool RejectionConfirmed { get; private set; }
        // A stopped simulation may never reach the next scheduled offset.
        // Let Gua finish the sent prefix, then use its own independent cleanup.
        public void StopUnsent()
        {
            if (Volatile.Read(ref next) < count && Volatile.Read(ref outstanding) == 0) schedule.Cancel();
        }
        private T Retain<T>(Func<T> callback)
        {
            try { return callback(); }
            catch (Exception exception) { OriginalException ??= exception; throw; }
        }
        private T Read<T>(Func<T> callback) => Retain(() => calls.ReadAsync(() => Retain(callback), token).AsTask().GetAwaiter().GetResult());
        public bool OrderedApplication => Read(() => host.OrderedApplication);
        public bool ApplicationTimes => Read(() => host.ApplicationTimes);
        public bool SameTickApplication => Read(() => host.SameTickApplication);
        public string? SimulationScope => Read(() => host.SimulationScope);
        // Gua's send guard samples its simulation clock inside the already serialized owner
        // callback. Queueing that nested read would block the owner that must pump it.
        public double SimulationMilliseconds => dispatchingOnOwner ? Retain(() => host.SimulationMilliseconds) : Read(() => host.SimulationMilliseconds);
        public string? ExecutionFailureCode => cleaning ? Retain(() => host.ExecutionFailureCode) : Read(() => host.ExecutionFailureCode);
        public void Begin(GuaTimedSegment segment) => Read(() => { host.Begin(segment); return true; });
        public void Begin(GuaTimedSegment segment, IReadOnlyList<JsonElement?> values)
            => Read(() => { if (host is IGuaTimedSegmentValueHost valueHost) valueHost.Begin(segment, values); else host.Begin(segment); return true; });
        public ulong Send(GuaTimedInput input, JsonElement? secret, Action verifySendBoundary)
        {
            ulong request;
            GuaGameTime.StepHost.RejectedInput? refusal = null;
            try { request = calls.SendTimedAsync(next, beforeSend =>
            {
                dispatchingOnOwner = true;
                try
                {
                    var id = Retain(() => host.Send(input, secret, () =>
                    {
                        var approval = admit();
                        if (approval != ReplayCheck.Approved) throw new ReplayAdmissionException(approval);
                        beforeSend(verifySendBoundary);
                    }));
                    if (id != 0)
                    {
                        if (!sent.TryAdd(id, next)) throw new InvalidOperationException("ReplayDuplicateRequestId");
                        Interlocked.Increment(ref outstanding);
                        Interlocked.Increment(ref next);
                    }
                    return new ReplaySend<ulong>(id, id != 0);
                }
                catch (GuaGameTime.StepHost.RejectedInput error) when (host is GuaGameTime.StepHost)
                {
                    refusal = error;
                    return new ReplaySend<ulong>(0, false)
                    {
                        ConfirmRejection = () => { RejectionConfirmed = true; error.Confirm(); }
                    };
                }
                finally { dispatchingOnOwner = false; }
            }, token).AsTask().GetAwaiter().GetResult(); }
            catch (ReplayDispatchClosedException) { GoalStopped = true; throw; }
            // Let the SDK run its normal safety cleanup. A refusal has no pollable ID.
            if (refusal is not null) throw refusal;
            return request;
        }
        public GuaTimedCompletion? Poll(ulong requestId)
        {
            if (cleaning) return Retain(() => host.Poll(requestId));
            // Gua can poll several equal-offset inputs in any order. Bind
            // each result to its actual send, independently of batch cleanup.
            var result = Retain(() => calls.PollAsync(sent[requestId], () =>
            {
                var completion = Retain(() => host.Poll(requestId));
                return (completion is not null, completion, completion?.Succeeded == true);
            }, token).AsTask().GetAwaiter().GetResult().Result);
            // A completed transport poll alone cannot authorize game time.
            // Only the owner can accept a result before its deadline.
            if (result is not null && host is GuaGameTime.StepHost step)
                Read(() => { step.Accepted(requestId, calls.VerifyStepBoundary); return true; });
            if (result is not null && Interlocked.Decrement(ref outstanding) == 0 && calls.DispatchClosed.IsCancellationRequested)
                StopUnsent();
            return result;
        }
        // Gua's bounded cleanup has fresh authority after caller cancellation/Run closure.
        // It never invokes Plan play requests or touches RunSession; this exact host owns its input.
        public ulong ReleaseAll() { cleaning = true; return Retain(host.ReleaseAll); }
        public bool IsNeutral => cleaning ? Retain(() => host.IsNeutral) : Read(() => host.IsNeutral);
        public void End() => Retain(() => { host.End(); return true; });
    }
}
