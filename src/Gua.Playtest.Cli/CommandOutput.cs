using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

internal static class CommandOutput
{
    // Local CLI projection only. No labels, raw Values, scoring expressions or Planner settings.
    internal static IEnumerable<object> Checkpoints(RunOutcome outcome, PersistenceRedactor redactor)
    {
        object? Reach(CheckpointReach? item)
        {
            if (item is null) return null;
            var ids = redactor.IsSensitiveField("traceObservationIds") ? [] :
                item.TraceObservationIds.Where(id => redactor.Redact(id) == id).ToArray();
            return new
            {
                runMilliseconds = item.RunElapsed.TotalMilliseconds,
                conditionMilliseconds = item.ConditionElapsed.TotalMilliseconds,
                item.UsesConfirmationTime, item.ObservationNumber, item.PreviousActionNumber, item.ActionReferenceIncomplete,
                traceObservationIds = ids, traceReferencesIncomplete = item.TraceReferencesIncomplete || ids.Length != item.TraceObservationIds.Count
            };
        }
        return outcome.Checkpoints.Select(point => new
        {
            id = !redactor.IsSensitiveField("id") && redactor.Redact(point.Id) == point.Id ? point.Id : null,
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
        });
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
        string status, string code, int exit, object? details = null, PersistenceRedactor? redactor = null)
    {
        if (exit != 0 && (redactor is null || redactor.Redact(code + diagnostics.NewLine) == code + diagnostics.NewLine))
            await diagnostics.WriteLineAsync(code);
        var text = json ? Serialize(status, code, details) : $"{status}: {code}";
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
