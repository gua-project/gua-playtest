using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Gua.Playtest.Core;
using Gua.Runtime;
using Gua.Testing.Recording;

namespace Gua.Playtest.GuaIntegration;

/// <summary>Trusted ordered Gua hosts only. The Planner never supplies a host, clock authority,
/// a secret resolver or a cleanup callback. Use CheckClock and CheckInputBoundary alongside
/// the host's independent per-input permission, type, context and target checks.</summary>
public sealed class GuaTimedExplore(IGuaTimedSegmentHost host, GuaReplayTimingPolicy policy)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, AllowDuplicateProperties = false
    };

    public GuaTimedSegmentResult? LastResult { get; private set; }
    public bool InputsNeutral => host.IsNeutral;

    public bool CheckClock(JsonObject proposal)
    {
        if (proposal["segment"] is not JsonObject segment) return false;
        var clock = (GuaSegmentClock)(segment["clock"]?.GetValue<int>() ?? 0);
        return clock == policy.Clock && host.OrderedApplication &&
            (clock == GuaSegmentClock.Realtime || !string.IsNullOrWhiteSpace(host.SimulationScope)) &&
            (!policy.RequireApplicationTimes || segment["requireApplicationTimes"]?.GetValue<bool>() == true) &&
            (!policy.RequireSameTickApplication || segment["requireSameTickApplication"]?.GetValue<bool>() == true) &&
            (segment["requireApplicationTimes"]?.GetValue<bool>() != true || host.ApplicationTimes) &&
            (segment["requireSameTickApplication"]?.GetValue<bool>() != true || host.ApplicationTimes && host.SameTickApplication);
    }

    public bool CheckInputBoundary(JsonObject proposal) => TryPrepare(proposal, out _);

    private bool TryPrepare(JsonObject proposal, out GuaTimedSegment? prepared)
    {
        prepared = null;
        if (proposal["kind"]?.GetValue<string>() != "execute" || proposal["mode"]?.GetValue<string>() != "timed" ||
            proposal["segment"] is not JsonObject payload) return false;
        try
        {
            var segment = payload.Deserialize<GuaTimedSegment>(Options);
            if (segment is null || segment.Clock != policy.Clock || segment.TimingProvenance != "planned" ||
                segment.DurationMilliseconds > policy.MaxSegmentMilliseconds || segment.MaxLatenessMilliseconds > policy.MaxLatenessMilliseconds ||
                segment.CleanupTimeoutMilliseconds > policy.CleanupMilliseconds ||
                segment.Inputs.Any(i => i is null || i.Sensitive || i.SecretKey is not null ||
                    i.Kind == GuaGameInputKind.Cleanup || i.Operation == GuaGameInputOperation.Reset)) return false;
            // Gua owns target, value, lease, hold pairing, offsets and finite execution/cleanup validation.
            GuaTimedSegmentFile.Validate(segment);
            if (host is GuaGameTime.StepHost step && !step.Supports(segment)) return false;
            prepared = segment with { Inputs = Array.AsReadOnly(segment.Inputs.ToArray()) };
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or JsonException or
            InvalidOperationException or FormatException or OverflowException) { return false; }
    }

    /// <summary>Pass this callback to TimedExploreWork. Each actual enqueue still goes through
    /// the Runner's current adoption checks and the SDK's final schedule guard.</summary>
    public ValueTask<ReplayReceipt> PlayAsync(JsonObject proposal, IReplayCalls calls, CancellationToken token)
    {
        if (!TryPrepare(proposal, out var segment) || segment is null) throw new InvalidDataException("UnapprovedTimedInput");
        var actual = policy with
        {
            MaxLatenessMilliseconds = segment.MaxLatenessMilliseconds, RequireApplicationTimes = segment.RequireApplicationTimes,
            RequireSameTickApplication = segment.RequireSameTickApplication
        };
        return GuaTimedReplay.PlaySegmentAsync(host, calls, segment.Inputs.Count, () => segment,
            () => CheckClock(proposal) ? ReplayCheck.Approved : ReplayCheck.Unsupported,
            actual, null, result => LastResult = result, token);
    }
}
