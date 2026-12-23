using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gua.Playtest.Core.Contracts;

// Vector representation, space identity, capsule endpoints and query policy use Gua spatial-r1.
// These are configuration and pure calculations, never a movement or spatial-query authority.
public sealed record NavigationVector(double X, double Y, double Z)
{
    public double Dot(NavigationVector b) => X * b.X + Y * b.Y + Z * b.Z;
    public NavigationVector Add(NavigationVector b) => new(X + b.X, Y + b.Y, Z + b.Z);
    public NavigationVector Scale(double k) => new(X * k, Y * k, Z * k);
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);
}
public sealed record NavigationPlane(NavigationVector Up, NavigationVector AxisX, NavigationVector AxisY);
public sealed record NavigationCapsule(string Representation, double Radius, double Height,
    NavigationVector FootOffset, NavigationVector CenterOffset);
public sealed record NavigationAxis(double Minimum, double Maximum, int Polarity);
public sealed record NavigationVectorReads(JsonObject X, JsonObject Y, JsonObject Z);
public sealed record NavigationBasisReads(NavigationVectorReads AxisX, NavigationVectorReads AxisY);
public sealed record NavigationMovement(string Model, string ActionId, string RelativeTo,
    NavigationAxis AxisX, NavigationAxis AxisY, string Release, NavigationBasisReads? Basis = null);
public sealed record NavigationMotion(double MaxSpeed, double MaxStoppingDistance, long MaxStoppingMilliseconds,
    NavigationVectorReads Velocity, JsonObject Grounded);
public sealed record NavigationArrival(double Radius, double SpeedTolerance, double HeightTolerance, double MaxSlopeDegrees);
public sealed record NavigationSurvey(NavigationVector Min, NavigationVector Max, double MinHeight, double MaxHeight,
    double CellSize, double SupportSpacing, string Topology);
public sealed record NavigationBudgets(long MaxObservationAgeMilliseconds, long MaxInputMilliseconds,
    long MaxQueries, long MaxNodes, long MaxEdges, long MaxReplans, long MaxLlmCalls,
    long QueryDeadlineMilliseconds, long MaxApproachCandidates);
public sealed record NavigationTarget(JsonObject Selector, string DomainId, NavigationVector[] ApproachPoints,
    double ApproachRadius, JsonObject Uncollected);
public sealed record NavigationPreparation(string FixtureId, string Clock);
public sealed record NavigationProvenance(string Author, string ParameterSource);
public sealed record NavigationProfile(int SchemaVersion, JsonObject ActorSelector, string ActorDomainId,
    string PositionField, string SpaceId, long SpaceEpoch, NavigationPlane Plane, NavigationCapsule Capsule,
    string QueryPolicyId, string Consistency, NavigationMovement Movement, NavigationMotion Motion,
    NavigationArrival Arrival, NavigationSurvey Survey, NavigationBudgets Budgets, NavigationTarget[] Targets,
    NavigationPreparation Preparation, NavigationProvenance Provenance);

