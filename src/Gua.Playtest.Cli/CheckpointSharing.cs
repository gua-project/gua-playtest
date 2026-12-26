using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

/// <summary>Explicit offline allowlist for QA PlaytestProgressV1. This path does not
/// send, amend a Run or include free text, conditions, media or observation data.</summary>
internal static class CheckpointSharing
{
    internal static async Task<int> ExportAsync(string directory, string[] roots, string[] ids, string approval,
        TextWriter output, TextWriter diagnostics, CancellationToken token)
    {
        var review = await DashboardIndex.ReadStoredReviewAsync(directory, roots, false, token, readVideo: false);
        if (review.DirectoryPath is { } saved && QaRunReport.HasMetadata(saved))
            QaRunReport.Verify(saved, review.Run.RunId, null, token, review.MaxFileBytes, review.RemainingBytes, review.Run.Result);
        var progress = Prepare(review, ids, approval);
        token.ThrowIfCancellationRequested();
        return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "PlaytestProgressPrepared",
            0, new { playtestProgress = progress });
    }

    internal static object Prepare(RunReview review, string[] ids, string approval)
    {
        var requested = ids.ToHashSet(StringComparer.Ordinal);
        if (ids.Length is < 1 or > 100 || requested.Count != ids.Length || !ids.All(CheckpointLabel.ValidId))
            throw Rejected();
        var run = review.Run;
        if (run.RunId != approval || run.Result is null || review.CheckpointState != "Saved") throw Rejected();
        var scenes = review.Video.Scenes?.ToDictionary(scene => (scene.CheckpointId, scene.Occurrence));
        var checkpoints = new List<object>();
        for (int i = 0; i < review.Checkpoints.Length; i++)
        {
            var point = review.Checkpoints[i].Evidence;
            if (requested.Remove(point.Id)) checkpoints.Add(Share(point, i + 1, scenes));
        }
        if (requested.Count != 0) throw Rejected();
        var progress = new
        {
            schemaVersion = 1, run.RunId, run.ScenarioId, run.DefinitionVersion, run.ScenarioSha256,
            approvedForSharing = true, reviewedForSecrets = true, checkpoints
        };
        if (JsonSerializer.SerializeToUtf8Bytes(progress, JsonSerializerOptions.Web).Length > 128 * 1024)
            throw Rejected();
        return progress;
    }

    private static object Share(CheckpointResult point, int order, Dictionary<(string, int), ReviewScene>? scenes)
    {
        // QA counts the initial occurrence and requires strictly increasing integer
        // microseconds. Do not imply that a confirmation time is a capture time or
        // invent an ordering for ties. An unrepresentable history is count-only.
        var status = point.Status switch
        {
            CheckpointStatus.InitiallyReached => "initial",
            CheckpointStatus.Reached => "achieved",
            CheckpointStatus.NotReached => "missed",
            CheckpointStatus.NotEvaluated => "not_evaluated",
            CheckpointStatus.Indeterminate => "indeterminate",
            _ => throw Rejected()
        };
        bool? initiallySatisfied = point.Status is CheckpointStatus.NotEvaluated or CheckpointStatus.Indeterminate
            ? null : point.InitiallyReached;
        long count = checked(point.ReachCount + (point.InitiallyReached ? 1 : 0));
        if (count > 1_000_000) throw Rejected();
        var history = new List<CheckpointReach>();
        if (point.Initial is { } initial) history.Add(initial);
        history.AddRange(point.Reaches);
        long? first = point.FirstConfirmedAt?.Ticks / TimeSpan.TicksPerMicrosecond;
        long? last = point.LastConfirmedAt?.Ticks / TimeSpan.TicksPerMicrosecond;
        var reaches = new List<object>();
        bool complete = !point.HistoryTruncated;
        long previous = -1;
        foreach (var item in history)
        {
            var us = item.RunElapsed.Ticks / TimeSpan.TicksPerMicrosecond;
            if (item.UsesConfirmationTime || us <= previous || item.RunElapsed > TimeSpan.FromDays(1))
            {
                complete = false;
                break;
            }
            previous = us;
            if (reaches.Count < 128)
            {
                var occurrence = reaches.Count + (point.Initial is null ? 1 : 0);
                var key = scenes?.GetValueOrDefault((point.Id, occurrence))?.SyncKey;
                if (key is null) reaches.Add(new { runUs = us });
                else reaches.Add(new { runUs = us, syncKey = key });
            }
        }
        if (!complete)
        {
            first = last = null;
            reaches.Clear();
        }
        var shared = new Dictionary<string, object?>
        {
            ["id"] = point.Id, ["order"] = order, ["status"] = status, ["initiallySatisfied"] = initiallySatisfied,
            ["firstRunUs"] = first, ["lastRunUs"] = last, ["reachCount"] = count, ["reaches"] = reaches
        };
        if (reaches.Count < count) shared["historyOmitted"] = true;
        return shared;
    }

    private static InvalidDataException Rejected() => new("CheckpointSharingRejected");
}
