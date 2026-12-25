using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Gua.Playtest.Core.Assertions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Runner.Artifacts;

// The content-addressed, sanitized Scenario in run.json owns local labels. Never
// recover a missing label from the current registry, objective or condition.
internal sealed record CheckpointLabel(string Id, string Name, string? Description)
{
    internal static CheckpointLabel[] Read(JsonElement scenario)
    {
        if (!scenario.TryGetProperty("checkpoints", out var points)) return [];
        if (points.ValueKind != JsonValueKind.Array || points.GetArrayLength() > 100)
            throw new InvalidDataException("CheckpointDefinitionsInvalid");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return points.EnumerateArray().Select(point =>
        {
            if (point.ValueKind != JsonValueKind.Object ||
                !point.TryGetProperty("id", out var key) || key.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                !point.TryGetProperty("name", out var label) || label.ValueKind is not (JsonValueKind.String or JsonValueKind.Null) ||
                point.TryGetProperty("description", out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new InvalidDataException("CheckpointLabelInvalid");
            var id = key.GetString() ?? "";
            if (id.Length != 0 && (!ValidId(id) || !ids.Add(id))) throw new InvalidDataException("CheckpointIdInvalid");
            var name = label.GetString();
            var description = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            return new CheckpointLabel(id, ScenarioReview.IsValidLabel(name) ? name! : "チェックポイント",
                ScenarioReview.ValidDescription(description) ? description : null);
        }).ToArray();
    }

    internal static bool ValidId(string? value) => value is { Length: > 0 and <= 128 } &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');
}

internal sealed record CheckpointReceipt(ArtifactState State, long? Bytes = null, string? Sha256 = null);

/// <summary>Private sidecar. TimeSpan uses the invariant, lossless JSON representation.
/// Initial is separate from counted reaches. No raw observations or expressions.</summary>
internal sealed record CheckpointArchive(int SchemaVersion, string RunId, RunIdentity Identity,
    string ScenarioCopySha256, CheckpointResult[] Checkpoints)
{
    internal const string FileName = "checkpoints.json";
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(info =>
        {
            // This init-only property is outside the required constructor parameters.
            // In v1 its absence cannot be interpreted as "no previous action".
            if (info.Type == typeof(CheckpointReach))
                info.Properties.Single(p => p.Name == "actionReferenceIncomplete").IsRequired = true;
        }),
        IgnoreReadOnlyProperties = true, Converters = { new EnumName<CheckpointStatus>(), new EnumName<EvaluationCode>() }
    };

    // StringEnumConverter also accepts comma-separated flag combinations on non-flag enums.
    private sealed class EnumName<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var name = reader.GetString();
            return Enum.TryParse<T>(name, out var value) && Enum.GetName(value) == name ? value : throw new JsonException();
        }
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(Enum.GetName(value) ?? throw new JsonException());
    }

    // Trace references are opaque text, not Scenario IDs or file paths.
    private static bool ValidReference(string? id) => id is { Length: <= 128 } && ScenarioReview.IsValidLabel(id);

    internal static CheckpointResult Redact(CheckpointResult point, PersistenceRedactor policy)
    {
        CheckpointReach Clean(CheckpointReach item)
        {
            var ids = policy.IsSensitiveField("traceObservationIds") ? [] :
                item.TraceObservationIds.Where(id => ValidReference(id) && policy.Redact(id) == id).ToArray();
            return item with { TraceObservationIds = ids,
                TraceReferencesIncomplete = item.TraceReferencesIncomplete || ids.Length != item.TraceObservationIds.Count };
        }
        return point with
        {
            Id = policy.IsSensitiveField("id") ? "" : policy.Redact(point.Id),
            Initial = point.Initial is null ? null : Clean(point.Initial), Reaches = point.Reaches.Select(Clean).ToArray()
        };
    }

    internal void Validate(string runId, RunIdentity identity, string copyHash, CheckpointLabel[] definitions)
    {
        Require(SchemaVersion == 1 && RunId == runId && Identity == identity && ScenarioCopySha256 == copyHash &&
            Checkpoints.Length is > 0 and <= 100 && Checkpoints.Length == definitions.Length);
        int history = 0, losses = 0;
        // The simpler BeginRunning() adapter has no certified initial capture.
        // Its observation #1 can be a normal, counted reach.
        var hasInitialCapture = Checkpoints.Any(point => point?.Initial is not null);
        var captures = new SortedDictionary<long, (TimeSpan Real, TimeSpan Condition, bool Confirmation)>();
        var actions = new Dictionary<long, (long? Number, bool Incomplete)>();
        void Capture(long number, TimeSpan time, TimeSpan condition, bool confirmation)
        {
            Require(number is >= 1 and <= 9007199254740991 && time >= TimeSpan.Zero && condition >= TimeSpan.Zero);
            var pair = (time, condition, confirmation);
            if (captures.TryGetValue(number, out var prior)) Require(prior == pair);
            else captures.Add(number, pair);
        }
        for (var i = 0; i < Checkpoints.Length; i++)
        {
            var point = Checkpoints[i] ?? throw new InvalidDataException();
            Require(point.Id == definitions[i].Id && point.Reaches.Count <= 1024 && point.Losses.Count <= 1024 &&
                (history += point.Reaches.Count) <= 1024 &&
                (losses += point.Losses.Count) <= 1024 && point.ReachCount >= point.Reaches.Count &&
                point.ReachCount <= 9007199254740991 && point.MissingSamples is >= 0 and <= 9007199254740991 &&
                point.UnknownSamples is >= 0 and <= 9007199254740991 && point.OmittedLosses is >= 0 and <= 9007199254740991 &&
                point.LastUnknownCode.HasValue == (point.UnknownSamples != 0));
            var loss = point.UnknownSamples != 0 || point.MissingSamples != 0 || point.HadGap;
            Require(point.Status switch
            {
                CheckpointStatus.InitiallyReached => point.InitiallyReached,
                CheckpointStatus.Reached => !point.InitiallyReached && point.ReachCount > 0,
                CheckpointStatus.NotReached => !point.InitiallyReached && point.ReachCount == 0 && !loss,
                CheckpointStatus.NotEvaluated => !point.InitiallyReached && point.ReachCount == 0 &&
                    point.UnknownSamples == 0 && !point.HadGap,
                CheckpointStatus.Indeterminate => !point.InitiallyReached && point.ReachCount == 0 && loss,
                _ => false
            });
            var reached = point.InitiallyReached || point.ReachCount > 0;
            Require(point.FirstConfirmedAt.HasValue == reached && point.LastConfirmedAt.HasValue == reached &&
                (!reached || point.FirstConfirmedAt >= TimeSpan.Zero && point.LastConfirmedAt >= point.FirstConfirmedAt));
            if (!point.InitiallyReached && point.ReachCount == 1) Require(point.FirstConfirmedAt == point.LastConfirmedAt);
            // A cursor gap alone can coexist with True or False. Unavailable
            // observations cannot count as a reach or re-arm another reach.
            var unavailable = point.Losses.Where(item => item is { Missing: true } or { UnknownCode: not null })
                .Select(item => item.ObservationNumber).ToHashSet();
            long previous = 0;
            if (point.Initial is { } initial)
            {
                Require(initial.RunElapsed == TimeSpan.Zero && initial.ConditionElapsed == TimeSpan.Zero &&
                    initial.ObservationNumber == 1 && initial.PreviousActionNumber is null &&
                    !initial.ActionReferenceIncomplete && !initial.UsesConfirmationTime);
                Reach(initial);
            }
            foreach (var reach in point.Reaches)
            {
                if (reach is null || hasInitialCapture && reach.ObservationNumber == 1) throw new InvalidDataException();
                Reach(reach);
            }
            void Reach(CheckpointReach reach)
            {
                Require(reach.ObservationNumber > previous && reach.PreviousActionNumber is not (<= 0 or > 9007199254740991) &&
                    (!reach.ActionReferenceIncomplete || reach.PreviousActionNumber is null) &&
                    (previous != 0 || point.FirstConfirmedAt == reach.RunElapsed) && reach.RunElapsed <= point.LastConfirmedAt &&
                    reach.TraceObservationIds.Count <= 16 && (reach.TraceObservationIds.Count > 0 || reach.TraceReferencesIncomplete) &&
                    reach.TraceObservationIds.All(ValidReference));
                Capture(reach.ObservationNumber, reach.RunElapsed, reach.ConditionElapsed, reach.UsesConfirmationTime);
                var action = (reach.PreviousActionNumber, reach.ActionReferenceIncomplete);
                if (!actions.TryAdd(reach.ObservationNumber, action)) Require(actions[reach.ObservationNumber] == action);
                Require(!unavailable.Contains(reach.ObservationNumber));
                if (previous != 0)
                {
                    // Only reject an impossible history. False samples themselves
                    // are not persisted. Walk the bounded losses, never an ordinal range.
                    var candidate = previous + 1;
                    while (unavailable.Contains(candidate)) candidate++;
                    Require(candidate < reach.ObservationNumber);
                }
                previous = reach.ObservationNumber;
            }
            if (reached && !point.HistoryTruncated)
                Require(point.LastConfirmedAt == (point.Reaches.LastOrDefault() ?? point.Initial)?.RunElapsed);
            previous = 0;
            foreach (var item in point.Losses)
            {
                if (item is null) throw new InvalidDataException();
                Require(item.ObservationNumber > previous && (item.Missing || item.Gap || item.UnknownCode.HasValue) &&
                    (!item.Missing || !item.Gap && item.UnknownCode is null));
                Capture(item.ObservationNumber, item.RunElapsed, item.ConditionElapsed, item.UsesConfirmationTime);
                previous = item.ObservationNumber;
            }
            var missing = point.Losses.Count(item => item.Missing);
            var unknown = point.Losses.Count(item => item.UnknownCode.HasValue);
            var gap = point.Losses.Any(item => item.Gap);
            Require(missing <= point.MissingSamples && unknown <= point.UnknownSamples && (!gap || point.HadGap) &&
                point.MissingSamples - missing + point.UnknownSamples - unknown <= point.OmittedLosses &&
                (point.HadGap || point.MissingSamples - missing + point.UnknownSamples - unknown == point.OmittedLosses) &&
                (loss == (point.Losses.Count > 0 || point.OmittedLosses > 0)));
            if (!point.LossHistoryTruncated)
                Require(point.MissingSamples == missing && point.UnknownSamples == unknown && point.HadGap == gap &&
                    point.LastUnknownCode == point.Losses.LastOrDefault(item => item.UnknownCode.HasValue)?.UnknownCode);
        }
        // RunLimits allows at least 32 entries. The two separate histories
        // share the same cap, so either truncated one fixes that cap for both.
        if (Checkpoints.Any(p => p.HistoryTruncated))
        {
            Require(history >= 32 && history >= losses);
            // All definitions consume one prefix of the observation stream.
            // A tie does not tell us which of two occurrences came first.
            var cutoff = Checkpoints.SelectMany(p => p.Reaches).Max(r => r.RunElapsed);
            foreach (var point in Checkpoints.Where(p => p.HistoryTruncated))
            {
                Require(point.LastConfirmedAt >= cutoff);
                if (!point.InitiallyReached && point.Reaches.Count == 0) Require(point.FirstConfirmedAt >= cutoff);
            }
        }
        if (Checkpoints.Any(p => p.LossHistoryTruncated)) Require(losses >= 32 && losses >= history);
        // The monitor visits definitions in order. A final interrupted capture
        // can stop partway, but every earlier capture reached all definitions.
        long processed = Math.Max(0, captures.Keys.LastOrDefault() - 1);
        for (var index = Checkpoints.Length - 1; index >= 0; index--)
        {
            var point = Checkpoints[index];
            if (point.Status == CheckpointStatus.NotEvaluated)
            {
                Require(point.MissingSamples >= processed);
                for (int i = 0; i < point.Losses.Count; i++)
                    Require(point.Losses[i].Missing && point.Losses[i].ObservationNumber == i + 1);
                processed = point.MissingSamples;
            }
            else
            {
                processed = Math.Max(processed, point.Reaches.LastOrDefault()?.ObservationNumber ?? 1);
                processed = Math.Max(processed, point.Losses.LastOrDefault()?.ObservationNumber ?? 1);
            }
        }
        TimeSpan last = default, lastCondition = default;
        long lastAction = 0;
        foreach (var (number, pair) in captures)
        {
            Require(pair.Real >= last && pair.Condition >= lastCondition);
            last = pair.Real; lastCondition = pair.Condition;
            if (actions.TryGetValue(number, out var action) && !action.Incomplete)
            {
                var ordinal = action.Number ?? 0;
                Require(ordinal >= lastAction);
                lastAction = ordinal;
            }
        }
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException("CheckpointEvidenceInvalid");
    }
}
