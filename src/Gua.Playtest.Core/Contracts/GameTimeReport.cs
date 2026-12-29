using System.Text.Json;
using System.Text.Json.Serialization;

namespace Gua.Playtest.Core.Contracts;

/// <summary>Shareable, bounded counters only. No endpoint, owner ID, payload or host error text.</summary>
public sealed record GameTimeReport(
    string RequestedMode, string? AppliedMode, int? StepTicks, double? Scale, string[] RequiredScope,
    string[] AppliedScope, int? TickUs, long? RealElapsedUs, ulong? GameElapsedUs, ulong? AdvancedTicks,
    string? MissingReason, string InputRelease, string Restoration, string? Diagnostic, string? RealMissingReason = null)
{
    public int SchemaVersion => 1;
    public string RealInterval => "running-to-primary";
    public string GameInterval => "prepared-sample-to-final-sample-before-release";

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, NumberHandling = JsonNumberHandling.Strict
    };

    public static GameTimeReport? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        try
        {
            var item = value.Deserialize<GameTimeReport>(Options);
            if (item is null || !value.TryGetProperty("schemaVersion", out var v) || v.GetInt32() != 1 ||
                !value.TryGetProperty("realInterval", out var real) || real.GetString() != item.RealInterval ||
                !value.TryGetProperty("gameInterval", out var game) || game.GetString() != item.GameInterval ||
                item.RealElapsedUs.HasValue != (item.RealMissingReason is null) ||
                item.RealMissingReason is not (null or "no-running-interval" or "clock-unavailable") ||
                item.RequiredScope is null || item.AppliedScope is null ||
                item.TickUs.HasValue != (item.AppliedScope.Length != 0) ||
                !new GameTimeSettings(item.RequestedMode, item.StepTicks, item.Scale,
                    item.RequiredScope.Length == 0 ? null : item.RequiredScope).Valid ||
                item.AppliedMode is null && (item.RequestedMode == GameTimeSettings.Real || item.AppliedScope.Length != 0 ||
                    item.RealElapsedUs.HasValue || item.GameElapsedUs.HasValue || item.MissingReason is not ("not-started" or "unconfirmed")) ||
                item.AppliedMode is not null && item.AppliedMode != item.RequestedMode ||
                item.AppliedScope.Length > 0 && !GameTimeSettings.ScopeValid(item.AppliedScope) ||
                item.AppliedMode is GameTimeSettings.Step or GameTimeSettings.Slow &&
                    (item.RequiredScope.Except(item.AppliedScope).Any() || item.TickUs is null ||
                     item.InputRelease == "not-required" || item.Restoration == "not-required" ||
                     item.MissingReason is "not-started" or "not-advertised") ||
                (item.InputRelease == "not-required") != (item.Restoration == "not-required") ||
                item.RequestedMode == GameTimeSettings.Real && (item.Restoration != "not-required" ||
                    item.MissingReason == "not-started" || (item.MissingReason == "not-advertised") != (item.TickUs is null)) ||
                item.AppliedMode is null && (item.MissingReason == "not-started") != (item.Restoration == "not-required") ||
                item.TickUs is < 100 or > 1000000 || item.RealElapsedUs < 0 ||
                item.MissingReason is not (null or "not-started" or "not-advertised" or "unconfirmed") ||
                item.Diagnostic is not (null or "unsupported" or "scope" or "step" or "scale" or "lease" or
                    "owner" or "transport" or "recovery" or "input" or "clock" or
                    "source" or "epoch" or "authentication" or "timeout") ||
                item.InputRelease is not ("not-required" or "unconfirmed" or "confirmed" or "failed") ||
                item.Restoration is not ("not-required" or "unconfirmed" or "confirmed" or "failed") ||
                item.GameElapsedUs.HasValue != item.AdvancedTicks.HasValue ||
                item.GameElapsedUs.HasValue != (item.MissingReason is null) ||
                item.AdvancedTicks is { } ticks && (item.TickUs is not { } period ||
                    item.StepTicks is { } step && ticks % (ulong)step != 0 ||
                    checked(ticks * (ulong)period) != item.GameElapsedUs)) return null;
            return item;
        }
        catch (Exception error) when (error is JsonException or OverflowException or InvalidOperationException or FormatException)
        { return null; }
    }
}
