using System.Text.RegularExpressions;

namespace Gua.Playtest.GuaIntegration;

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
    internal const int MaxEntries = 4096;

    // The same closed vocabulary and uniqueness checks apply to saved catalogs.
    // A missing getter has unknown type. It is not a string or an empty collection.
    public void Validate()
    {
        if (SchemaVersion != 1 || !Regex.IsMatch(BuildId, @"\A[A-Za-z0-9_-]{1,80}\z") ||
            Profile != "player" || Scope != "currentSession" || Completeness != "partial" ||
            StateSource != "observe-v1" || UiSource != "ui-tree-v2" ||
            (DeclaredActions is null ? ActionSource != "unsupported" : ActionSource is not ("game-input-actions-v1" or "game-input-actions-v2")) ||
            ObservedStates.Length > MaxEntries || ObservedUi.Length > MaxEntries || DeclaredActions?.Length > MaxEntries)
            throw new InvalidDataException();

        var states = new HashSet<(string, string, string)>();
        foreach (var s in ObservedStates)
        {
            if (s is null || s.Source is not ("world" or "ui" or "object") ||
                !(s.Source == "world" ? s.RuntimeId == "" : Identifier(s.RuntimeId)) || !Identifier(s.Name) ||
                !states.Add((s.Source, s.RuntimeId, s.Name)) || !ValidType(s))
                throw new InvalidDataException();
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in ObservedUi)
        {
            if (node is null || !Identifier(node.Id) || node.Id.StartsWith("playtest-build.", StringComparison.Ordinal) ||
                !ids.Add(node.Id) || node.Actions.Any(a => a is not
                    ("click" or "focus" or "set_value" or "set_checked" or "select" or "scroll" or "press_key")) ||
                node.Actions.Distinct().Count() != node.Actions.Length)
                throw new InvalidDataException();
        }
        ids.Clear();
        foreach (var a in DeclaredActions ?? [])
        {
            if (a is null || !Regex.IsMatch(a.Id, @"\A[a-z][a-z0-9_.-]{0,126}\z") || !ids.Add(a.Id) ||
                a.ArgumentType is not ("button" or "text" or "axis1d" or "vector2") ||
                a.Risk is not ("safe" or "caution" or "dangerous") ||
                !a.ValidConstraints(ActionSource == "game-input-actions-v2"))
                throw new InvalidDataException();
        }
    }

    private static bool Identifier(string value) => value.Length is > 0 and <= 256 &&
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
