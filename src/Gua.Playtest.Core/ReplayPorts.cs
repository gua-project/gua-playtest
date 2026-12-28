using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Core;

/// <summary>Retained Gua Recording payload for one contiguous, complete part of a Plan.
/// OffsetBase is the preceding Recording offset, never an observed response timestamp.</summary>
public sealed record ReplayBatch(int BeforeStep, int Count, string RecordingJson, string Timing,
    long OffsetBaseMilliseconds, TimeSpan Timeout)
{
    /// <summary>Read a Gua step offset without rounding down fractional time.</summary>
    public static long ReadOffset(JsonNode? step)
    {
        if (step is JsonObject map && map["relativeMilliseconds"] is { } number && number.GetValueKind() == JsonValueKind.Number)
        {
            try
            {
                var offset = WireIntegers.Read(number.ToJsonString(), long.MaxValue);
                if (offset >= 0) return offset;
            }
            catch (ContractException) { }
        }
        throw new ArgumentException("ReplayOffsetsInvalid");
    }
}
public enum ReplayCheck { Approved, Unsupported, PermissionDenied, DefinitionChanged, SecretUnavailable, InputsNotNeutral, InsufficientTime }
public enum ReplayReceiptStatus { Succeeded, Failed, Unconfirmed }
public sealed record ReplayReceipt(ReplayReceiptStatus Status, int CompletedSteps, bool NeutralConfirmed, Exception? OriginalException = null)
{
    public bool TimingViolation { get; init; }
}

/// <summary>Trusted adapter only. The scheduler is Gua's. All synchronous context operations,
/// including each actual play enqueue, must pass through calls. Callbacks must be short and bounded.
/// Owner-scoped safety release uses separate bounded cleanup authority. No alternate route,
/// retry, reset or resource acquisition is allowed here.</summary>
public interface IReplayPlayback
{
    /// <summary>Trusted scheduler policy. Simulation offsets are not real-time durations.</summary>
    bool UsesSimulationClock => false;
    /// <summary>Real time reserved inside the batch deadline for the scheduler's own
    /// neutralization and confirmation, including when offsets use a simulation clock.</summary>
    TimeSpan CleanupTimeout => TimeSpan.Zero;
    ReplayCheck Check(ReplayBatch batch, bool starting = true);
    ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken cancellationToken);
}

/// <summary>Marshals Gua callbacks onto the serialized execution owner. Reads consume no action;
/// each play request uses its local batch index once, in order, at actual enqueue.</summary>
public interface IReplayCalls
{
    /// <summary>OnGoal closed the unsent suffix. Existing sends must still settle under their original token.</summary>
    CancellationToken DispatchClosed => CancellationToken.None;
    /// <summary>Final owner check for an advance following an accepted input receipt.</summary>
    void VerifyStepBoundary() => DispatchClosed.ThrowIfCancellationRequested();
    ValueTask<T> ReadAsync<T>(Func<T> callback, CancellationToken cancellationToken);
    /// <summary>Poll a correlated result. Timed replies may arrive out of order.
    /// A found result settles only that delivery. The batch still requires a
    /// terminal receipt and neutral inputs before successful completion.</summary>
    ValueTask<(bool Found, T Result, bool Succeeded)> PollAsync<T>(int actionIndex,
        Func<(bool Found, T Result, bool Succeeded)> callback, CancellationToken cancellationToken)
        => ReadAsync(callback, cancellationToken);
    /// <summary>Poll on a dedicated channel. The owner still adopts each
    /// correlated result before its original deadline. Publish accepted evidence
    /// at adoption, before progress observers or cancellation can close the wait.</summary>
    async ValueTask<(bool Found, T Result, bool Succeeded)> PollGuardedAsync<T>(int actionIndex,
        Func<(bool Found, T Result, bool Succeeded)> callback, Action accepted, CancellationToken cancellationToken)
    {
        var reply = await PollAsync(actionIndex, callback, cancellationToken).ConfigureAwait(false);
        if (reply.Found) accepted();
        return reply;
    }
    ValueTask<T> SendAsync<T>(int actionIndex, Func<Action, ReplaySend<T>> callback, CancellationToken cancellationToken);
    /// <summary>Dedicated transport. Publish immediately after the one-shot
    /// guard, before blocking on the reply. No further owner access is allowed.</summary>
    async ValueTask<T> SendGuardedAsync<T>(int actionIndex, Task published, Func<Action, ReplaySend<T>> callback, CancellationToken cancellationToken)
    {
        Action? confirmRejection = null;
        var result = await SendAsync(actionIndex, begin =>
        {
            var reply = callback(begin);
            confirmRejection = reply.ConfirmRejection;
            return reply;
        }, cancellationToken).ConfigureAwait(false);
        confirmRejection?.Invoke();
        return result;
    }
    /// <summary>Invoke Gua's schedule guard after admission and before consuming the attempt.
    /// A late input must never be enqueued, even when permission checks took time.</summary>
    ValueTask<T> SendTimedAsync<T>(int actionIndex, Func<Action<Action>, ReplaySend<T>> callback, CancellationToken cancellationToken)
        => SendAsync(actionIndex, begin => callback(guard => { guard(); begin(); }), cancellationToken);
}
public sealed record ReplaySend<T>(T Value, bool Enqueued)
{
    /// <summary>A definitive host rejection after dispatch can settle this
    /// delivery without advancing playback. Only the owner confirms it.</summary>
    public Action? ConfirmRejection { get; init; }
}

/// <summary>The owner revoked unsent suffix work after its verified onGoal fact.
/// The adapter must settle the actual prefix and neutralize owned inputs; this grants no result authority.</summary>
public sealed class ReplayDispatchClosedException() : Exception("ReplayDispatchClosedByGoal");

/// <summary>A host withdrew permission at the last check before dispatch.</summary>
public sealed class ReplayAdmissionException(ReplayCheck check) : Exception("ReplayAdmissionChanged")
{
    public ReplayCheck Check { get; } = check;
}

/// <summary>The observed type contradicts the authorized Replay read. Never include the observed value.</summary>
public sealed class ReplayObservationTypeMismatchException() : Exception("ReplayObservationTypeMismatch");

/// <summary>A UI sample echoes a supplied value that cannot enter SDK diagnostics.</summary>
public sealed class ReplayPrivateObservationException() : Exception("ReplayPrivateObservation");
