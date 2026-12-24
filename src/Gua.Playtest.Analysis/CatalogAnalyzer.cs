using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;

namespace Gua.Playtest.Analysis;

public sealed record CatalogCoverage(int SchemaVersion, string Profile, string Scope, string Completeness,
    bool TargetMatched, int Matched, int Conflicts, int Unverified, IReadOnlyList<string> Reasons)
{
    public ValidationResult Result() => Conflicts > 0 ? new(ValidationStatus.Invalid, "CatalogMismatch")
        : Unverified > 0 ? new(ValidationStatus.Unavailable, "CatalogUnverified")
        : new(ValidationStatus.Valid, Matched == 0 ? "CatalogNoReferences" : "CatalogMatched");
}

/// <summary>Indexes only validated public metadata. Does not read files, query a
/// host, resolve secrets, execute selectors or infer a build from a Scenario ID.</summary>
public sealed partial class CatalogAnalyzer
{
    private readonly string build;
    private readonly bool complete;
    private readonly Dictionary<(string Source, string Id, string Name), ObservedState> states;
    private readonly ILookup<(string Source, string Id), string> names;
    private readonly Dictionary<string, HashSet<string>> ui;
    private readonly HashSet<string> objects;
    private readonly Dictionary<string, DeclaredAction>? actions;
    private readonly HashSet<string> operations;

    public static CatalogAnalyzer Create(PublicCatalog snapshot)
    {
        snapshot.Validate();
        return new(snapshot.BuildId, false, snapshot.ObservedStates, snapshot.ObservedUi,
            snapshot.ObservedStates.Where(s => s.Source == "object").Select(s => s.RuntimeId), snapshot.DeclaredActions);
    }

    public static CatalogAnalyzer Create(PublicDefinitions definitions)
    {
        definitions.Validate();
        return new(definitions.BuildId, true, definitions.DeclaredStates, definitions.DeclaredUi,
            definitions.ObjectIds, definitions.DeclaredActions);
    }

