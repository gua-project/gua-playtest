using System.Text.Json.Nodes;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Planning;

namespace Gua.Playtest.Runner.Exploration;

/// <summary>Trusted independent public projection plus private reads, all from the indicated capture.
/// The host must retain source continuity and never derive public data from private judgement reads.</summary>
public sealed record ExploreObservation(RunObservation Run, ProjectedPlannerState Public, ProgressObservation Progress);
public interface IExploreObservationFeed
{
    ValueTask<ExploreObservation> CaptureAsync(CancellationToken cancellationToken);
    ValueTask WaitForChangeAsync(CancellationToken cancellationToken);
}
/// <summary>Rebuild the independent public source after a lost baseline. The returned
/// frame carries a new full boundary, never a reconstruction of the missing interval.</summary>
public interface IExploreResynchronizingFeed : IExploreObservationFeed
{
    ValueTask<ExploreObservation> CaptureFullAsync(CancellationToken cancellationToken);
}
public enum ExploreWorkStatus { Completed, NotSent, Failed, Unconfirmed }
public sealed record ExploreReceipt(ExploreWorkStatus Status, bool InputsNeutral, Exception? OriginalException = null);
public sealed record ExploreSend<T>(T Value, bool Sent);
/// <summary>The owner verified OnGoal and cancelled this still-unsent suffix.
/// Stop sending, settle only the actual prefix, and release owned inputs before returning Completed.</summary>
public sealed class ExploreDispatchClosedByGoalException() : Exception("ExploreDispatchClosedByGoal");

/// <summary>Worker calls are marshalled onto the serialized Run owner. The send callback invokes beforeSend
/// immediately before its actual side effect, exactly once. Callbacks must return promptly and perform no async work.</summary>
public interface IExploreCalls
{
    ValueTask<T> ReadAsync<T>(Func<T> read, CancellationToken cancellationToken);
    ValueTask<T> SendAsync<T>(int index, Func<Action, ExploreSend<T>> send, CancellationToken cancellationToken);
    /// <summary>Dedicated transport. Publish immediately after the one-shot
    /// guard, before blocking on the reply. No further owner access is allowed.</summary>
    ValueTask<T> SendGuardedAsync<T>(int index, Task published, Func<Action, ExploreSend<T>> send, CancellationToken cancellationToken)
        => SendAsync(index, send, cancellationToken);
    /// <summary>Poll the dedicated channel only. The poll cannot dispatch or touch Run authority.</summary>
    ValueTask<T> PollGuardedAsync<T>(Func<T> poll, CancellationToken cancellationToken) => ReadAsync(poll, cancellationToken);
}
/// <summary>Trusted host work, not a Planner capability. Uses the existing Gua implementations of execute,
/// observe and condition wait; confirms all sent requests and normal owned input release before Completed.
/// It cannot repair a decision, restart/reset, change Goal conditions or dispatch outside calls.SendAsync.</summary>
public interface IExploreWork
{
    ValueTask<ExploreReceipt> ExecuteAsync(JsonObject approvedDecision, IExploreCalls calls, CancellationToken cancellationToken);
    /// <summary>Publish retained evidence only after the owner accepts an execute result.
    /// This notification grants no read, dispatch or decision authority.</summary>
    void OnExecutionConfirmed() { }
}
