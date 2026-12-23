namespace Gua.Playtest.Core.Contracts;

/// <summary>One-based line and UTF-16 column. A CRLF is one line break and a leading BOM is excluded.</summary>
public readonly record struct SourcePosition(int Line, int Column);

/// <summary>End is exclusive. No filenames, source snippets, unknown property names or parser messages.</summary>
public sealed record ValidationDiagnostic(string Code, string Severity, string DocumentId, string? Pointer,
    SourcePosition? Start, SourcePosition? End, string Message, IReadOnlyList<string> Suggestions);

public sealed record ValidationDiagnostics(IReadOnlyList<ValidationDiagnostic> Diagnostics, bool Truncated)
{
    public int Version => 1;
    public const int Maximum = 20;
    public int Limit => Maximum;

    public static ValidationDiagnostics FromResult(ValidationResult result) =>
        new(result.Status == ValidationStatus.Valid ? [] : [DiagnosticHelp.Create(result.Code, "entry", result.Pointer)], false);
}

/// <summary>Fixed offline explanations. Do not substitute caller-controlled data into them.</summary>
public sealed record DiagnosticHelp(string Message, string Example)
{
    public static DiagnosticHelp? Explain(string code) => code switch
    {
        "RequiredProperty" => new("Add the required property at this location.", "goal: {objective: Purchase one item}"),
        "ForbiddenProperty" => new("Remove the field forbidden by this combination of settings.", "For sensitive input, supply a secretKey reference and omit the value."),
        "UnknownProperty" => new("Remove this property or check its spelling. The pointer identifies its parent.", "Use goal.objective for the objective."),
        "InvalidChoice" => new("Choose a supported value, including the exact letter case.", "profile: Player"),
        "InvalidType" => new("Use the declared JSON type.", "maxActions: 10"),
        "InvalidRange" => new("Use a number within the schema bounds.", "maxDurationMilliseconds: 30000"),
        "InvalidLength" => new("Check the length of the string or array.", "name: Purchase"),
        "InvalidPattern" => new("Check the format of the value.", "scenarioId: shop.purchase"),
        "DisplayNameInvalid" => new("Use 1 to 128 characters on one line, with non-whitespace text and no control characters.", "name: Find the chest"),
        "DescriptionInvalid" => new("Use 1 to 4096 characters with non-whitespace text. Only LF line breaks are allowed.", "description: Confirm that the chest opens."),
        "CheckpointArrayRequired" => new("Provide an array of checkpoints or omit the field.", "checkpoints: []"),
        "CheckpointObjectRequired" => new("Each checkpoint must be an object.", "Include id, name and a condition in each Scenario checkpoint."),
        "CheckpointLimitExceeded" => new("Specify at most 100 checkpoints.", "Keep only the intermediate conditions needed for review."),
        "CheckpointIdInvalid" => new("Use 1 to 128 ASCII letters, digits, dots, hyphens or underscores. Start with a letter or digit.", "id: chest-A"),
        "DuplicateCheckpointId" => new("Use a unique checkpoint ID within the Scenario.", "Give separate checkpoints IDs such as chest-A and chest-B."),
        "CheckpointBooleanRequired" => new("Use true or false, without quotes.", "exposeToPlanner: false"),
        "CheckpointFieldUnknown" => new("Use only id, name, description, condition, exposeToPlanner and useForStagnation.", "Remove unsupported checkpoint fields."),
        "CheckpointConditionInvalid" => new("Use a valid checkpoint condition with the same syntax as goal.success.", "condition: {kind: targets, target: {source: world}, operator: exists}"),
        "UnicodeInvalid" => new("Use valid Unicode text.", "name: 宝箱"),
        "SelectorDistanceInvalid" => new("Use a finite, nonnegative maximum distance in the object selector.", "maxDistance: 2.5"),
        "SchemaInvalid" or "gua-schema-invalid" => new("Check the required fields, types and allowed alternatives in the schema.", "schemaVersion: 1"),
        "DuplicateKey" => new("Keep just one definition of each key in a mapping.", "goal: {objective: Purchase}"),
        "MalformedDocument" or "invalid-json" => new("Check UTF-8, delimiters, quotes and indentation.", "{\"kind\":\"scenario\"}"),
        "YamlFeatureForbidden" => new("Use a single YAML document without tags, anchors, aliases or merge keys.", "kind: scenario"),
        "UnsupportedFormat" => new("Use a supported file extension.", "scenario.json, scenario.yaml or scenario.yml"),
        "DocumentTooLarge" or "document-too-large" => new("Reduce the UTF-8 size of the document.", "Keep a Playtest file within 4 MiB and a packaged Gua input within 1 MiB."),
        "DocumentTooComplex" => new("Reduce nesting, node count or the size of the reference graph.", "Keep a document within 50000 nodes."),
        "DocumentChanged" => new("Finish saving all files before validating.", "Save the Scenario before pinning its hash."),
        "ReferenceMissing" or "ReferenceUnreadable" or "InvalidPath" or "InvalidAllowedRoots" or "PathOutsideAllowedRoots" or "document-unreadable" =>
            new("Check local paths, permissions and the explicit allowed root. Resolve each reference from its containing file.", "validate --allow-root . plan.json"),
        "ReferenceCycle" or "ReferenceKindMismatch" => new("Reference a separate document of the expected kind.", "Use a Scenario for plan.scenario."),
        "HashMismatch" => new("Verify the referenced file and pin the SHA-256 of its exact bytes.", "Changing even a newline changes the hash."),
        "IdentityMismatch" or "DuplicateScenarioId" => new("Check identifiers, definition versions, hashes and uniqueness.", "Register each scenarioId once."),
        "RecordingRangeInvalid" or "RecordingWaitConflict" => new("Check checkpoint order, step boundaries and timing policy.", "beforeStep: 0 is the first boundary. Recorded timing allows no extra checkpoints."),
        "RecordingActionInvalid" => new("Choose a compatible Recording action, target and sensitivity.", "For sensitive input, use a secretKey and a compatible target. Omit the inline value."),
        "EndpointInvalid" => new("Use ws or wss without user info, query or fragment. Keep credentials in a secret reference.", "endpoint: ws://127.0.0.1:17777"),
        "IntegerRange" => new("Use an exact integer in the permitted range.", "maxActions: 50"),
        "NonFiniteNumber" => new("Use a finite number.", "0.25"),
        "ToleranceInvalid" => new("Use a nonnegative finite tolerance for approximatelyEquals.", "tolerance: 0.01"),
        "RegexInvalid" => new("Check the regular expression syntax.", "^Buy$"),
        "TypeMismatch" or "ValueShapeInvalid" or "ValueTypeInvalid" => new("Check the read type, operator and expected Value type together.", "Compare visible with {type: bool, value: true}."),
        "SetDuplicate" => new("Remove duplicate set members.", "value: [1, 2]"),
        "UnknownStandardField" => new("Check the standard field for the target source.", "Use visible on a UI node."),
        "ConditionShapeInvalid" => new("Check which operands the condition requires or forbids.", "countEquals requires count on a targets condition."),
        "ObservationShapeInvalid" => new("Check source identity, completeness and availability.", "An available read includes a typed value."),
        "SegmentTimingInvalid" or "ActionForbidden" or "ActionShapeInvalid" => new("Check operation, inputs and timing against the action contract.", "A single raw input has offsetMilliseconds: 0."),
        "NavigationFixtureMismatch" => new("Use the same fixture in preparation and the Environment.", "The two fixtureId fields must match."),
        "NavigationApproachInvalid" => new("Keep approach points within the survey volume and height range.", "Check each point against survey.min and survey.max."),
        "NavigationBasisInvalid" => new("Use perpendicular unit axes for the navigation plane.", "For Y up, choose X and Z for the two planar axes."),
        "NavigationBasisRequired" => new("Match the movement basis to the reference frame.", "Omit basis for world movement. Supply both axes for camera or body movement."),
        "NavigationIdentityInvalid" => new("Use distinct actor and target identities and match their read selectors.", "Each uncollected read must target its own selector."),
        "NavigationInputRangeInvalid" => new("Each movement axis must span zero.", "minimum: -1, maximum: 1"),
        "NavigationLimitInvalid" => new("Check navigation speed, budgets and finite survey sizes.", "arrival.speedTolerance must not exceed motion.maxSpeed."),
        "NavigationObservationInvalid" => new("Check object read types and distinct vector components.", "Use three different number reads for velocity and a bool read for grounded."),
        "NavigationRegionInvalid" => new("Use ordered survey bounds and an intersecting height range.", "On each axis, min must be less than max."),
        "NavigationShapeInvalid" => new("Check the capsule dimensions and center above the foot.", "Height must be at least twice the radius. The center is half the height above the foot."),
        "SchemaReferenceMissing" or "unknown-gua-schema" => new("Check the CLI package and bundled schema names.", "selector.schema.json"),
        "validation-interrupted" or "Interrupted" => new("Validation was interrupted. No result was established.", "Run validate again when ready."),
        "validation-provider-failed" or "explicit-validation-arguments-required" => new("Check the validation arguments and local file access.", "validate --allow-root . scenario.json"),
        _ => null
    };

    internal static ValidationDiagnostic Create(string code, string id, string? pointer = null,
        SourcePosition? start = null, SourcePosition? end = null, IReadOnlyList<string>? suggestions = null)
    {
        var help = Explain(code) ?? Explain("SchemaInvalid")!;
        return new(code, "error", id, pointer, start, end, help.Message, suggestions is { Count: > 0 } ? suggestions : [help.Example]);
    }
}
