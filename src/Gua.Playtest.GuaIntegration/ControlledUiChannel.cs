using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;

namespace Gua.Playtest.GuaIntegration;

// The guarded SDK's UI helpers in 1.5.5 discard the envelope before the
// caller can reject a simultaneous error and result. A controlled Run must
// not advance on such a reply. Keep the original UI endpoint and profile
// separate from the Debug session that owns the clock.
internal sealed class ControlledUiChannel : IDisposable
{
    internal sealed class Rejection(string code) : Exception("UiRejected")
    {
        internal string? Code { get; } = GuardedUiClick.SafeCode(code);
    }

    private readonly GameTimeChannel channel;
    private readonly GuaGameTime time;
    private readonly bool treeItems;
    internal ulong MinimumFrame => time.PublishedFrame;
    internal bool CanStep => time.Stepping && time.Active;
    internal JsonElement? Completion { get; private set; }

    internal ControlledUiChannel(Uri endpoint, TimeSpan timeout, int maxBytes, Action verify,
        BridgeSessionIdentity identity, GuaGameTime time)
    {
        this.time = time;
        channel = new(endpoint, timeout, maxBytes, verify);
        try
        {
            using var deadline = new CancellationTokenSource(timeout);
            var version = GuaVersion.Parse(Exchange(new() { ["type"] = "get_version" }, deadline.Token).GetRawText());
            version.EnsureCompatible("2", 1, ["observe_v1", "guarded_dispatch_v1"]);
            treeItems = version.Capabilities.Contains("semantic_ui_tree_v3") &&
                version.Capabilities.Contains("ui_tree_items_v1");
            var snapshot = Exchange(new() { ["type"] = "get_observe_snapshot" }, deadline.Token).GetProperty("document");
            if (snapshot.GetProperty("sourceId").GetString() != identity.SourceId ||
                snapshot.GetProperty("sessionEpoch").GetUInt64() != identity.SessionEpoch ||
                snapshot.GetProperty("profile").GetString() != identity.Profile)
                throw new InvalidDataException("UiOwnerMismatch");
        }
        catch { channel.Dispose(); throw; }
    }

    private JsonElement Exchange(JsonObject request, CancellationToken token, Action? before = null) =>
        channel.ExchangeAsync(request, token, before).AsTask().GetAwaiter().GetResult();

    internal string Actions() => Exchange(new() { ["type"] = "get_game_input_actions" }, default).GetRawText();

    private static JsonObject Request(string type, GuaDispatchGuard guard) => new()
    {
        ["type"] = type, ["expectedSessionEpoch"] = guard.SessionEpoch,
        ["expectedRevision"] = guard.Revision, ["expectedProfile"] = (int)guard.Profile
    };

    internal static bool IsDispatch(string type) => type is "guarded_click_node" or "guarded_focus_node" or
        "guarded_set_value" or "guarded_set_checked" or "guarded_select" or "guarded_scroll" or
        "guarded_press_key" or "guarded_expand" or "guarded_collapse";

    internal GuardedUiReceipt Send(GuardedUiReceipt initial, GuaDispatchGuard guard,
        GuaActionRequest request, Action before, CancellationToken token)
    {
        var type = request.Action switch
        {
            GuaActionType.Click => "guarded_click_node",
            GuaActionType.Focus => "guarded_focus_node",
            _ => "guarded_" + initial.ActionId
        };
        if (!IsDispatch(type)) throw new InvalidOperationException("UnsupportedUiCommand");
        if (request.Action is GuaActionType.Expand or GuaActionType.Collapse &&
            (!treeItems || !string.IsNullOrEmpty(request.Value) || !string.IsNullOrEmpty(request.Key) ||
             request is not { BoolValue: false, DeltaX: 0, DeltaY: 0, Modifiers: 0, ScrollUnit: 0, Sensitive: false }))
            return initial with { DispatchError = treeItems ? "invalid_value" : "unsupported" };
        var command = Request(type, guard);
        command["nodeId"] = initial.NodeId;
        switch (request.Action)
        {
            case GuaActionType.SetValue: command["value"] = request.Value; command["sensitive"] = request.Sensitive; break;
            case GuaActionType.SetChecked: command["checked"] = request.BoolValue; break;
            case GuaActionType.Select: command["value"] = request.Value; break;
            case GuaActionType.Scroll:
                command["deltaX"] = request.DeltaX;
                command["deltaY"] = request.DeltaY;
                command["scrollUnit"] = request.ScrollUnit;
                break;
            case GuaActionType.PressKey: command["key"] = request.Key; command["modifiers"] = request.Modifiers; break;
        }
        bool began = false, declined = false;
        try
        {
            var result = Exchange(command, token, () =>
            {
                try { before(); began = true; }
                catch { declined = true; throw; }
            });
            var id = result.GetProperty("requestId").GetUInt64();
            if (id is 0 or > 9007199254740991) throw new InvalidDataException("UiReceiptInvalid");
            return initial with { DispatchBegan = true, State = GuaRemoteDispatchState.Enqueued, RequestId = id, Reason = "enqueued" };
        }
        catch (Exception) when (declined) { return initial with { DispatchError = "pre-dispatch-rejected" }; }
        catch (Rejection error) when (began)
        { return initial with { DispatchBegan = true, DispatchError = error.Code, Reason = "host-rejected" }; }
        catch (Exception) when (began)
        { return initial with { DispatchBegan = true, State = GuaRemoteDispatchState.Uncertain, Reason = "unconfirmed" }; }
    }

    internal GuardedUiReceipt Poll(GuardedUiReceipt receipt, GuaObservationProfile profile, GuaActionType action)
    {
        var command = Request("guarded_poll_action", new(receipt.SessionEpoch, profile, receipt.Revision, receipt.SourceId));
        command["requestId"] = receipt.RequestId;
        try
        {
            var result = Exchange(command, default);
            if (result.ValueKind == JsonValueKind.Null) return receipt;
            if (result.GetProperty("requestId").GetUInt64() != receipt.RequestId ||
                result.GetProperty("sessionEpoch").GetUInt64() != receipt.SessionEpoch ||
                result.GetProperty("nodeId").GetString() != receipt.NodeId ||
                result.GetProperty("action").GetInt32() != (int)action ||
                result.GetProperty("frameSequence").GetUInt64() < MinimumFrame ||
                result.GetProperty("value").ValueKind != JsonValueKind.String)
                throw new InvalidDataException("UiCompletionMismatch");
            _ = result.GetProperty("revision").GetUInt64();
            _ = result.GetProperty("sensitive").GetBoolean();
            var completed = receipt with { State = GuaRemoteDispatchState.Completed, Reason = "host-completed",
                Succeeded = result.GetProperty("succeeded").GetBoolean(), GuaErrorCode = result.GetProperty("error").GetInt32() };
            Completion = result;
            return completed;
        }
        catch { return receipt with { State = GuaRemoteDispatchState.Uncertain, Reason = "unconfirmed" }; }
    }

    public void Dispose() => channel.Dispose();
}
