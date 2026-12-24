using System.Text.RegularExpressions;

namespace Gua.Playtest.Core.Contracts;

// Only public identifiers and structural metadata cross this boundary. Never retain
// a raw SDK node, Observe value, description, binding, label, example or endpoint.
public sealed record ObservedState(string Source, string RuntimeId, string Name, string? Type,
    string? ElementType, string? EnumType);
public sealed record ObservedUi(string Id, string[] Actions);
public sealed record PublicRange(double Minimum, double Maximum);
public sealed record SchemaBounds(double? Minimum, double? Maximum);
public sealed record DeclaredAction(string Id, string ArgumentType, PublicRange? Range, bool Holdable,
    string Risk, bool RequiresConfirmation)
{
    public SchemaBounds? Number { get; init; }
    public SchemaBounds? X { get; init; }
    public SchemaBounds? Y { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }

    internal bool ValidConstraints(bool metadata)
    {
        if (Range is { } r && (ArgumentType is "button" or "text" || !double.IsFinite(r.Minimum) ||
            !double.IsFinite(r.Maximum) || r.Minimum > r.Maximum)) return false;
        if (Number is null && X is null && Y is null && MinLength is null && MaxLength is null) return true;
        if (!metadata || Number is not null && ArgumentType != "axis1d" ||
            (X is not null || Y is not null) && ArgumentType != "vector2" ||
            (MinLength.HasValue || MaxLength.HasValue) && ArgumentType != "text") return false;
        return MinLength is not (< 0 or > 40) && MaxLength is not (< 0 or > 40) && !(MinLength > MaxLength) &&
            Valid(Number) && Valid(X) && Valid(Y);

        bool Valid(SchemaBounds? bounds) => bounds is null ||
            (bounds.Minimum is not null || bounds.Maximum is not null) &&
            !(bounds.Minimum > bounds.Maximum || bounds.Minimum < Range?.Minimum || bounds.Maximum > Range?.Maximum ||
                bounds.Minimum > Range?.Maximum || bounds.Maximum < Range?.Minimum) &&
            double.IsFinite(bounds.Minimum ?? 0) && double.IsFinite(bounds.Maximum ?? 0);
    }
}

public sealed record PublicCatalog(int SchemaVersion, string BuildId, string Profile, string Scope,
    string Completeness, string StateSource, string UiSource, string ActionSource,
    ObservedState[] ObservedStates, ObservedUi[] ObservedUi, DeclaredAction[]? DeclaredActions)
{
    public const int MaxBytes = 1024 * 1024;
    public const int MaxEntries = 4096;

    // The same closed vocabulary and uniqueness checks apply to saved catalogs.
    // A missing getter has unknown type. It is not a string or an empty collection.
    public void Validate()
    {
        if (SchemaVersion != 1 || !Regex.IsMatch(BuildId, @"\A[A-Za-z0-9_-]{1,80}\z") ||
            Profile != "player" || Scope != "currentSession" || Completeness != "partial" ||
            StateSource != "observe-v1" || UiSource != "ui-tree-v2" ||
            (DeclaredActions is null ? ActionSource != "unsupported" : ActionSource is not ("game-input-actions-v1" or "game-input-actions-v2")))
            throw new InvalidDataException();
        ValidateEntries(ObservedStates, ObservedUi, DeclaredActions, ActionSource == "game-input-actions-v2");
    }

    internal static void ValidateEntries(ObservedState[] observedStates, ObservedUi[] observedUi,
        DeclaredAction[]? declaredActions, bool metadata)
    {
        if (observedStates.Length > MaxEntries || observedUi.Length > MaxEntries || declaredActions?.Length > MaxEntries)
            throw new InvalidDataException();

        var states = new HashSet<(string, string, string)>();
        foreach (var s in observedStates)
        {
            if (s is null || s.Source is not ("world" or "ui" or "object") ||
                !(s.Source == "world" ? s.RuntimeId == "" : Identifier(s.RuntimeId)) || !Identifier(s.Name) ||
                !states.Add((s.Source, s.RuntimeId, s.Name)) || !ValidType(s))
                throw new InvalidDataException();
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in observedUi)
        {
            if (node is null || !Identifier(node.Id) || node.Id.StartsWith("playtest-build.", StringComparison.Ordinal) ||
                !ids.Add(node.Id) || node.Actions.Any(a => a is not
                    ("click" or "focus" or "set_value" or "set_checked" or "select" or "scroll" or "press_key")) ||
                node.Actions.Distinct().Count() != node.Actions.Length)
                throw new InvalidDataException();
        }
        ids.Clear();
        foreach (var a in declaredActions ?? [])
        {
            if (a is null || !Regex.IsMatch(a.Id, @"\A[a-z][a-z0-9_.-]{0,126}\z") || !ids.Add(a.Id) ||
                a.ArgumentType is not ("button" or "text" or "axis1d" or "vector2") ||
                a.Risk is not ("safe" or "caution" or "dangerous") ||
                !a.ValidConstraints(metadata))
                throw new InvalidDataException();
        }
    }

    internal static bool Identifier(string value) => value.Length is > 0 and <= 256 &&
        !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl);

    private static bool ValidType(ObservedState state)
    {
        if (state.Type is null) return state.ElementType is null && state.EnumType is null;
        bool collection = state.Type is "list" or "set";
        if (collection != (state.ElementType is not null)) return false;
        var scalar = state.ElementType ?? state.Type;
        if (scalar == "enum")
            return state.EnumType is { Length: <= 256 } &&
                Regex.IsMatch(state.EnumType, @"\A[A-Za-z_][A-Za-z_0-9]*(?:\.[A-Za-z_][A-Za-z_0-9]*)+\z");
        return state.EnumType is null && scalar is "bool" or "integer" or "number" or "string";
    }
}

/// <summary>A game's explicit build-wide Player definitions. A session capture
/// cannot be promoted to this contract by changing its completeness flag.</summary>
public sealed record PublicDefinitions(int SchemaVersion, string BuildId, string Profile, string Scope,
    string Completeness, string Source, ObservedState[] DeclaredStates, ObservedUi[] DeclaredUi,
    string[] ObjectIds, DeclaredAction[] DeclaredActions)
{
    public void Validate()
    {
        if (SchemaVersion != 2 || !Regex.IsMatch(BuildId, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z") ||
            Profile != "player" || Scope != "build" || Completeness != "complete" || Source != "public-definitions" ||
            DeclaredActions is null || ObjectIds.Length > PublicCatalog.MaxEntries ||
            ObjectIds.Any(id => id is null || !PublicCatalog.Identifier(id)))
            throw new InvalidDataException();
        PublicCatalog.ValidateEntries(DeclaredStates, DeclaredUi, DeclaredActions, metadata: true);
        var objects = ObjectIds.ToHashSet(StringComparer.Ordinal);
        var ui = DeclaredUi.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        if (objects.Count != ObjectIds.Length || DeclaredStates.Any(s =>
            s.Source == "ui" && !ui.Contains(s.RuntimeId) || s.Source == "object" && !objects.Contains(s.RuntimeId)))
            throw new InvalidDataException();
    }
}
