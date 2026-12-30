using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.Core.Contracts;

public sealed record PlannerExchangeResult(string Code, ContractDocument? Document)
{
    public bool IsValid => Code == "Valid";
}

/// <summary>Bounded completed JSON exchange. No file, network, secret or execution authority.</summary>
public static class PlannerExchange
{
    public const int MaxBytes = ContractDecoder.MaxBytes;
    public const int MaxDepth = ContractDecoder.MaxDepth;
    public const int MaxNodes = ContractDecoder.MaxNodes;

    /// <summary>Detach and check the Player projection before publication. The host
    /// still owns the allowed reads, secret policy and the effective Run limits.</summary>
    public static PlannerInputDocument? PlayerSnapshot(PlannerInputDocument input)
    {
        // Reject ill-formed labels before the writer can substitute a replacement character.
        if (input.Checkpoints?.Any(point => point is null || !ScenarioReview.IsValidLabel(point.Name)) == true)
            return null;
        return ReadPlayerSnapshot(Encoding.UTF8.GetBytes(ContractJson.Serialize(input)));
    }

    /// <summary>Apply the same checks to the exact JSON after host redaction.</summary>
    public static PlannerInputDocument? ReadPlayerSnapshot(byte[] completedJson)
    {
        if (Validate(completedJson, "plannerInput").Document is not PlannerInputDocument snapshot) return null;
        var observation = snapshot.Observation;
        var definitions = snapshot.ActionDefinitions;
        var actions = definitions["actions"]!.AsArray();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var limits = snapshot.Limits;
        if (observation["profile"]!.GetValue<string>() != "Player" ||
            observation["sources"]!.AsArray().Any(source => !JsonNode.DeepEquals(source!["sessionEpoch"], definitions["sessionEpoch"])) ||
            observation["reads"]!.AsArray().Count > limits.MaxObservationNodes || actions.Count > limits.MaxObservationNodes ||
            Encoding.UTF8.GetByteCount(observation.ToJsonString()) > limits.MaxObservationBytes ||
            Encoding.UTF8.GetByteCount(definitions.ToJsonString()) > limits.MaxObservationBytes ||
            actions.Any(action => action!["agentExposure"]?.GetValue<string>() == "private" || !ids.Add(action["id"]!.GetValue<string>())))
            return null;
        return snapshot;
    }

    public static PlannerExchangeResult Validate(byte[] completedJson, string expectedKind)
    {
        if (expectedKind is not ("plannerInput" or "plannerDecision")) throw new ArgumentException("PlannerKindRequired");
        try
        {
            var json = ContractDecoder.Decode(completedJson, ".json");
            if (ContractSemantics.Text(json, "kind") != expectedKind) return new("SchemaInvalid", null);
            ContractSchemas.ValidateDocument(json);
            ContractSemantics.Validate(json);
            ContractDocument document = expectedKind == "plannerInput"
                ? json.Deserialize<PlannerInputDocument>(ContractJson.Options)!
                : json.Deserialize<PlannerDecisionDocument>(ContractJson.Options)!;
            return new("Valid", document);
        }
        catch (ContractException e) { return new(e.Code, null); }
        catch (JsonException) { return new("MalformedDocument", null); }
        catch (InvalidOperationException) { return new("SchemaInvalid", null); }
        catch (OverflowException) { return new("NonFiniteNumber", null); }
    }
}
