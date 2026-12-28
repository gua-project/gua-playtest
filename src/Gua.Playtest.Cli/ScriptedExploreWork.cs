using System.Text.Json;
using System.Text.Json.Nodes;
using Gua.Core;
using Gua.Testing;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Conditions;
using Gua.Playtest.Runner.Execution;
using Gua.Playtest.Runner.Exploration;
using Gua.Playtest.Runner.Planning;

namespace Gua.Playtest.Cli;

internal sealed partial class PlayerUiExplore
{
    internal IReadOnlyList<PlannerDecisionReference> Feedback => plannerGate?.Feedback ?? [];
    internal long OmittedFeedback => plannerGate?.OmittedFeedback ?? 0;
    internal object Summary(ResourceLimits limits, BudgetSnapshot budget, RunReason reason) => new
    {
        thresholds = new
        {
            source = "environment.limits",
            stagnationActionLimit = limits.StagnationActionLimit, stagnationRepeatLimit = limits.StagnationRepeatLimit,
            recoveryDecisionLimit = limits.RecoveryDecisionLimit
        },
        actionDecisions = budget.ActionDecisions, recoveryDecisions = budget.RecoveryDecisions,
        stalled = reason == RunReason.RecoveryExhausted,
        signal = lastProgress?.Signal.ToString(), phase = lastProgress?.Phase.ToString(),
        omittedFeedback = OmittedFeedback,
        feedback = Feedback.Select(item => new
        {
            code = item.Code.ToString(), decisionRequestId = item.DecisionRequestId, basedOnObservationId = item.BasedOnObservationId
        }).ToArray()
    };

    // The exchange schema has already rejected extra fields and multiple kinds.
    // Restrict even schema-valid requests to the exact supported Gua operations.
    internal static bool Permitted(ScriptedExploreOptions policy, JsonObject proposal)
    {
        switch (proposal["kind"]!.GetValue<string>())
        {
            case "finish": return true;
            case "observe": return proposal["reads"]!.AsArray().All(r => policy.Reads.Any(a => JsonNode.DeepEquals(a, r)));
            case "wait": return proposal["durationMilliseconds"] is not null ||
                policy.Waits.Any(w => JsonNode.DeepEquals(w, proposal["condition"]));
            case "execute" when proposal["mode"]!.GetValue<string>() == "timed":
                // A permitted target still requires an ordered clock and a supported interval.
                return proposal["segment"]!["inputs"]!.AsArray().All(input =>
                    input!["target"]?.GetValue<string>() is { } target && input["kind"]!.GetValue<int>() switch
                    {
                        1 => policy.Buttons.Contains(target, StringComparer.Ordinal),
                        2 => policy.Keys.Contains(target, StringComparer.Ordinal),
                        _ => false
                    });
            case "execute":
                var action = proposal["action"]!.AsObject();
                return action["kind"]!.GetValue<string>() switch
                {
                    "ui" => policy.Targets.Any(target => JsonNode.DeepEquals(proposal, ClickDecision(target))),
                    "semantic" => action.Count == 3 && action["operation"]!.GetValue<string>() == "press" &&
                        policy.Buttons.Contains(action["actionId"]!.GetValue<string>(), StringComparer.Ordinal),
                    "raw" => action.Count == 2 && action["input"] is JsonObject input && input.Count == 4 &&
                        input["offsetMilliseconds"]!.GetValue<long>() == 0 && input["kind"]!.GetValue<int>() == 2 &&
                        input["operation"]!.GetValue<int>() == 1 && input["target"]?.GetValue<string>() is { } key &&
                        policy.Keys.Contains(key, StringComparer.Ordinal),
                    _ => false
                };
            default: return false;
        }
    }

    private static JsonNode? Definition(ProjectedPlannerState state, string id) =>
        state.ActionDefinitions["actions"]!.AsArray().SingleOrDefault(a => a!["id"]!.GetValue<string>() == id);

