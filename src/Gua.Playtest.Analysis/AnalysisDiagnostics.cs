using System.Text.Json.Nodes;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

public sealed record EvidenceLocation(string DocumentId, string Pointer, SourcePosition? Start, SourcePosition? End);

/// <summary>The v1 diagnostic fields plus the other end of a conflict, if any.
/// Suggestions for catalog IDs are drawn only from the designated public input.</summary>
public sealed record AnalysisDiagnostic(string Code, string Severity, string DocumentId, string Pointer,
    SourcePosition? Start, SourcePosition? End, string Message, IReadOnlyList<string> Suggestions,
    EvidenceLocation? Related);

public sealed record AnalysisReport(IReadOnlyList<AnalysisDiagnostic> Diagnostics, int Count)
{
    public int Version => 1;
    public int Limit => ValidationDiagnostics.Maximum;
    public bool Truncated => Count > Diagnostics.Count;
    public bool RuntimeVerified => false;
    public CatalogCoverage? Coverage { get; init; }
    public IReadOnlyList<LintEdit>? Fixes { get; init; }
    public int Applied { get; init; }
}

internal readonly record struct Location(ValidatedFile File, string Pointer, string? DocumentId = null)
{
    public EvidenceLocation Resolve()
    {
        var span = File.Locate(Pointer);
        return new(DocumentId ?? File.DocumentId, Pointer, span?.Start, span?.End);
    }
}

internal sealed class Findings
{
    private readonly List<AnalysisDiagnostic> items = [];
    private int count;

    public void Add(string code, string severity, Location location, Location? related = null,
        IReadOnlyList<string>? suggestions = null)
    {
        var help = AnalysisRules.Explain(code) ?? throw new InvalidOperationException();
        var point = location.Resolve();
        var item = new AnalysisDiagnostic(code, severity, point.DocumentId, point.Pointer,
            point.Start, point.End, help.Message, suggestions ?? [help.Example], related?.Resolve());
        count++;
        // Bound the displayed list, never the analysis or its exit status.
        var at = items.BinarySearch(item, Order);
        if (at < 0) at = ~at;
        if (at >= ValidationDiagnostics.Maximum) return;
        items.Insert(at, item);
        if (items.Count > ValidationDiagnostics.Maximum) items.RemoveAt(ValidationDiagnostics.Maximum);
    }

    private static readonly Comparer<AnalysisDiagnostic> Order = Comparer<AnalysisDiagnostic>.Create((a, b) =>
    {
        var n = string.CompareOrdinal(a.DocumentId, b.DocumentId);
        if (n == 0) n = Nullable.Compare(a.Start?.Line, b.Start?.Line);
        if (n == 0) n = Nullable.Compare(a.Start?.Column, b.Start?.Column);
        if (n == 0) n = string.CompareOrdinal(a.Pointer, b.Pointer);
        return n != 0 ? n : string.CompareOrdinal(a.Code, b.Code);
    });

    public AnalysisReport Report() => new(items.AsReadOnly(), count);
}

internal readonly record struct Condition(JsonObject Node, string Pointer)
{
    public string Kind => (string)Node["kind"]!;
    public Condition Inner => new(Node["condition"]!.AsObject(), Pointer + "/condition");

    public IEnumerable<Condition> Children()
    {
        var children = Node["conditions"]!.AsArray();
        for (int i = 0; i < children.Count; i++)
            yield return new(children[i]!.AsObject(), $"{Pointer}/conditions/{i}");
    }

    public static IEnumerable<Condition> Roots(JsonObject document)
    {
        if (document["setup"] is JsonObject setup) yield return new(setup, "/setup");
        if (document["goal"]?["success"] is JsonObject success) yield return new(success, "/goal/success");
        if (document["goal"]?["failure"] is JsonObject failure) yield return new(failure, "/goal/failure");
        if (document["initial"] is JsonObject initial) yield return new(initial, "/initial");
        if (document["checkpoints"] is JsonArray points)
            for (int i = 0; i < points.Count; i++)
                yield return new(points[i]!["condition"]!.AsObject(), $"/checkpoints/{i}/condition");
    }
}
