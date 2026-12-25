using System.Text.Json;

namespace Gua.Playtest.Planners.Live;

public sealed record LiveUsage(decimal? Seconds, bool Final, decimal? EstimatedUsd);
public sealed record BackendUsage(int Responses, long? InputTokens, long? CachedInputTokens, long? OutputTokens, decimal? EstimatedUsd);

/// <summary>Live usage is cumulative. Each terminal Responses event is incremental.
/// A partial total is not a zero-cost session.</summary>
internal sealed class UsageMeter
{
    private decimal? seconds;
    private bool final, missing, missingCache;
    private long input, cached, output;
    private readonly HashSet<string> responses = new(StringComparer.Ordinal);

    internal void Voice(JsonElement envelope, bool closing)
    {
        if (final) return;
        if (envelope.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number &&
            s.TryGetDecimal(out var value) && value is >= 0 and <= 86400)
        {
            if (closing || !seconds.HasValue || value > seconds.Value) seconds = value;
            final = closing;
        }
    }

    internal void Backend(JsonElement response)
    {
        if (!responses.Add(response.Id("id"))) return;
        if (!response.TryGetProperty("usage", out var usage) ||
            Count(usage, "input_tokens") is not { } i || Count(usage, "output_tokens") is not { } o)
        { missing = true; return; }
        input += i;
        output += o;
        if (usage.TryGetProperty("input_tokens_details", out var details) &&
            Count(details, "cached_tokens") is { } c && c <= i) cached += c;
        else missingCache = true;
    }

    private static long? Count(JsonElement json, string field) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count >= 0 ? count : null;

    // Estimate the video surcharge for the full session, including setup.
    // The WebRTC initialization minimum is credited, not added again.
    internal LiveUsage Live => new(seconds, final, final && seconds is { } s
        ? (Math.Max(s, 15m) * .05m + s * .02m) / 60m : null);

    internal BackendUsage Responses(bool incomplete)
    {
        if (incomplete || missing || responses.Count == 0) return new(responses.Count, null, null, null, null);
        return new(responses.Count, input, missingCache ? null : cached, output,
            missingCache ? null : ((input - cached) * .75m + cached * .075m + output * 4.5m) / 1_000_000m);
    }
}