    private CatalogAnalyzer(string build, bool complete, ObservedState[] states, ObservedUi[] nodes,
        IEnumerable<string> objectIds, DeclaredAction[]? actions)
    {
        this.build = build;
        this.complete = complete;
        this.states = states.ToDictionary(s => (s.Source, s.RuntimeId, s.Name));
        names = states.ToLookup(s => (s.Source, s.RuntimeId), s => s.Name);
        ui = nodes.ToDictionary(n => n.Id, n => n.Actions.ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        // A UI Observe registration can be present when its node is absent
        // from the visible tree. It identifies the node, never its actions.
        foreach (var state in states)
            if (state.Source == "ui") ui.TryAdd(state.RuntimeId, new(StringComparer.Ordinal));
        objects = objectIds.ToHashSet(StringComparer.Ordinal);
        operations = nodes.SelectMany(n => n.Actions).ToHashSet(StringComparer.Ordinal);
        this.actions = actions?.ToDictionary(a => a.Id, StringComparer.Ordinal);
    }

    public AnalysisReport Analyze(StaticValidationReport report, string? buildId, string profile = "Player",
        CancellationToken token = default)
    {
        if (!report.IsValid) throw new ArgumentException(nameof(report));
        token.ThrowIfCancellationRequested();
        var check = new Check(this, token);
        var entry = report.Files.Values.Single(f => f.DocumentId == "entry");
        var environment = report.Document as EnvironmentDocument;
        string? problem = profile != "Player" || environment is { Profile: not "Player" } ? "CatalogProfileMismatch"
            : buildId is null && environment is null ? "CatalogTargetUnknown"
            : buildId is not null && buildId != build || environment is not null && environment.BuildId != build
                ? "CatalogBuildMismatch" : null;
        if (problem is not null) check.Unknown(problem, new(entry, ""));
        else if (report.Document is ScenarioDocument or EnvironmentDocument or ReplayPlanDocument or PlannerDecisionDocument)
        {
            foreach (var file in report.Files.Values)
            {
                token.ThrowIfCancellationRequested();
                check.Visit(file);
            }
        }
        else check.Unknown("CatalogUnsupported", new(entry, "/kind"));
        return check.Result(problem is null);
    }

    private sealed partial class Check(CatalogAnalyzer catalog, CancellationToken token)
    {
        private readonly Findings findings = new();
        private readonly SortedSet<string> reasons = new(StringComparer.Ordinal);
        private int matched, conflicts, unverified;
        private int suggestionBudget = 100_000;

        public AnalysisReport Result(bool targetMatched) => findings.Report() with
        {
            Coverage = new(catalog.complete ? 2 : 1, "player", catalog.complete ? "build" : "currentSession",
                catalog.complete ? "complete" : "partial", targetMatched, matched, conflicts, unverified, reasons.ToArray())
        };

        public void Unknown(string code, Location point, IReadOnlyList<string>? suggestions = null)
        {
            unverified++;
            reasons.Add(code);
            findings.Add(code, "warning", point, suggestions: suggestions);
        }

        private void Error(string code, Location point, IReadOnlyList<string>? suggestions = null)
        {
            conflicts++;
            findings.Add(code, "error", point, suggestions: suggestions);
        }

        private void Missing(Location point, string id, IEnumerable<string> candidates)
        {
            var suggestions = new SortedSet<string>(StringComparer.Ordinal);
            // Avoid an unbounded product of untrusted document and catalog sizes.
            foreach (var candidate in candidates)
            {
                if (--suggestionBudget < 0) break;
                if (Near(id, candidate) && candidate.All(c => char.IsLetterOrDigit(c) || c is '_' or '.' or '-'))
                {
                    suggestions.Add(candidate);
                    if (suggestions.Count > 3) suggestions.Remove(suggestions.Max!);
                }
            }
            if (catalog.complete) Error("CatalogIdMissing", point, suggestions.ToArray());
            else Unknown("CatalogNotObserved", point, suggestions.ToArray());
        }

        // One insertion, deletion, substitution or adjacent transposition.
        private static bool Near(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
        {
            if (Math.Abs(a.Length - b.Length) > 1) return false;
            int i = 0;
            while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
            if (i == Math.Min(a.Length, b.Length)) return true;
            if (a.Length > b.Length) return a[(i + 1)..].SequenceEqual(b[i..]);
            if (a.Length < b.Length) return a[i..].SequenceEqual(b[(i + 1)..]);
            return a[(i + 1)..].SequenceEqual(b[(i + 1)..]) ||
                i + 1 < a.Length && a[i] == b[i + 1] && a[i + 1] == b[i] && a[(i + 2)..].SequenceEqual(b[(i + 2)..]);
        }

        public void Visit(ValidatedFile file)
        {
            var doc = file.CopyJson();
            foreach (var root in Condition.Roots(doc)) VisitCondition(file, root);
            if (doc["constraints"]?["allowedActionIds"] is JsonArray allowed)
                Allowed(file, allowed, "/constraints/allowedActionIds");
            if (doc["permissions"] is JsonObject permissions)
            {
                Allowed(file, permissions["actionIds"]!.AsArray(), "/permissions/actionIds");
                Reads(file, permissions["reads"]!.AsArray(), "/permissions/reads");
                if (doc["navigation"] is not null) Unknown("CatalogUnsupported", new(file, "/navigation"));
            }
            if (doc["decision"] is JsonObject decision) Decision(file, decision);
            if (doc["steps"] is JsonArray steps) Recording(file, steps);
        }

        private void VisitCondition(ValidatedFile file, Condition node)
        {
            token.ThrowIfCancellationRequested();
            switch (node.Kind)
            {
                case "all" or "any":
                    foreach (var child in node.Children()) VisitCondition(file, child);
                    break;
                case "time": VisitCondition(file, node.Inner); break;
                case "targets":
                    Target(file, node.Node["target"]!, node.Pointer + "/target");
                    break;
                case "assertion":
                    Read(file, node.Node["read"]!, node.Pointer + "/read", node);
                    break;
            }
        }

        private void Reads(ValidatedFile file, JsonArray reads, string path)
        {
            for (int i = 0; i < reads.Count; i++) Read(file, reads[i]!, $"{path}/{i}");
        }

        private void Read(ValidatedFile file, JsonNode read, string path, Condition? assertion = null)
        {
            var target = read["target"]!;
            var id = Target(file, target, path + "/target");
            if (id is null) return;
            if ((string)read["region"]! == "standard")
            {
                // Core has checked the statically known standard fields. The catalog
                // never describes the dynamic type of state.* or UI value fields.
                var field = (string)read["field"]!;
                if (field is "value" or "state.value" ||
                    (string)target["source"]! == "object" && field.StartsWith("state.", StringComparison.Ordinal))
                    Unknown("CatalogTypeUnknown", new(file, path + "/valueType"));
                return;
            }
            var source = (string)target["source"]!;
            var name = (string)read["name"]!;
            if (!catalog.states.TryGetValue((source, id, name), out var state))
            {
                Missing(new(file, path + "/name"), name, catalog.names[(source, id)]);
                return;
            }
            var point = new Location(file, path + "/valueType");
            if (state.Type is null) { Unknown("CatalogTypeUnknown", point); return; }
            var actual = new ValueTypeIdentity(state.Type, state.ElementType ?? "", state.EnumType ?? "");
            if (actual != ValueTypeIdentity.Read(read["valueType"]!))
            {
                Error("CatalogTypeMismatch", point);
                if (assertion is { } leaf && !actual.SupportsOperator((string)leaf.Node["operator"]!))
                    Error("CatalogOperatorMismatch", new(file, leaf.Pointer + "/operator"));
            }
            else matched++;
        }

        private string? Target(ValidatedFile file, JsonNode target, string path)
        {
            var source = (string)target["source"]!;
            if (source == "world") return "";
            return Selector(file, source, target["selector"]!, path + "/selector");
        }

        private string? Selector(ValidatedFile file, string source, JsonNode selector, string path)
        {
            var ids = source == "ui" ? (IEnumerable<string>)catalog.ui.Keys : catalog.objects;
            bool CheckId(string target, string pointer)
            {
                if (source == "ui" ? catalog.ui.ContainsKey(target) : catalog.objects.Contains(target))
                {
                    matched++;
                    return true;
                }
                Missing(new(file, pointer), target, ids);
                return false;
            }

            if (selector["scope"]?["parentId"] is { } parent) CheckId((string)parent!, path + "/scope/parentId");
            if (selector["near"]?["relativeToObjectId"] is { } relative) CheckId((string)relative!, path + "/near/relativeToObjectId");
            if (selector["id"] is not JsonObject criterion || (string?)criterion["match"] is not (null or "exact"))
            {
                Unknown("CatalogSelectorUnknown", new(file, path));
                return null;
            }
            var id = (string)criterion["value"]!;
            if (selector.AsObject().Count > 1) Unknown("CatalogSelectorUnknown", new(file, path));
            return CheckId(id, path + "/id/value") ? id : null;
        }
    }
}