    internal static bool DefinitionsCurrent(JsonObject proposal, ProjectedPlannerState state)
    {
        if (proposal["segment"]?["inputs"] is JsonArray inputs)
            return inputs.All(i => i!["kind"]!.GetValue<int>() == 1 &&
                Definition(state, i["target"]!.GetValue<string>()) is { } button &&
                button["holdable"]!.GetValue<bool>() && button["active"]!.GetValue<bool>() &&
                button["valueType"]!.GetValue<string>() == "button" && !button["requiresConfirmation"]!.GetValue<bool>() &&
                button["agentExposure"]?.GetValue<string>() != "private");
        if (proposal["action"]?["kind"]?.GetValue<string>() != "semantic") return true;
        var definition = Definition(state, proposal["action"]!["actionId"]!.GetValue<string>());
        return definition is not null && definition["active"]!.GetValue<bool>() &&
            definition["valueType"]!.GetValue<string>() == "button" &&
            !definition["requiresConfirmation"]!.GetValue<bool>() && definition["agentExposure"]?.GetValue<string>() != "private";
    }

    private bool RelevantContextCurrent(JsonObject proposal, ProjectedPlannerState basis)
    {
        if (!ContextCurrent(latest, basis, null)) return false;
        var action = proposal["action"] as JsonObject;
        if (action is null && (timed is null || proposal["segment"] is null)) return true;
        var current = latest!;
        var actual = current.Observation["sources"]![0]!;
        var previous = basis.Observation["sources"]![0]!;
        if (actual["revision"]!.GetValue<ulong>() < previous["revision"]!.GetValue<ulong>() ||
            !JsonNode.DeepEquals(current.ActionDefinitions["context"], basis.ActionDefinitions["context"]) ||
            current.ActionDefinitions["revision"]!.GetValue<ulong>() < basis.ActionDefinitions["revision"]!.GetValue<ulong>()) return false;
        if (proposal["segment"]?["inputs"] is JsonArray inputs)
            return inputs.Select(i => i!["target"]!.GetValue<string>()).All(
                id => JsonNode.DeepEquals(Definition(current, id), Definition(basis, id)));
        if (action!["kind"]!.GetValue<string>() == "semantic")
        {
            var id = action["actionId"]!.GetValue<string>();
            return JsonNode.DeepEquals(Definition(current, id), Definition(basis, id));
        }
        if (action["kind"]!.GetValue<string>() != "ui" || click?.Receipt is not { } guard) return true;
        return guard.NodeId == action["selector"]!["id"]!["value"]!.GetValue<string>() &&
            guard.Profile == "Player" && guard.SourceId == actual["sourceId"]!.GetValue<string>() &&
            guard.SessionEpoch == actual["sessionEpoch"]!.GetValue<ulong>() && guard.Revision == actual["revision"]!.GetValue<ulong>();
    }

    internal static bool TargetReady(JsonObject proposal, ProjectedPlannerState state)
    {
        var id = proposal["action"]!["selector"]!["id"]!["value"]!.GetValue<string>();
        var items = state.Observation["reads"]!.AsArray();
        return PublicReads(id).All(expected => items.SingleOrDefault(i => JsonNode.DeepEquals(i!["read"], expected)) is { } item &&
            item["status"]!.GetValue<string>() == "available" && item["value"]?["type"]?.GetValue<string>() == "bool" &&
            item["value"]?["value"]?.GetValue<bool>() == true);
    }

    private PublicWait? activeWait;
    private async ValueTask<ExploreReceipt> WaitAsync(JsonObject condition, CancellationToken token)
    {
        var index = Array.FindIndex(program!.Waits, w => JsonNode.DeepEquals(w, condition));
        var prepared = program.PreparedWaits[index];
        var wait = new PublicWait(prepared, prepared.Start(clock));
        Volatile.Write(ref activeWait, wait);
        try { return await wait.Result.Task.WaitAsync(token).ConfigureAwait(false); }
        finally { Interlocked.CompareExchange(ref activeWait, null, wait); }
    }

    // Only public projected samples enter this separate session. It owns no Goal
    // state and cannot turn an absent/omitted/hidden target into a negative proof.
    internal sealed class PublicWait(PreparedCondition condition, ConditionSession session)
    {
        internal readonly TaskCompletionSource<ExploreReceipt> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Observe(ProjectedPlannerState state, TimeSpan at)
        {
            if (Result.Task.IsCompleted || at < session.Origin) return;
            var items = state.Observation["reads"]!.AsArray();
            var unit = new ConditionObservationUnit(condition.Leaves.Select(leaf =>
            {
                var read = RuntimeConditionReads.Read(JsonNode.Parse(leaf.DefinitionJson)!.AsObject());
                var item = items.SingleOrDefault(i => JsonNode.DeepEquals(read, i!["read"]));
                var sample = item?["status"]?.GetValue<string>() == "available" && item["value"] is { } value
                    ? new ConditionLeafObservation(leaf.DefinitionJson, true, [new(leaf.ConditionPath, value.ToJsonString())])
                    : new ConditionLeafObservation(leaf.DefinitionJson, false, [], unavailable: EvaluationCode.Unavailable);
                return new KeyValuePair<string, ConditionLeafObservation>(leaf.ConditionPath, sample);
            }));
            var evaluation = session.EvaluateAt(unit, at).Evaluation;
            if (evaluation.Error != EvaluationError.None)
                throw new RunFailureException(new(RunReason.ObservationContractViolation, RunPhase.Execution, RunOrigin.Contract));
            if (evaluation.Truth == TruthValue.True) Result.TrySetResult(new(ExploreWorkStatus.Completed, true));
        }
    }

