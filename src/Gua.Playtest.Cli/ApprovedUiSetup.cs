using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

/// <summary>One local approval for an existing game's load control. A Scenario,
/// a Recording and a Planner cannot select a fixture implementation.</summary>
internal sealed record ApprovedUiSetup(string FixtureId, string TargetId, HostMode Mode, TimeSpan Timeout)
{
    internal const string LaunchOption = "--setup-click";
    internal const string AttachOption = "--attach-setup-click";
    internal const string Refusal = "RuntimeFixtureNotApproved";

    internal static bool Current(EnvironmentDocument environment) =>
        environment.Fixture is null || environment.Fixture["fixtureId"]?.GetValue<string>() == "current";

    internal static bool ValidTarget(string target) => target.Length is > 0 and <= 128 &&
        target.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');

    internal static ApprovedUiSetup? Resolve(ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options)
    {
        var launch = options.GetValueOrDefault(LaunchOption);
        var attach = options.GetValueOrDefault(AttachOption);
        if (Current(environment) && launch is null && attach is null) return null;
        bool network = options.ContainsKey("--network-profile");
        var mapping = network ? attach : launch;
        if (Current(environment) || (network ? launch : attach) is not null || mapping is not [var binding] ||
            scenario.Setup is null || scenario.Constraints.MaxActions == 0 ||
            !EffectiveExecution.Resolve(scenario, environment).ActionIds.Contains("click", StringComparer.Ordinal))
            throw new InvalidDataException(Refusal);
        var fixture = environment.Fixture!["fixtureId"]!.GetValue<string>();
        int separator = binding.IndexOf('=');
        if (separator < 1 || binding[..separator] != fixture || !ValidTarget(binding[(separator + 1)..]))
            throw new InvalidDataException(Refusal);
        var target = binding[(separator + 1)..];
        if (options.GetValueOrDefault("--target-id")?.Contains(target, StringComparer.Ordinal) == true)
            throw new InvalidDataException(Refusal);
        var limits = environment.Limits;
        return new(fixture, target, network ? HostMode.Attach : HostMode.Launch,
            TimeSpan.FromMilliseconds(Math.Min(limits.PrepareTimeoutMilliseconds, limits.WaitTimeoutMilliseconds)));
    }

    internal JsonObject Description() => new()
    {
        ["fixtureId"] = FixtureId, ["targetId"] = TargetId, ["hostMode"] = Mode.ToString(),
        ["maximumOperations"] = 1, ["timeoutMilliseconds"] = (long)Timeout.TotalMilliseconds
    };

    internal IApprovedSetup Bind(Action<GuardedUiReceipt> record) => new Operation(this, record);

    private sealed class Operation(ApprovedUiSetup approval, Action<GuardedUiReceipt> record) : IApprovedSetup
    {
        private int used;
        public string FixtureId => approval.FixtureId;
        public bool IsAuthorized(HostMode mode) => mode == approval.Mode;
        public IReadOnlyList<string> OperationIds => [approval.TargetId];
        public IReadOnlySet<string> AllowedOperationIds => new HashSet<string>(StringComparer.Ordinal) { approval.TargetId };
        public int MaximumOperations => 1;
        public TimeSpan Timeout => approval.Timeout;
        public ValueTask<SetupReceipt> ExecuteOperationAsync(int index, IPreparationConnection connection, CancellationToken token)
            => throw new PreparationException(PreparationStage.Setup, PreparationCode.SetupForbidden);
        public ValueTask<SetupReceipt> ExecuteOperationAsync(int index, IPreparationConnection connection, Action authorizeDispatch,
            CancellationToken token)
        {
            if (index != 0 || connection is not GuaObservationConnection host || Interlocked.Exchange(ref used, 1) != 0)
                throw new PreparationException(PreparationStage.Setup, PreparationCode.SetupForbidden);
            return host.LoadAsync(approval.TargetId, record, authorizeDispatch, token);
        }
    }
}