public static class NavigationProfileValidation
{
    public static bool SameMovement(NavigationMovement a, NavigationMovement b)
    {
        try { return JsonNode.DeepEquals(BoundedContractJson.Encode(a), BoundedContractJson.Encode(b)); }
        catch (Exception e) when (e is ContractException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        { return false; }
    }
    public static bool ValidScalar(JsonObject value)
    {
        try
        {
            ContractSchemas.Validate("value-v1.schema.json", BoundedContractJson.Encode(value));
            return true;
        }
        catch (Exception e) when (e is ContractException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        { return false; }
    }
    public static NavigationProfile Copy(NavigationProfile p) => JsonSerializer.Deserialize<NavigationProfile>(
        BoundedContractJson.Encode(p), ContractJson.Options)!;
    public static string ValidateHostDefinitions(JsonObject actions, JsonObject provider)
    {
        try
        {
            // Fixed-capacity UTF-8 writer refuses growth before allocating a full host copy.
            var map = BoundedContractJson.Encode(actions);
            ContractSchemas.Validate("game-input-actions.schema.json", map);
            WireIntegers.CheckActionDefinitions(map);
            var spatial = BoundedContractJson.Encode(provider);
            ContractSchemas.Validate("spatial-r1.schema.json", spatial);
            if (spatial["documentType"]?.GetValue<string>() != "provider") return "NavigationCapabilityUnavailable";
            WireIntegers.CheckFields(spatial, "spaceEpoch");
            WireIntegers.CheckFields(spatial["limits"]!.AsObject(), "maxQueriesPerBatch", "maxHitsPerQuery");
            return "Valid";
        }
        catch (Exception e) when (e is ContractException or JsonException or ArgumentException or InvalidOperationException or OverflowException)
        { return "NavigationCapabilityUnavailable"; }
    }
    /// <summary>Offline structure and internal consistency only. Does not inspect a host or calibrate movement.</summary>
    public static string Validate(NavigationProfile profile)
    {
        try
        {
            var json = BoundedContractJson.Encode(profile);
            ContractSchemas.Validate("navigation-profile.schema.json", json);
            ValidateSemantics(profile);
            return "Valid";
        }
        catch (ContractException e) { return e.Code; }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or NullReferenceException or OverflowException)
        { return "NavigationProfileInvalid"; }
    }

    internal static void ValidateSemantics(NavigationProfile p, DiagnosticCollector? diagnostics = null)
    {
        // The profile is a deserialized copy. Use only declared wire fields
        // and array indices to locate the checks in the original Environment.
        void Reject(string code, string field)
        {
            var error = new ContractException(code);
            if (diagnostics is null) throw error;
            diagnostics.Remember(error);
            diagnostics.Add(code, "/navigation/" + field);
        }

        bool validPlane = ValidPlane(p.Plane);
        if (!validPlane) Reject("NavigationBasisInvalid", "plane");
        if (p.Capsule.Height < 2 * p.Capsule.Radius) Reject("NavigationShapeInvalid", "capsule/radius");
        var expectedCenter = p.Capsule.FootOffset.Add(p.Plane.Up.Scale(p.Capsule.Height / 2));
        if (validPlane && !Near(expectedCenter, p.Capsule.CenterOffset)) Reject("NavigationShapeInvalid", "capsule/centerOffset");
        if (p.Movement.RelativeTo == "world" ? p.Movement.Basis is not null : p.Movement.Basis is null)
            Reject("NavigationBasisRequired", "movement/relativeTo");
        if (p.Movement.AxisX.Minimum >= 0 || p.Movement.AxisX.Maximum <= 0) Reject("NavigationInputRangeInvalid", "movement/axisX");
        if (p.Movement.AxisY.Minimum >= 0 || p.Movement.AxisY.Maximum <= 0) Reject("NavigationInputRangeInvalid", "movement/axisY");
        if (p.Arrival.SpeedTolerance > p.Motion.MaxSpeed) Reject("NavigationLimitInvalid", "arrival/speedTolerance");
        if (!double.IsFinite(p.Motion.MaxSpeed * p.Motion.MaxSpeed)) Reject("NavigationLimitInvalid", "motion/maxSpeed");
        if (p.Budgets.MaxInputMilliseconds > 60000) Reject("NavigationLimitInvalid", "budgets/maxInputMilliseconds");
        var s = p.Survey;
        bool validBounds = !(s.Min.X >= s.Max.X || s.Min.Y >= s.Max.Y || s.Min.Z >= s.Max.Z || s.MinHeight >= s.MaxHeight);
        if (!validBounds) Reject("NavigationRegionInvalid", "survey");
        var up = p.Plane.Up;
        double Project(bool maximum) => ((up.X >= 0) == maximum ? s.Max.X : s.Min.X) * up.X +
            ((up.Y >= 0) == maximum ? s.Max.Y : s.Min.Y) * up.Y + ((up.Z >= 0) == maximum ? s.Max.Z : s.Min.Z) * up.Z;
        var projectedMin = Project(false); var projectedMax = Project(true);
        var validProjection = validPlane && validBounds && double.IsFinite(projectedMin) && double.IsFinite(projectedMax)
            && projectedMax >= s.MinHeight && projectedMin <= s.MaxHeight;
        if (validPlane && validBounds && !validProjection) Reject("NavigationRegionInvalid", "survey");
        // Bound arithmetic as well as declared budgets. Overflow/degenerate scales cannot create an unbounded grid.
        double cells = Math.Ceiling((s.Max.X - s.Min.X) / s.CellSize) * Math.Ceiling((s.Max.Y - s.Min.Y) / s.CellSize)
            * Math.Ceiling((s.Max.Z - s.Min.Z) / s.CellSize);
        if (validBounds && !double.IsFinite(cells)) Reject("NavigationLimitInvalid", "survey/cellSize");
        if (validBounds && !double.IsFinite((s.Max.X - s.Min.X + s.Max.Y - s.Min.Y + s.Max.Z - s.Min.Z) / s.SupportSpacing))
            Reject("NavigationLimitInvalid", "survey/supportSpacing");
        List<string>? uiReads = null;
        NumberVector(p.Motion.Velocity, "motion/velocity");
        if (Components(p.Motion.Velocity).Any(r => !SameActor(r, p.ActorSelector))) Reject("NavigationIdentityInvalid", "motion/velocity");
        Scalar(p.Motion.Grounded, "bool", "motion/grounded");
        if (p.Movement.Basis is { } basis)
        {
            NumberVector(basis.AxisX, "movement/basis/axisX");
            NumberVector(basis.AxisY, "movement/basis/axisY");
        }
        var domains = new HashSet<string>(StringComparer.Ordinal) { p.ActorDomainId };
        var selectors = new List<JsonObject> { p.ActorSelector };
        for (int i = 0; i < p.Targets.Length; i++)
        {
            var t = p.Targets[i];
            var field = FormattableString.Invariant($"targets/{i}/");
            if (!domains.Add(t.DomainId)) Reject("NavigationIdentityInvalid", field + "domainId");
            if (selectors.Any(s => JsonNode.DeepEquals(s, t.Selector))) Reject("NavigationIdentityInvalid", field + "selector");
            selectors.Add(t.Selector);
            Scalar(t.Uncollected, "bool", field + "uncollected");
            if (!SameActor(t.Uncollected, t.Selector)) Reject("NavigationIdentityInvalid", field + "uncollected/target");
            if (t.ApproachPoints.LongLength > p.Budgets.MaxApproachCandidates) Reject("NavigationLimitInvalid", field + "approachPoints");
            if (!validProjection) continue;
            for (int j = 0; j < t.ApproachPoints.Length; j++)
            {
                var point = t.ApproachPoints[j];
                if (!Contains(s, point) || point.Dot(p.Plane.Up) < s.MinHeight || point.Dot(p.Plane.Up) > s.MaxHeight)
                    Reject("NavigationApproachInvalid", field + FormattableString.Invariant($"approachPoints/{j}"));
            }
        }
        // Keep the legacy ordering of source checks after all target checks.
        if (uiReads is not null) foreach (var field in uiReads) Reject("NavigationObservationInvalid", field);
        if (!SameActor(p.Motion.Grounded, p.ActorSelector)) Reject("NavigationIdentityInvalid", "motion/grounded/target");

        void NumberVector(NavigationVectorReads v, string field)
        {
            Scalar(v.X, "number", field + "/x");
            Scalar(v.Y, "number", field + "/y");
            Scalar(v.Z, "number", field + "/z");
            if (JsonNode.DeepEquals(v.X, v.Y) || JsonNode.DeepEquals(v.X, v.Z) || JsonNode.DeepEquals(v.Y, v.Z))
                Reject("NavigationObservationInvalid", field);
        }

        void Scalar(JsonObject read, string type, string field)
        {
            try { ContractSemantics.CheckRead(read); }
            catch (ContractException error) when (diagnostics is not null) { Reject(error.Code, field); return; }
            if (read["valueType"]?["type"]?.GetValue<string>() != type) Reject("NavigationObservationInvalid", field + "/valueType");
            if (read["target"]?["source"]?.GetValue<string>() == "ui") (uiReads ??= []).Add(field + "/target/source");
        }
    }
    public static IEnumerable<JsonObject> Reads(NavigationProfile p)
    {
        foreach (var r in Components(p.Motion.Velocity)) yield return r;
        yield return p.Motion.Grounded;
        if (p.Movement.Basis is { } b)
            foreach (var r in Components(b.AxisX).Concat(Components(b.AxisY))) yield return r;
        foreach (var t in p.Targets) yield return t.Uncollected;
    }
    public static IEnumerable<JsonObject> Components(NavigationVectorReads v) { yield return v.X; yield return v.Y; yield return v.Z; }
    private static bool SameActor(JsonObject r, JsonObject selector) => r["target"]?["source"]?.GetValue<string>() == "object"
        && JsonNode.DeepEquals(r["target"]?["selector"], selector);
    public static bool Contains(NavigationSurvey s, NavigationVector v) => v.IsFinite && v.X >= s.Min.X && v.X <= s.Max.X
        && v.Y >= s.Min.Y && v.Y <= s.Max.Y && v.Z >= s.Min.Z && v.Z <= s.Max.Z;
    public static bool ValidPlane(NavigationPlane p) => Unit(p.Up) && Unit(p.AxisX) && Unit(p.AxisY)
        && Math.Abs(p.Up.Dot(p.AxisX)) <= 1e-6 && Math.Abs(p.Up.Dot(p.AxisY)) <= 1e-6 && Math.Abs(p.AxisX.Dot(p.AxisY)) <= 1e-6;
    private static bool Unit(NavigationVector v) => v.IsFinite && Math.Abs(v.Dot(v) - 1) <= 1e-6;
    public static bool Near(NavigationVector a, NavigationVector b) => a.IsFinite && b.IsFinite
        && Math.Abs(a.X - b.X) <= 1e-6 && Math.Abs(a.Y - b.Y) <= 1e-6 && Math.Abs(a.Z - b.Z) <= 1e-6;
}
