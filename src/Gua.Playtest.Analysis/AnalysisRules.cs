using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

/// <summary>Rule IDs are also accepted by the offline explain command.</summary>
public static class AnalysisRules
{
    public static bool IsLintRule(string code) => LintHelp(code) is not null;

    private static DiagnosticHelp? LintHelp(string code) => code switch
    {
        "ConflictingBounds" => new("These numeric requirements cannot be true together in one observation.",
            "Review bounds on this read in the same all group."),
        "DuplicateCondition" => new("The same condition appears twice in this group.",
            "Review the repeated condition and its intended target."),
        "DuplicateActionId" => new("This action ID is already in the allowed set.",
            "Keep the first occurrence. Only previewed removals can be applied by --fix."),
        "HoldExceedsDeadline" => new("Even an immediate start cannot finish this hold before the real-time run limit.",
            "Review the continuous duration and the effective real-time limit."),
        "HoldStartsTooLate" => new("The inner hold cannot complete by the inclusive start deadline.",
            "Review the nested holds and the outer withinMilliseconds."),
        "ActionNotPermitted" => new("The specified Environment excludes this action from the effective set.",
            "Review this ID against permissions.actionIds and rawInput. Check other routes separately."),
        _ => null
    };

    public static DiagnosticHelp? Explain(string code) => LintHelp(code) ?? (code switch
    {
        "CatalogTargetUnknown" => new("The target build is unspecified.", "Supply --build-id or --environment."),
        "CatalogBuildMismatch" => new("The catalog describes a different build.", "Use a catalog for the target build."),
        "CatalogProfileMismatch" => new("The selected profile is outside the public Player scope.", "Use matching Player definitions."),
        "CatalogIdMissing" => new("This ID is absent from the complete public definitions.", "Check the exact ID and source."),
        "CatalogNotObserved" => new("This ID was not observed in the current session.", "Inspect the relevant screen or supply complete definitions."),
        "CatalogSelectorUnknown" => new("The catalog cannot resolve this selector.", "Check dynamic selectors against the game."),
        "CatalogTypeUnknown" => new("There is no public type for this field.", "Supply a definition with type information."),
        "CatalogTypeMismatch" => new("The declared read type differs from the public type.", "Check type, elementType and enumType together."),
        "CatalogOperatorMismatch" => new("The operator does not support the public type.", "Choose a compatible operator and expected Value."),
        "CatalogActionsUnknown" => new("No public semantic Action Map was available.", "Supply an Action Map for the selected build."),
        "CatalogOperationMismatch" => new("This operation is incompatible with the public action definition.", "Check the operation, argument type and holdability."),
        "CatalogArgumentMissing" => new("The action requires a missing argument.", "Provide the required action ID or Set value."),
        "CatalogArgumentType" => new("The supplied argument has the wrong shape or type.", "Use the declared button, axis1d, vector2 or text shape."),
        "CatalogArgumentRange" => new("The supplied argument is outside the public limits.", "Check the inclusive bounds and text length."),
        "CatalogSecretUnknown" => new("Offline analysis does not resolve secret arguments.", "Check the secret through the approved runtime."),
        "CatalogUnsupported" => new("This input is outside the scope of the public catalog.", "Check the input separately."),
        "InvalidCatalog" => new("The local public catalog is inaccessible or invalid.", "Use an admitted inspect export or build definition file."),
        _ => null
    });
}
