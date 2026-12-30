using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Cli;

/// <summary>Input reductions only. Host policy/capability intersection must still be applied before execution.</summary>
public static class EffectiveExecution
{
    internal static readonly string[] Options = ["--max-actions", "--max-duration-ms", "--deny-action"];

    public sealed record Ceiling(long Value, long Scenario, long Environment, long? Cli);
    public sealed record Policy(ResourceLimits Limits, Ceiling MaxActions, Ceiling MaxDurationMilliseconds,
        string[] ActionIds, string[] DeniedActionIds, bool HostVerified)
    {
        public GameTimeSettings TimeControl { get; init; } = GameTimeSettings.Default;

        // Use the reduced permissions for both fixture approval and game actions.
        // Keep the original document and source identity for the Run input copy.
        internal EnvironmentDocument Restrict(EnvironmentDocument source) => source with
        {
            Limits = Limits,
            Permissions = source.Permissions with { ActionIds = ActionIds }
        };

        internal void Describe(JsonObject configuration)
        {
            // Preserve the identity of existing invocations without CLI restrictions.
            if (MaxActions.Cli is null && MaxDurationMilliseconds.Cli is null && DeniedActionIds.Length == 0) return;
            configuration["cliRestrictions"] = JsonSerializer.SerializeToNode(new
            {
                MaxActions, MaxDurationMilliseconds, ActionIds, DeniedActionIds
            }, JsonSerializerOptions.Web);
        }
    }

    internal static Policy FromOptions(ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options) =>
        FromOptions(scenario, environment, name => options.GetValueOrDefault(name)?.Single(), options.GetValueOrDefault("--deny-action") ?? []);

    internal static Policy FromOptions(ScenarioDocument scenario, EnvironmentDocument environment,
        Func<string, string?> option, IReadOnlyList<string> denied)
    {
        long? Positive(string name)
        {
            if (option(name) is not { } value) return null;
            if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0)
                throw new InvalidDataException("PositiveLimitRequired");
            return number;
        }
        // A misspelled option value such as "click " must never appear to deny a valid action.
        if (denied.Any(id => id.Length is < 1 or > 128 || !char.IsAsciiLetterOrDigit(id[0]) ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')))
            throw new InvalidDataException("InvalidDeniedAction");
        return Resolve(scenario, environment, Positive("--max-actions"), Positive("--max-duration-ms"), denied);
    }

    public static Policy Resolve(ScenarioDocument scenario, EnvironmentDocument environment,
        long? maxActions = null, long? maxDurationMilliseconds = null, IEnumerable<string>? deniedActionIds = null)
    {
        if (maxActions <= 0 || maxDurationMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(maxActions));
        var actions = new Ceiling(Math.Min(Math.Min(scenario.Constraints.MaxActions, environment.Limits.MaxActions), maxActions ?? long.MaxValue),
            scenario.Constraints.MaxActions, environment.Limits.MaxActions, maxActions);
        var duration = new Ceiling(Math.Min(Math.Min(scenario.Constraints.MaxDurationMilliseconds, environment.Limits.MaxDurationMilliseconds), maxDurationMilliseconds ?? long.MaxValue),
            scenario.Constraints.MaxDurationMilliseconds, environment.Limits.MaxDurationMilliseconds, maxDurationMilliseconds);
        var deny = (deniedActionIds ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var allowed = environment.Permissions.ActionIds.Where(id => scenario.Constraints.AllowedActionIds is null ||
            scenario.Constraints.AllowedActionIds.Contains(id, StringComparer.Ordinal)).Except(deny, StringComparer.Ordinal).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return new(environment.Limits with { MaxActions = actions.Value, MaxDurationMilliseconds = duration.Value },
            actions, duration, allowed, deny, false) { TimeControl = (environment.TimeControl ?? GameTimeSettings.Default).Freeze() };
    }
}
