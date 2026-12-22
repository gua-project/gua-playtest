using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.TestFixtures;

internal static class TemporalGolden
{
    internal static JsonObject Case(string id) => JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "temporal-golden.json")))!["cases"]!.AsArray()
        .Single(item => item!["id"]!.GetValue<string>() == id)!.AsObject();
}

// Test-only: compile into tests, never a product assembly or CLI option.
public sealed class ScriptedPlanner : IPlanner<PlannerInputDocument, PlannerDecisionDocument>
{
    private readonly Queue<JsonObject> script;
    public ScriptedPlanner(IEnumerable<JsonObject> decisions) =>
        script = new Queue<JsonObject>(decisions.Select(d => (JsonObject)d.DeepClone()));

    public ValueTask<PlannerDecisionDocument> DecideAsync(PlannerInputDocument input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (script.Count == 0) throw new InvalidOperationException("script-exhausted");
        return ValueTask.FromResult(new PlannerDecisionDocument(input.RunId, input.DecisionRequestId,
            input.BasedOnObservationId, script.Dequeue()));
    }
}
