using System.Text.Json.Serialization;

namespace Gua.Playtest.Core.Contracts;

/// <summary>Trusted host port. Implementations return only after a re-paused published step.</summary>
public interface IGameTimeBoundary
{
    GameTimeSettings Settings { get; }
    bool Active { get; }
    int? TickUs { get; }
    ValueTask StepAsync(CancellationToken cancellationToken);
    ValueTask StepAsync(CancellationToken cancellationToken, Action verifyBoundary)
    {
        cancellationToken.ThrowIfCancellationRequested();
        verifyBoundary();
        return StepAsync(cancellationToken);
    }
}

/// <summary>Trusted Run configuration. Never part of a Planner request or Decision.</summary>
public sealed record GameTimeSettings(string Mode, int? StepTicks = null, double? Scale = null,
    IReadOnlyList<string>? RequiredScope = null, int? ControlPort = null)
{
    public const string Real = "real-time", Step = "step-based", Slow = "slow-motion";
    public static GameTimeSettings Default { get; } = new(Real);
    [JsonIgnore]
    public bool Valid => Mode == Real
        ? StepTicks is null && Scale is null && RequiredScope is null && ControlPort is null
        : ControlPort is null or >= 1 and <= 65535 && ScopeValid(RequiredScope) && Mode switch
        {
            Step => StepTicks is >= 1 and <= 10000 && Scale is null,
            Slow => StepTicks is null && Scale is > 0 and < 1,
            _ => false
        };

    internal static bool ScopeValid(IReadOnlyList<string>? scope) =>
        scope is { Count: >= 1 and <= 3 } && scope.All(s => s is "gameLogic" or "timers" or "physics") &&
        scope.Distinct(StringComparer.Ordinal).Count() == scope.Count;

    public GameTimeSettings Freeze()
    {
        var settings = this with { RequiredScope = RequiredScope is null ? null : Array.AsReadOnly(RequiredScope.ToArray()) };
        return settings.Valid ? settings : throw new InvalidDataException("TimeControlInvalid");
    }
}
