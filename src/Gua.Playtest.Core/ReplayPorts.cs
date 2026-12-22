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
public enum ReplayCheck { Approved, Unsupported, PermissionDenied, DefinitionChanged, SecretUnavailable, InputsNotNeutral }
public enum ReplayReceiptStatus { Succeeded, Failed, Unconfirmed }
public sealed record ReplayReceipt(ReplayReceiptStatus Status, int CompletedSteps, bool NeutralConfirmed, Exception? OriginalException = null);

/// <summary>Trusted adapter only. The scheduler is Gua's. All synchronous context operations,
/// including each actual play enqueue, must pass through calls. Callbacks must be short and bounded.
/// Owner-scoped safety release uses separate bounded cleanup authority. No alternate route,
/// retry, reset or resource acquisition is allowed here.</summary>
public interface IReplayPlayback
{
    /// <summary>Trusted scheduler policy. Simulation offsets are not real-time durations.</summary>
    bool UsesSimulationClock => false;
    ReplayCheck Check(ReplayBatch batch, bool starting = true);
    ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken cancellationToken);
}

/// <summary>Marshals Gua callbacks onto the serialized execution owner. Reads consume no action;
/// each play request uses its local batch index once, in order, at actual enqueue.</summary>
public interface IReplayCalls
{
    ValueTask<T> ReadAsync<T>(Func<T> callback, CancellationToken cancellationToken);
    ValueTask<T> SendAsync<T>(int actionIndex, Func<Action, ReplaySend<T>> callback, CancellationToken cancellationToken);
}
public sealed record ReplaySend<T>(T Value, bool Enqueued);

/// <summary>The owner revoked unsent suffix work after its verified onGoal fact.
/// The adapter must settle the actual prefix and neutralize owned inputs; this grants no result authority.</summary>
public sealed class ReplayDispatchClosedException() : Exception("ReplayDispatchClosedByGoal");
