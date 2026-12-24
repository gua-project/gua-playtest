using System.Text.Json;
using Gua.Playtest.Core;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Describe Gua v1 wait reads without interpreting the expected value
/// or implementing a second wait loop. Only a pending wait constrains a tree read.</summary>
internal sealed class UiReplayWait(GuaRecording recording)
{
    private string? valueId = ValueId(recording, 0);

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
    internal void Verify(string json)
    {
        if (valueId is null) return;
        using var document = JsonDocument.Parse(json);
        Verify(document.RootElement.GetProperty("nodes"));
    }

    internal void Verify(JsonElement nodes)
    {
        // Only value permits several scalar types in the UI schema. Gua 1.4.1
        // would stringify numbers and booleans before comparing with a string.
        if (valueId is { } id && nodes.EnumerateArray().Any(n => n.GetProperty("id").ValueEquals(id) &&
            n.TryGetProperty("value", out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)))
            throw new ReplayObservationTypeMismatchException();
    }
}
