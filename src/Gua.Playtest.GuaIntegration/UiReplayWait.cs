using System.Text;
using System.Text.Json;
using Gua.Core;
using Gua.Playtest.Core;
using Gua.Testing;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Describe Gua v1 wait reads without interpreting the expected value
/// or implementing a second wait loop. Only a pending wait constrains a tree read.</summary>
internal sealed class UiReplayWait(GuaRecording recording)
{
    private string? valueId = ValueId(recording, 0);
    private ulong? observedEpoch;

    internal static (string Id, string Field, string Type)? Read(string? wait)
    {
        if (wait is null) return null;
        var parts = wait.Split(':', 4);
        if (parts.Length != (parts[0] is "text" or "value" ? 3 : 2)) return null;
        var id = Uri.UnescapeDataString(parts[1]);
        if (string.IsNullOrWhiteSpace(id)) return null;
        var field = parts[0] switch
        {
            "visible" or "hidden" => "visible", "enabled" or "disabled" => "enabled",
            "focused" or "unfocused" => "state.focused", "checked" or "unchecked" => "state.checked",
            "text" or "value" => parts[0], _ => null
        };
        return field is null ? null : (id, field, parts.Length == 3 ? "string" : "bool");
    }

    private static string? ValueId(GuaRecording source, int index) =>
        index < source.Steps.Count && Read(source.Steps[index].WaitCondition) is { Field: "value" } read ? read.Id : null;

    internal void Resolved() => valueId = null;
    internal void Succeeded(int completed) => valueId = ValueId(recording, completed);
    internal bool MatchesEpoch(ulong epoch) => observedEpoch is null || observedEpoch == epoch;

    internal void RequireEpoch(ulong epoch)
    {
        if (!MatchesEpoch(epoch)) throw new InvalidDataException("ReplayTreeChanged");
        observedEpoch = epoch;
    }

    // Validate the exact sample returned to Gua. A later, valid selector
    // resolution cannot establish the identity of a previous wait sample.
    internal string ReadTree(IGuaContext context, GuardedUiReplayPolicy? policy = null)
    {
        var before = context.GetContextStatus();
        var json = context.GetUiTreeJson();
        var after = context.GetContextStatus();
        if ((policy is not null && Encoding.UTF8.GetByteCount(json) > policy.MaxBytes) ||
            !GuaDistribution.ValidateJson("ui-tree.schema.json", json))
            throw new InvalidDataException("ReplayTreeInvalid");
        using var document = JsonDocument.Parse(json);
        var tree = document.RootElement;
        var nodes = tree.GetProperty("nodes");
        if ((policy is not null && nodes.GetArrayLength() > policy.MaxNodes) ||
            nodes.EnumerateArray().Select(n => n.GetProperty("id").GetString()).Distinct(StringComparer.Ordinal).Count() != nodes.GetArrayLength() ||
            !MatchesEpoch(before.SessionEpoch) || before.SessionEpoch != after.SessionEpoch || before.Revision != after.Revision ||
            tree.GetProperty("revision").GetUInt64() != after.Revision ||
            tree.TryGetProperty("sessionEpoch", out var epoch) && epoch.GetUInt64() != after.SessionEpoch)
        {
            if (policy is null) throw new InvalidOperationException("ReplayQueryChanged");
            throw new InvalidDataException("ReplayTreeChanged");
        }
        observedEpoch = after.SessionEpoch;
        // Only value permits several scalar types in the UI schema. Gua 1.4.1
        // would stringify numbers and booleans before comparing with a string.
        if (valueId is { } id && nodes.EnumerateArray().Any(n => n.GetProperty("id").ValueEquals(id) &&
            n.TryGetProperty("value", out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
            throw new ReplayObservationTypeMismatchException();
        return json;
    }
}