    private void CloseClick()
    {
        lock (resources)
        {
            click?.Dispose();
            click = null;
            settling = false;
        }
    }

    private GuardedGameInput? pressing;
    private BridgeObservations? inputSource;

    private async ValueTask<ExploreReceipt> PressAsync(JsonObject action, IExploreCalls calls,
        Action<Action> confirm, CancellationToken token)
    {
        var raw = action["kind"]!.GetValue<string>() == "raw";
        var target = (raw ? action["input"]!["target"] : action["actionId"])!.GetValue<string>();
        var id = Guid.NewGuid().ToString("N");
        var progress = judgement().Dispatch;
        var dispatch = progress.Input;
        void Receive(GuardedInputReceipt receipt)
        {
            recordInput!(receipt.AwaitConfirmation());
            if (receipt.State is GuaRemoteDispatchState.Completed or GuaRemoteDispatchState.Rejected)
                confirm(() => recordInput(receipt));
        }
        try
        {
            var receipt = await calls.SendGuardedAsync(0, dispatch.Published, before =>
            {
                lock (resources)
                {
                    token.ThrowIfCancellationRequested();
                    if (Volatile.Read(ref released) != 0 || pressing is not null) throw new InvalidOperationException("ExploreDispatchClosed");
                    verify();
                    settling = true;
                    inputSource = createPublicSource();
                    pressing = inputSource.CreateGuardedGameInput(DecisionReference!.RunId, 1, program!.Buttons, program.Keys,
                        judgement().TimeControl);
                    var source = latest!.Observation["sources"]![0]!;
                    if (source["sourceId"]!.GetValue<string>() != pressing.SourceId || source["sessionEpoch"]!.GetValue<ulong>() != pressing.SessionEpoch)
                        throw new InvalidOperationException("ExplorePublicIdentityMismatch");
                    progress.InputDecisionId = DecisionReference!.DecisionRequestId;
                    var result = pressing.SendProjected(id, raw ? GameInputVerb.PhysicalKey : GameInputVerb.Press, target,
                        JsonSerializer.SerializeToElement(latest.ActionDefinitions), () => { verify(); before(); }, token, dispatch);
                    Receive(result);
                    return new ExploreSend<GuardedInputReceipt>(result, result.State is GuaRemoteDispatchState.Enqueued or GuaRemoteDispatchState.Completed);
                }
            }, token).ConfigureAwait(false);
            while (receipt.State == GuaRemoteDispatchState.Enqueued)
            {
                await clock.DelayAsync(TimeSpan.FromMilliseconds(25), token).ConfigureAwait(false);
                receipt = await calls.PollGuardedAsync(() =>
                {
                    verify(); PollsStarted++; var value = pressing!.Poll(id, recordInput); PollsCompleted++;
                    if (value.State != GuaRemoteDispatchState.Enqueued) Receive(value);
                    return value;
                }, token).ConfigureAwait(false);
            }
            return new(receipt.State switch
            {
                GuaRemoteDispatchState.Completed when receipt.Succeeded == true => ExploreWorkStatus.Completed,
                GuaRemoteDispatchState.Uncertain => ExploreWorkStatus.Unconfirmed,
                _ => receipt.DispatchBegan ? ExploreWorkStatus.Failed : ExploreWorkStatus.NotSent
            }, true);
        }
        finally { ClosePress(); }
    }

    private void ClosePress()
    {
        lock (resources)
        {
            try { pressing?.Dispose(); }
            finally { pressing = null; inputSource?.Dispose(); inputSource = null; settling = false; }
        }
    }
}
