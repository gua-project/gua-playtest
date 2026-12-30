using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;
using static Gua.Playtest.GuaIntegration.GameInputTimeOwner;

namespace Gua.Playtest.GuaIntegration;

public sealed partial class GuaGameTime
{
    private IGameTimeChannel InputChannel => channel is GameInputTimeOwner input ? input.Wire : throw Refuse("input");
    private bool semantic, keyboard;
    // The paired Debug channel keeps the Player action map and dispatch policy.
    private GuaObservationProfile InputProfile => InputChannel.Authenticated ? GuaObservationProfile.Player : GuaObservationProfile.Debug;
    public void RequireInput(bool buttons, bool keys)
    {
        if (!Active || !Controlled || (buttons || keys) && channel is not GameInputTimeOwner ||
            buttons && !semantic || keys && !keyboard) throw Refuse("input");
    }

    private GuaDispatchGuard InputGuard(ulong revision)
        => new(acquisition!.SessionEpoch, InputProfile, revision, verifiedSource!);

    private JsonObject Guard(string type, ulong revision)
    {
        var request = Command(type);
        request["expectedSessionEpoch"] = acquisition!.SessionEpoch;
        request["expectedRevision"] = revision;
        request["expectedProfile"] = (int)InputProfile;
        return request;
    }

    private static ulong Id(JsonElement reply) => reply.GetProperty("requestId").GetUInt64() is > 0 and <= 9007199254740991
        ? reply.GetProperty("requestId").GetUInt64() : throw new InvalidDataException("InputReceiptInvalid");

    private static GuardedInputReceipt Enqueued(GuardedInputReceipt attempt, ulong id) => attempt with
    {
        RequestId = id, State = GuaRemoteDispatchState.Enqueued, Stage = ConfirmedActionStage.Enqueued,
        Status = ActionAttemptStatus.Pending, Reason = "enqueued"
    };

    private static GuardedInputReceipt Rejected(GuardedInputReceipt attempt, GameInputRejectedException failure) => attempt with
    {
        State = GuaRemoteDispatchState.Rejected, Stage = ConfirmedActionStage.DispatchAttempted,
        Status = ActionAttemptStatus.Rejected, Reason = "host-rejected", DispatchError = failure.Code
    };

    private GuardedInputReceipt Completed(GuardedInputReceipt attempt, JsonElement result)
    {
        if (Id(result) != attempt.RequestId || result.GetProperty("sessionEpoch").GetUInt64() != attempt.Guard.SessionEpoch)
            throw Refuse("input");
        var succeeded = result.GetProperty("succeeded").GetBoolean();
        var error = result.GetProperty("errorCode").GetInt32();
        return attempt with
        {
            Succeeded = succeeded, GuaErrorCode = error, State = GuaRemoteDispatchState.Completed,
            Stage = ConfirmedActionStage.HostCompleted, Reason = "host-completed",
            Status = succeeded ? ActionAttemptStatus.Succeeded : ActionAttemptStatus.Failed,
            Completion = JsonSerializer.SerializeToElement(new { completed = true, succeeded,
                requestId = attempt.RequestId, sessionEpoch = attempt.Guard.SessionEpoch, errorCode = error })
        };
    }

    // The observation owner already checked the projected action and input policy.
    // Bind the same definition and guard again on the connection holding the lease.
    internal GuardedInputReceipt Press(GuardedInputReceipt attempt, JsonElement? basis, int maxNodes,
        Action<GuardedInputReceipt> before, CancellationToken token)
    {
        bool raw = attempt.Operation == GameInputVerb.PhysicalKey;
        RequireInput(!raw, raw);
        if (!raw && attempt.Operation != GameInputVerb.Press || attempt.Guard.SourceId != verifiedSource ||
            attempt.Guard.SessionEpoch != acquisition!.SessionEpoch) throw Refuse("owner");
        gate.Wait(token);
        try
        {
            ulong revision = 0;
            if (!raw || basis.HasValue)
            {
                var map = InputChannel.ExchangeAsync(Command("get_game_input_actions"), token).AsTask().GetAwaiter().GetResult();
                var json = map.GetRawText();
                if (!(GuaDistribution.ValidateJson("game-input-actions-v2.schema.json", json) ||
                    GuaDistribution.ValidateJson("game-input-actions.schema.json", json)) ||
                    GuardedGameInput.ResolveRevision(map, attempt.Operation, attempt.Target, basis, acquisition.SessionEpoch, maxNodes)
                        is not { } currentRevision) return attempt;
                if (!raw) revision = currentRevision;
            }
            var request = Guard(raw ? "guarded_press_physical_key" : "guarded_press_game_input_action", revision);
            if (raw) { request["code"] = attempt.Target; request["leaseMs"] = 5000; }
            else { request["actionId"] = attempt.Target; request["confirmed"] = false; }
            var receipt = attempt with { Guard = InputGuard(revision) };
            VerifyLockedAsync(token).AsTask().GetAwaiter().GetResult();
            try
            {
                var reply = InputChannel.ExchangeAsync(request, token, () => before(receipt)).AsTask().GetAwaiter().GetResult();
                return Enqueued(receipt, Id(reply));
            }
            catch (GameInputRejectedException rejection) { return Rejected(receipt, rejection); }
        }
        finally { gate.Release(); }
    }

    internal GuardedInputReceipt PollPress(GuardedInputReceipt attempt, CancellationToken token,
        Action<GuardedInputReceipt>? observed = null)
    {
        gate.Wait(token);
        try
        {
            var request = Guard("guarded_poll_game_input", attempt.Guard.Revision);
            request["requestId"] = attempt.RequestId;
            var reply = InputChannel.ExchangeAsync(request, token).AsTask().GetAwaiter().GetResult();
            if (reply.GetProperty("sessionEpoch").GetUInt64() != attempt.Guard.SessionEpoch) throw Refuse("owner");
            if (!reply.GetProperty("completed").GetBoolean()) return attempt;
            var receipt = Completed(attempt, reply);
            observed?.Invoke(receipt.AwaitConfirmation());
            VerifyLockedAsync(token).AsTask().GetAwaiter().GetResult();
            return receipt;
        }
        finally { gate.Release(); }
    }
}
