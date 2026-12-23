using System.Reflection;
using System.Text.Json.Nodes;
using Json.Schema;

namespace Gua.Playtest.Core.Contracts;

/// <summary>Pinned offline schemas with serialized access to the evaluator's mutable caches.</summary>
public static partial class ContractSchemas
{
    private static readonly Assembly Assembly = typeof(ContractSchemas).Assembly;
    private const string Prefix = "Gua.Playtest.Schemas.";
    // JsonSchema.Net 7.3.4 mutates BaseUri/constraint caches during registration/evaluation.
    // A reference graph spans multiple schemas, so per-root locks would not protect its children.
    private static readonly object EvaluationGate = new();
    private static readonly IReadOnlyDictionary<string, JsonSchema> Schemas = Load();
    private static readonly IReadOnlyDictionary<string, string> KindNames = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["scenario"]="scenario", ["environment"]="environment", ["replayPlan"]="replay-plan",
        ["plannerInput"]="planner-input", ["plannerDecision"]="planner-decision", ["run"]="run",
        ["result"]="result", ["scenarioRegistry"]="scenario-registry", ["adoptionEvidence"]="adoption-evidence"
    };
    public static IReadOnlyList<string> Names { get; } = Schemas.Keys.Order(StringComparer.Ordinal).ToArray();

    public static string ReadSchema(string name)
    {
        var resource = Assembly.GetManifestResourceNames().SingleOrDefault(n => n.StartsWith(Prefix, StringComparison.Ordinal)
            && (n.EndsWith("." + name, StringComparison.Ordinal) || n.EndsWith("/" + name, StringComparison.Ordinal) || n.EndsWith("\\" + name, StringComparison.Ordinal)));
        if (resource is null) throw new ArgumentException("Unknown packaged schema.", nameof(name));
        using var stream = Assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    internal static void ValidateDocument(JsonObject document, DiagnosticCollector? diagnostics = null)
    {
        var kind = document["kind"]?.GetValueKind() == System.Text.Json.JsonValueKind.String ? document["kind"]!.GetValue<string>() : "";
        if (!KindNames.TryGetValue(kind, out var name))
        {
            if (document.ContainsKey("kind")) diagnostics?.Add("InvalidChoice", "/kind", KindNames.Keys.ToArray());
            else diagnostics?.Add("RequiredProperty", "/kind", ["kind"], Json.Pointer.JsonPointer.Empty);
            throw new ContractException("SchemaInvalid");
        }
        WireIntegers.NormalizeControls(document, diagnostics);
        if (kind is "scenario" or "plannerInput") ScenarioFields.Validate(document, kind == "plannerInput", diagnostics);
        var structural = Assertions.ValueReader.SchemaDocument(document, diagnostics);
        diagnostics?.ThrowIfInvalid();
        try { Validate(name + ".schema.json", structural, diagnostics); }
        catch (Exception error) when (error is ContractException { Code: "SchemaInvalid" } or
            FormatException or InvalidOperationException or OverflowException or System.Text.Json.JsonException)
        {
            // JsonSchema.Net can throw on a malformed value before it reports the schema failure.
            if (kind == "scenario") ScenarioFields.VisitConditions(structural, ValidateCondition);
            throw new ContractException("SchemaInvalid");
        }
    }

    internal static void ValidateRecording(JsonObject recording, DiagnosticCollector? diagnostics = null)
    {
        Validate("recording.schema.json", recording, diagnostics);
        // Recording integers have no Playtest Value range limit. Check their
        // lexemes independently of the schema evaluator's decimal precision.
        void Check(JsonNode number)
        {
            try { WireIntegers.Parts(number.ToJsonString()); }
            catch (ContractException e) when (diagnostics is not null) { diagnostics.Capture(e, number); }
        }
        Check(recording["schemaVersion"]!);
        string[] names = ["requestId", "eventId", "relativeMilliseconds", "preRevision", "postRevision", "scrollUnit", "modifiers"];
        foreach (var step in recording["steps"]!.AsArray())
            foreach (var field in names)
                if (step![field] is { } number) Check(number);
        diagnostics?.ThrowIfInvalid();
    }

    internal static void Validate(string schemaName, JsonNode document, DiagnosticCollector? diagnostics = null,
        JsonNode? sourceNode = null)
    {
        lock (EvaluationGate) Evaluate(Schemas[schemaName], document, diagnostics, sourceNode);
    }

    internal static void ValidateCondition(JsonObject condition)
    {
        lock (EvaluationGate)
        {
            var conditionSchema = JsonSchema.FromText("{\"$ref\":\"https://gua-playtest.dev/schema/common.schema.json#/$defs/condition\"}");
            Evaluate(conditionSchema, condition);
        }
    }

    private static void Evaluate(JsonSchema root, JsonNode document, DiagnosticCollector? diagnostics = null,
        JsonNode? sourceNode = null)
    {
        var options = new EvaluationOptions { RequireFormatValidation = true };
        options.SchemaRegistry.Fetch = _ => throw new ContractException("SchemaReferenceMissing");
        foreach (var schema in Schemas.Values) options.SchemaRegistry.Register(schema);
        if (root.Evaluate(document, options).IsValid) return;
        var failure = new ContractException("SchemaInvalid");
        if (diagnostics is not null)
        {
            diagnostics.Remember(failure);
            options.OutputFormat = OutputFormat.Hierarchical;
            new SchemaDiagnostics(document, diagnostics, sourceNode).Visit(root.Evaluate(document, options));
        }
        throw failure;
    }

    private static IReadOnlyDictionary<string, JsonSchema> Load()
    {
        var result = new Dictionary<string, JsonSchema>(StringComparer.Ordinal);
        foreach (var resource in Assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".schema.json", StringComparison.Ordinal)))
        {
            using var stream = Assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            // Public filename and schema $id are distinct in upstream Trace schemas.
            var name = resource[Prefix.Length..].Replace('\\', '/').Split('/')[^1];
            result.Add(name, JsonSchema.FromText(json));
        }
        return result;
    }
}
