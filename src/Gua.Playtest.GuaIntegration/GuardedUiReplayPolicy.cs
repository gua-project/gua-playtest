using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Playtest.Core;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Frozen intersection of Scenario and Environment permissions. A Recording
/// may request a wait, but cannot grant the corresponding observation permission.</summary>
public sealed class GuardedUiReplayPolicy
{
    private readonly HashSet<string> actions;
    private readonly JsonObject[] reads;
    private readonly Dictionary<string, string> secrets = new(StringComparer.Ordinal);
    private readonly bool singleClick;
    internal int MaxNodes { get; }
    internal int MaxBytes { get; }
    /// <summary>The load control is approved only for the single preparation operation.</summary>
    public string? SetupTargetId { get; init; }
    internal static GuardedUiReplayPolicy SingleClick { get; } = new(["click"], [], int.MaxValue, int.MaxValue, true);

    public GuardedUiReplayPolicy(IEnumerable<string> actionIds, IEnumerable<JsonObject> permittedReads, int maxNodes, int maxBytes)
        : this(actionIds, permittedReads, maxNodes, maxBytes, false) { }

    /// <summary>Explicit supplies from a trusted local host. Only a sensitive
    /// set_value with a fixed node ID may consume one.</summary>
    public GuardedUiReplayPolicy(IEnumerable<string> actionIds, IEnumerable<JsonObject> permittedReads, int maxNodes, int maxBytes,
        IReadOnlyDictionary<string, string> supplies) : this(actionIds, permittedReads, maxNodes, maxBytes, false)
    {
        foreach (var pair in supplies) secrets.Add(pair.Key, pair.Value);
    }

    internal string? ResolveSecret(string key) => secrets.GetValueOrDefault(key);
    internal IReadOnlyCollection<string> Supplies => secrets.Values;
    internal bool MatchesSupply(GuaRecordingStep step, GuaActionRequest request) =>
        request.Sensitive == step.Sensitive && (!step.Sensitive || request.Action == GuaActionType.SetValue &&
        request.NodeId == step.Target!.Id && request.Value == ResolveSecret(step.SecretKey!));

    private GuardedUiReplayPolicy(IEnumerable<string> actionIds, IEnumerable<JsonObject> permittedReads, int maxNodes, int maxBytes, bool singleClick)
    {
        if (maxNodes <= 0 || maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxNodes));
        actions = actionIds.ToHashSet(StringComparer.Ordinal);
        reads = permittedReads.Select(read => read.DeepClone().AsObject()).ToArray();
        MaxNodes = maxNodes; MaxBytes = maxBytes;
        this.singleClick = singleClick;
    }

    public bool Supports(ReplayBatch batch)
    {
        try { _ = Parse(batch); return true; }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidDataException or OverflowException)
        { return false; }
    }

    internal GuaRecording Parse(ReplayBatch batch)
    {
        if (batch.Timing != "conditionSynchronized" || batch.BeforeStep < 0 || batch.Count is < 1 or > 1000 ||
            batch.OffsetBaseMilliseconds < 0 || batch.Timeout <= TimeSpan.Zero || batch.Timeout > TimeSpan.FromDays(1) ||
            singleClick && (batch.BeforeStep != 0 || batch.Count != 1 || batch.OffsetBaseMilliseconds != 0))
            throw new InvalidDataException("GuardedReplayUnsupported");
        var recording = GuaUiReplay.Parse(batch);
        if (UiReplayWait.HasPrivateArguments(recording, Supplies))
            throw new InvalidDataException("GuardedReplayUnsupported");
        // PreferConditions substitutes a recorded wait for that step's relative
        // delay. Keep all waits and rebase only on the preceding recorded offset.
        long previous = 0, delay = 0;
        foreach (var step in recording.Steps)
        {
            if (!actions.Contains(step.Action.ToString()) || !Enum.IsDefined(step.Action) ||
                step.Target is not { CurrentFocus: false } target ||
                step.CoordinateFallback is not null ||
                step.Sensitive && (target.Id is null || step.Action != GuaRecordedAction.set_value ||
                    !GuaUiReplay.ValidSupply(ResolveSecret(step.SecretKey!))) ||
                singleClick && (target.Id is null || step.WaitCondition is not null) ||
                target.Id is { } id && (!Identifier(id) || target.Role is not null || id == SetupTargetId) ||
                step.Action is GuaRecordedAction.click or GuaRecordedAction.focus or GuaRecordedAction.scroll && step.Value is not null)
                throw new InvalidDataException("GuardedReplayUnsupported");
            if (step.WaitCondition is { } wait)
            {
                if (!PermittedWait(wait)) throw new InvalidDataException("GuardedReplayWaitDenied");
            }
            else delay = checked(delay + (step.RelativeMilliseconds - previous));
            previous = step.RelativeMilliseconds;
        }
        if (delay >= batch.Timeout.TotalMilliseconds) throw new InvalidDataException("GuardedReplayWindowExceeded");
        return recording;
    }

    private static bool Identifier(string id) => id.Length is > 0 and <= 128 &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    private bool PermittedWait(string wait)
    {
        if (UiReplayWait.Read(wait) is not { } required || !Identifier(required.Id)) return false;
        var read = new JsonObject
        {
            ["target"] = new JsonObject { ["source"] = "ui", ["selector"] = IdSelector(required.Id) },
            ["region"] = "standard", ["field"] = required.Field,
            ["valueType"] = new JsonObject { ["type"] = required.Type }
        };
        return reads.Any(allowed => JsonNode.DeepEquals(read, allowed));
    }

    private static JsonObject IdSelector(string id) => new() { ["id"] = new JsonObject { ["value"] = id } };
    internal static JsonObject Selector(GuaRecordingTarget target)
    {
        if (target.Id is { } id) return IdSelector(id);
        var selector = new JsonObject { ["role"] = new JsonObject { ["value"] = target.Role } };
        if (target.Name is { } name) selector["name"] = new JsonObject { ["value"] = name };
        if (target.Scope is { } scope) selector["scope"] = new JsonObject { ["parentId"] = scope };
        return selector;
    }
}
