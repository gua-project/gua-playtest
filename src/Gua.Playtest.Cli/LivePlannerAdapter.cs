using System.Text.Json.Nodes;
using Gua.Playtest.Core;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Planners.Live;
using Gua.Playtest.Runner.Planning;

namespace Gua.Playtest.Cli;

/// <summary>Local projection and receipt owner. The external provider never
/// receives this adapter, a Gua object, a path or the original PlannerInput.</summary>
internal sealed class LivePlannerAdapter(LivePlanner planner, string[] targets, Func<BridgeObservations> createSource,
    Action verify, TimeSpan timeout, IClock clock) : IPlanner<PlannerInputDocument, PlannerReply>
{
    private sealed record Turn(string DecisionRequestId, string BasedOnObservationId, long RunMilliseconds,
        ulong? FrameSequence, long DurationMilliseconds, string Status);
    private readonly List<Turn> turns = [];
    private TimeSpan origin;

    internal void Start(TimeSpan runningOrigin) => origin = runningOrigin;
    internal object Report()
    {
        lock (turns) return new { session = planner.Summary, turns = turns.ToArray() };
    }

    internal static bool Available(JsonObject? observation, string target)
    {
        if (observation?["profile"]?.GetValue<string>() != "Player" ||
            observation["complete"]?.GetValue<bool>() != true ||
            observation["reads"] is not JsonArray items) return false;
        foreach (var read in PlayerUiExplore.PublicReads(target))
        {
            var matches = items.Where(item => JsonNode.DeepEquals(item?["read"], read)).ToArray();
            if (matches is not [JsonObject match] || match["status"]?.GetValue<string>() != "available" ||
                match["value"]?["type"]?.GetValue<string>() != "bool" ||
                match["value"]?["value"]?.GetValue<bool>() != true) return false;
        }
        return true;
    }

    internal PlayerFrame Capture(JsonObject observation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (observation["profile"]?.GetValue<string>() != "Player" || observation["sources"] is not JsonArray sources ||
            sources is not [JsonObject source] ||
            source["source"]?.GetValue<string>() != "ui") throw new InvalidDataException("PlayerViewportRequired");
        var basis = new UiSnapshotIdentity(source["sourceId"]!.GetValue<string>(), source["sessionEpoch"]!.GetValue<ulong>(),
            "Player", source["revision"]!.GetValue<ulong>(), source["frameSequence"]!.GetValue<ulong>());
        verify();
        using var connection = createSource();
        using var interrupt = token.Register(connection.Interrupt);
        var frame = connection.CapturePlayerFrame(basis, timeout, token);
        verify();
        token.ThrowIfCancellationRequested();
        return frame;
    }

    internal static LiveInput Project(PlannerInputDocument input, string[] targets) =>
        new(input.RunId, input.DecisionRequestId, input.BasedOnObservationId, input.Objective,
            targets.Where(id => Available(input.Observation, id)).ToArray(),
            input.Remaining["actions"]!.GetValue<long>(), input.Remaining["decisions"]!.GetValue<long>(),
            input.Remaining["durationMilliseconds"]!.GetValue<long>());

    public async ValueTask<PlannerReply> DecideAsync(PlannerInputDocument input, CancellationToken token)
    {
        var start = clock.Elapsed;
        ulong? frame = null;
        var status = "ViewportUnavailable";
        try
        {
            var request = Project(input, targets);
            if (request.AvailableTargets.Length == 0)
            {
                status = "NoAvailableTarget";
                return new(PlannerReplyStatus.OutputInvalid);
            }
            var capture = await Task.Run(() => Capture(input.Observation, token), token);
            frame = capture.FrameSequence;
            var reply = await planner.DecideAsync(request, capture.Png, token);
            status = reply.Status.ToString();
            return reply.Status switch
            {
                LiveStatus.Completed => new(PlannerReplyStatus.Completed, reply.Decision),
                LiveStatus.OutputInvalid => new(PlannerReplyStatus.OutputInvalid),
                LiveStatus.UsageLimit => new(PlannerReplyStatus.UsageLimit),
                _ => new(PlannerReplyStatus.ConnectionFailure)
            };
        }
        finally
        {
            lock (turns) turns.Add(new(input.DecisionRequestId, input.BasedOnObservationId,
                (long)(start - origin).TotalMilliseconds, frame, (long)(clock.Elapsed - start).TotalMilliseconds,
                token.IsCancellationRequested ? "Cancelled" : status));
        }
    }

    internal bool MayDispatch(string requestId) => planner.MayDispatch(requestId);
    internal bool BeginDispatch(string requestId, Action authorize) => planner.BeginDispatch(requestId, authorize);

    internal void Record(string requestId, GuardedUiReceipt receipt)
    {
        if (receipt.HasTerminalReply && receipt.Status != "Pending")
            planner.RecordResult(requestId, receipt.Succeeded == true ? LiveResult.Succeeded : LiveResult.Failed);
    }
}
