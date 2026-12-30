using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

/// <summary>Describe the owner's outcome without changing the primary or reclassifying its exit code.</summary>
internal sealed record RunPostProcessing(bool Complete, string[] Reasons, string Persistence, string? Diagnostic)
{
    internal static RunPostProcessing Describe(RunOutcome outcome, PersistenceResult persistence, bool trialSaveFailed = false)
    {
        var reasons = outcome.PostProcessing.Select(issue => issue.Reason.ToString()).ToList();
        if (!persistence.Saved || persistence.ArtifactFailed || trialSaveFailed ||
            persistence.PostProcessingIncomplete && outcome.PostProcessingComplete)
            reasons.Add(nameof(PostProcessingReason.ArtifactFailed));
        var complete = outcome.PostProcessingComplete && persistence.Saved && !persistence.PostProcessingIncomplete && !trialSaveFailed;
        var distinct = reasons.Distinct(StringComparer.Ordinal).ToArray();
        var diagnostic = complete ? null : "PostProcessingIncomplete: " + string.Join(", ", distinct)
            + (persistence.Saved ? "" : $" (persistence: {persistence.Failure})") + (trialSaveFailed ? " (trial: SaveFailed)" : "");
        return new(complete, distinct, persistence.Failure.ToString(), diagnostic);
    }
}

internal static class CommandOutput
{
    // Local CLI projection only. No labels, raw Values, scoring expressions or Planner settings.
    internal static IEnumerable<object> Checkpoints(RunOutcome outcome, PersistenceRedactor redactor)
        => outcome.Checkpoints.Select(point => Checkpoint(CheckpointArchive.Redact(point, redactor)));

    internal static object Checkpoint(CheckpointResult point)
    {
        static object? Reach(CheckpointReach? item)
        {
            if (item is null) return null;
            return new
            {
                runMilliseconds = item.RunElapsed.TotalMilliseconds,
                conditionMilliseconds = item.ConditionElapsed.TotalMilliseconds,
                item.UsesConfirmationTime, item.ObservationNumber, item.PreviousActionNumber, item.ActionReferenceIncomplete,
                item.TraceObservationIds, item.TraceReferencesIncomplete
            };
        }
        return new
        {
            id = point.Id.Length == 0 ? null : point.Id,
            status = point.Status.ToString(), point.InitiallyReached, initial = Reach(point.Initial),
            firstConfirmedMilliseconds = point.FirstConfirmedAt?.TotalMilliseconds,
            lastConfirmedMilliseconds = point.LastConfirmedAt?.TotalMilliseconds,
            point.ReachCount, reaches = point.Reaches.Select(Reach), point.HistoryTruncated, point.OmittedReaches,
            point.MissingSamples, point.UnknownSamples, lastUnknownCode = point.LastUnknownCode?.ToString(), point.HadGap,
            point.LossHistoryTruncated, point.OmittedLosses,
            losses = point.Losses.Select(loss => new
            {
                runMilliseconds = loss.RunElapsed.TotalMilliseconds, conditionMilliseconds = loss.ConditionElapsed.TotalMilliseconds,
                loss.UsesConfirmationTime, loss.ObservationNumber, loss.Missing, loss.Gap, unknownCode = loss.UnknownCode?.ToString()
            })
        };
    }

    internal static string Serialize(string status, string code, object? details = null)
        => JsonSerializer.Serialize(new { status, code, details }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    internal static string PolicyFailureDocument(PersistenceRedactor redactor)
    {
        var result = Serialize(redactor.Redact("Invalid"), redactor.Redact("PlanSecretCollision"));
        if (redactor.Redact(result) == result) return result;
        // If a credential collides with protocol field names, use a content-free document.
        // Never disclose a known value when no safe candidate can be represented.
        return redactor.CreateContentFreeJsonDocument();
    }
    internal static async Task<int> WriteKnownFailureAsync(TextWriter output, TextWriter diagnostics, bool json,
        string status, string code, int exit, IReadOnlyList<string> secrets)
    {
        // Policy construction itself may fail (including its size ceiling). Checking the
        // finite diagnostic document directly still protects every already-resolved value.
        bool Allowed(string value) => secrets.All(secret => !value.Contains(secret, StringComparison.Ordinal));
        var document = Serialize(status, code);
        if (!Allowed(document))
        {
            document = PersistenceRedactor.CreateContentFreeDiagnosticDocument(secrets);
        }
        var text = $"{status}: {code}";
        if (exit != 0 && Allowed(code)) await diagnostics.WriteAsync(code);
        await output.WriteAsync(json ? document : Allowed(text) ? text : string.Empty);
        return exit;
    }
    internal static async Task<int> WriteAsync(TextWriter output, TextWriter diagnostics, bool json,
        string status, string code, int exit, object? details = null, PersistenceRedactor? redactor = null,
        LocalPlaytestDiagnostic? localPlaytest = null, RunPostProcessing? postProcessing = null)
    {
        if (code == "TimeControlPortConflict")
        {
            localPlaytest = new("port-conflict");
            details = new { localPlaytest };
        }
        var diagnostic = postProcessing?.Diagnostic is { } warning ? $"{code} ({warning})" : code;
        if (exit != 0 && (redactor is null || redactor.Redact(diagnostic + diagnostics.NewLine) == diagnostic + diagnostics.NewLine))
            await diagnostics.WriteLineAsync(diagnostic);
        if (exit != 0 && localPlaytest is not null)
        {
            var hint = $"{localPlaytest.Code}  {localPlaytest.Hint}";
            if (redactor is null || redactor.Redact(hint + diagnostics.NewLine) == hint + diagnostics.NewLine)
                await diagnostics.WriteLineAsync(hint);
        }
        var text = json ? Serialize(status, code, details) : $"{status}: {code}";
        if (!json && postProcessing?.Diagnostic is { } issue) text += output.NewLine + issue;
        if (redactor is { HasSecrets: true })
        {
            // A bridge can echo a supply in a diagnostic field. Check JSON
            // both before and after decoding escapes, including property names.
            if (json && !SafeJson(text, redactor)) text = Serialize(status, code);
            if (redactor.Redact(text + output.NewLine) != text + output.NewLine)
            {
                if (json) await output.WriteAsync(redactor.CreateContentFreeJsonDocument());
                return exit;
            }
        }
        await output.WriteLineAsync(text);
        return exit;
    }

    internal static bool SafeJson(string text, PersistenceRedactor redactor)
    {
        if (redactor.Redact(text) != text) return false;
        if (!text.Contains('\\')) return true;
        using var document = JsonDocument.Parse(text);
        return Safe(document.RootElement);

        bool Safe(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Object => value.EnumerateObject().All(p => redactor.Redact(p.Name) == p.Name && Safe(p.Value)),
            JsonValueKind.Array => value.EnumerateArray().All(Safe),
            JsonValueKind.String => redactor.Redact(value.GetString()!) == value.GetString(),
            _ => true
        };
    }
}
