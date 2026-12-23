using Gua.Playtest.Core;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Compatibility entry point for a single explicit click without Recording waits.</summary>
public sealed class GuaGuardedClickReplay(Func<GuardedUiClick> owner, Action verifyOwner,
    Action<GuardedUiReceipt> record, TimeSpan pollInterval) : IReplayPlayback
{
    private readonly GuaGuardedUiReplay replay = new(GuardedUiReplayPolicy.SingleClick, owner,
        _ => throw new InvalidOperationException("GuardedReplayAlreadyUsed"), verifyOwner,
        _ => { }, (_, receipt) => record(receipt), pollInterval);

    public static bool SupportsRecording(ReplayBatch batch) => GuardedUiReplayPolicy.SingleClick.Supports(batch);
    public ReplayCheck Check(ReplayBatch batch, bool starting = true) => replay.Check(batch, starting);
    public ValueTask<ReplayReceipt> PlayAsync(ReplayBatch batch, IReplayCalls calls, CancellationToken token)
        => replay.PlayAsync(batch, calls, token);
}
