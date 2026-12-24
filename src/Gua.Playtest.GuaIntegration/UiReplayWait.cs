using System.Text;
using System.Text.Json;
using Gua.Core;
using Gua.Playtest.Core;
using Gua.Testing;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Describe Gua v1 wait reads without interpreting the expected value
/// or implementing a second wait loop. Only a pending wait constrains a tree read.</summary>
internal sealed class UiReplayWait(GuaRecording recording, IReadOnlyCollection<string> supplies)
{
    private (string Id, string Field, string Type)? pending = At(recording, 0);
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

    private static (string Id, string Field, string Type)? At(GuaRecording source, int index) =>
        index < source.Steps.Count ? Read(source.Steps[index].WaitCondition) : null;

    internal void Resolved() => pending = null;
    internal void Succeeded(int completed) => pending = At(recording, completed);
    internal bool MatchesEpoch(ulong epoch) => observedEpoch is null || observedEpoch == epoch;

    // Gua requests extra snapshots when building failure messages. Refuse
    // those before queuing a Runner read. Only a real wait needs a tree.
    internal void BeforeTreeRead()
    {
        if (supplies.Count != 0 && pending is null) throw new JsonException("ReplayDiagnosticUnavailable");
    }

    private bool Echoes(string? text) => text is not null && supplies.Any(value =>
        !string.IsNullOrEmpty(value) && text.Contains(value, StringComparison.Ordinal));

    internal GuaQueryResult CheckQuery(GuaQueryResult result)
    {
        // An ambiguous selector makes Gua describe the returned candidates.
        if (supplies.Count != 0 && (Echoes(result.Error) || result.Matches.Any(match =>
            Echoes(match.Id) || Echoes(match.Role) || Echoes(match.Label) || Echoes(match.ParentId))))
            throw new ReplayPrivateObservationException();
        return result;
    }

    private bool Echoes(JsonElement element)
    {
        // Check decoded text too. The SDK can include both the initial wait
        // snapshot and the last observed value in a timeout diagnostic.
        return element.ValueKind switch
        {
            JsonValueKind.String => Echoes(element.GetString()),
            JsonValueKind.Array => element.EnumerateArray().Any(Echoes),
            JsonValueKind.Object => element.EnumerateObject().Any(p => Echoes(p.Name) || Echoes(p.Value)),
            _ => false
        };
    }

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
        if (supplies.Count != 0 && Echoes(tree)) throw new ReplayPrivateObservationException();
        // Only value permits several scalar types in the UI schema. Gua 1.4.1
        // would stringify numbers and booleans before comparing with a string.
        if (pending is { Field: "value", Id: var id } && nodes.EnumerateArray().Any(n => n.GetProperty("id").ValueEquals(id) &&
            n.TryGetProperty("value", out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
            throw new ReplayObservationTypeMismatchException();
        return json;
    }
}
