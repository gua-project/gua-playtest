using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

/// <summary>Explicit trusted presses or a finite Step-based interval. No free-form command, value, confirmation,
/// background hold or Planner authority is accepted on this entrypoint.</summary>
internal sealed record GameInputSequence(GameInputVerb Verb, string[] Targets)
{
    internal const string Hold = "--hold-action";
    internal const string Semantic = "--press-action";
    internal const string Keyboard = "--press-key";
    internal const string Refusal = "GameInputNotPermitted";
    internal static bool ValidTarget(string target, bool raw) => target.Length is >= 1 and <= 127 && (raw
        ? target.All(char.IsAsciiLetterOrDigit)
        : target != GuardedGameInput.PhysicalKeyAction && char.IsAsciiLetterLower(target[0]) &&
          target.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_' or '.'));

    internal static GameInputSequence Resolve(ScenarioDocument scenario, EnvironmentDocument environment,
        Dictionary<string, List<string>> options)
    {
        bool raw = options.ContainsKey(Keyboard);
        bool hold = options.ContainsKey(Hold);
        var targets = options.GetValueOrDefault(raw ? Keyboard : hold ? Hold : Semantic);
        if (hold && (raw || targets?.Count != 1) || (raw || hold) == options.ContainsKey(Semantic) || targets is not { Count: >= 1 and <= 64 } ||
            targets.Any(t => !ValidTarget(t, raw)))
            throw new InvalidDataException("RuntimeArgumentsInvalid");
        var policy = EffectiveExecution.Resolve(scenario, environment);
        if (hold && (environment.Profile != "Debug" || policy.Limits.MaxActions < 2 ||
                GameTimeOptions.ResolveRuntime(environment, options).Mode != GameTimeSettings.Step) ||
            environment.Profile is not ("Player" or "Debug") || environment.Navigation is not null ||
            environment.Connection.Credential is not null || environment.Permissions.RawInput != raw ||
            !RuntimeConditionReads.Permitted(scenario, environment, RuntimeReadLane.Observe) ||
            targets.Any(t => !policy.ActionIds.Contains(raw ? GuardedGameInput.PhysicalKeyAction : t, StringComparer.Ordinal)))
            throw new InvalidDataException(Refusal);
        return new(raw ? GameInputVerb.PhysicalKey : hold ? GameInputVerb.Hold : GameInputVerb.Press, targets.ToArray());
    }

    internal GuardedGameInput CreateOwner(BridgeObservations observations, string runId, GuaGameTime? time = null)
        => observations.CreateGuardedGameInput(runId, Targets.Length,
            Verb == GameInputVerb.Press ? Targets : [], Verb == GameInputVerb.PhysicalKey ? Targets : [], time);

    internal async ValueTask<bool> ExecuteAsync(RunSession run, IClock clock, GuaObservationConnection connection,
        IRunObservationFeed feed, Action<GuardedInputReceipt> record, CancellationToken caller, CancellationToken operationToken)
    {
        var input = connection.Input ?? throw new RunFailureException(new(RunReason.ExecutionError, RunPhase.Execution, RunOrigin.Host));
        for (int index = 0; index < Targets.Length && run.Primary is null; index++)
        {
            operationToken.ThrowIfCancellationRequested();
            var id = Guid.NewGuid().ToString("N");
            var target = Targets[index];
            if (!await GuardedActionDriver.ExecuteAsync(run, clock, feed, connection.Dispatch.Input,
                before => input.Send(id, Verb, target, before, caller, connection.Dispatch.Input), () => input.Poll(id, record), record,
                () => connection.VerifyInputDispatch(input), caller, index == Targets.Length - 1,
                connection.RetireAfterConfirmation(input))) break;
        }
        return false;
    }
}
