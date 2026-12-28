using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gua.Playtest.Runner.Artifacts;
using Gua.Playtest.Runner.Dashboard;
using Gua.Playtest.Runner.Execution;

namespace Gua.Playtest.Cli;

/// <summary>One local presentation for the loopback UI, the CLI and a standalone
/// report. Only these explicit fields may leave the saved Run reader.</summary>
internal static class LocalReport
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Converters = { new JsonStringEnumConverter() } };

    internal static async Task<int> IntervalAsync(string directory, string[] roots, string range,
        TextWriter output, TextWriter diagnostics, CancellationToken token)
    {
        var review = await DashboardIndex.ReadStoredReviewAsync(directory, roots, false, token);
        var video = review.Video;
        var interval = VideoInterval.Select(video, range);
        token.ThrowIfCancellationRequested();
        return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "VideoIntervalRead", 0,
            new { review.Run.RunId, video.State, video.Reason, media = Media(video), interval });
    }

    private static object? Media(VideoReview video) => video.Timeline is not { } time ? null : new
    {
        video.ManifestSha256, time.Identity, time.Video, time.Width, time.Height, time.TimeBaseNumerator, time.TimeBaseDenominator,
        time.HasAudio, video.Binding?.DurationUs, video.Binding?.StoppedRunUs, frames = time.Frames.Length,
        firstRunUs = time.Frames[0].RunUs, lastRunUs = time.Frames[^1].RunUs,
        trailingGapUs = video.ManifestSha256 is null ? 0 : video.Binding?.TrailingGapUs ??
            PlayerVideoRecorder.TrailingGapUs(time.Frames[^1].RunUs, video.Binding?.StoppedRunUs),
        gapCount = time.Frames.Count(frame => frame.GapBefore), unmappedFrames = time.Frames.Count(frame => frame.RunUs is null)
    };

    internal static object Project(RunReview detail, bool dashboard, QaReportStatus qaReport)
    {
        var video = detail.Video;
        var run = detail.Run;
        return new
        {
            qaReport,
            storage = new
            {
                artifactRoot = dashboard && detail.RootNumber > 0 ? (int?)detail.RootNumber : null,
                directory = detail.DirectoryPath is null ? null : run.RunId + "/",
                movie = video.Binding?.Format is { } format ? "video/movie." + format : null
            },
            run = new
            {
                run.RunId, run.ScenarioId, run.DefinitionVersion, run.ScenarioSha256, run.BuildId,
                run.EnvironmentSha256, run.Review, run.StartedAt, run.State,
                result = JsonSerializer.SerializeToElement(run.Result, Json),
                details = run.Details.Select(d => new { d.Kind, d.State, report = dashboard ? d.Report : null })
            },
            detail.GoalVerified, detail.GoalUnreadable, detail.CheckpointState, detail.TimeControl,
            checkpoints = detail.Checkpoints.Select((point, i) => new
            {
                order = i + 1, point.Label.Name, point.Label.Description,
                evidence = CommandOutput.Checkpoint(point.Evidence)
            }),
            video = new
            {
                sharing = qaReport.CanPreviewVideo ? "NotApproved" : "Unavailable", transfer = "NotSent",
                video.State, video.Mime, video.Sha256, video.Scenes, video.Actions, video.States, video.Reason,
                media = Media(video),
                interval = video.ManifestSha256 is null ? null : VideoInterval.Select(video, "all"),
                url = dashboard && video.Mime is not null ? $"/video/{run.Key}/{video.Sha256}" : null
            }
        };
    }

    internal static async Task<int> ExecuteAsync(string directory, string[] roots, string? destination,
        TextWriter output, TextWriter diagnostics, bool json, CancellationToken token)
    {
        var review = await DashboardIndex.ReadStoredReviewAsync(directory, roots, destination is not null, token);
        var qaReport = QaReportStatus.Read(review, token);
        var data = Project(review, dashboard: false, qaReport);
        if (destination is not null) await ExportAsync(directory, roots, destination, review.Video, data, token);
        token.ThrowIfCancellationRequested();
        if (json) return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "SavedRunRead", 0, data);
        var run = review.Run;
        await output.WriteLineAsync($"{run.Review?.ScenarioName ?? run.ScenarioId ?? "シナリオ不明"}  {run.RunId}");
        var verified = review.GoalUnreadable ? "確認記録の照合失敗" :
            review.GoalVerified switch { true => "成立を確認", false => "成立未確認", null => "確認記録なし" };
        await output.WriteLineAsync($"{run.Review?.GoalName ?? "Goal"}［{verified}］");
        if (run.Review?.GoalDescription is { } description) await output.WriteLineAsync(description);
        if (run.Result is { } result)
        {
            if (run.State == "RunUnreadable") await output.WriteLineAsync($"Run 情報  {run.State}");
            await output.WriteLineAsync($"Run  {result.Status}  {result.Reason}");
            if (!result.PostProcessing.Complete)
                await output.WriteLineAsync($"必須後処理が未完了です。{string.Join(", ", result.PostProcessing.Reasons)}");
        }
        else await output.WriteLineAsync($"Run  {run.State}");
        await output.WriteLineAsync($"達成一覧  {review.CheckpointState}    映像  {review.Video.State}");
        if (review.DirectoryPath is not null) await output.WriteLineAsync($"保存先  {run.RunId}/");
        await output.WriteLineAsync($"QA レポート  {qaReport.State}    共有  {qaReport.Sharing}    サマリー転送  {qaReport.Transfer}");
        if (qaReport.RunUrl is not null) await output.WriteLineAsync($"Cloud  {qaReport.RunUrl}");
        if (review.Video.Binding?.Format is { } format)
        {
            await output.WriteLineAsync($"録画  video/movie.{format}    " +
                (qaReport.CanPreviewVideo ? "共有は別途承認が必要です。" : "QA 共有対象外です。") + "  Playtest からの録画転送  NotSent");
            if (qaReport.Sharing == "SummaryOnly")
                await output.WriteLineAsync("サマリーのみで登録した Run には後から録画を追加できません。");
        }
        if (review.Video.Timeline is { } media)
        {
            await output.WriteLineAsync($"  {media.Width}×{media.Height}  {media.Frames.Length} フレーム  " +
                $"PTS 単位 {media.TimeBaseNumerator}/{media.TimeBaseDenominator} 秒  " +
                (media.HasAudio switch { true => "音声あり", false => "音声なし", null => "音声不明" }));
            if (review.Video.Reason is { } reason) await output.WriteLineAsync($"  欠損  {reason}");
        }
        var scenes = review.Video.Scenes?.ToDictionary(s => (s.CheckpointId, s.Occurrence));
        for (int i = 0; i < review.Checkpoints.Length; i++)
        {
            var point = review.Checkpoints[i];
            var status = point.Evidence.Status switch
            {
                CheckpointStatus.InitiallyReached => "開始時点で達成済み", CheckpointStatus.Reached => "達成済み",
                CheckpointStatus.NotReached => "未達成", CheckpointStatus.NotEvaluated => "未評価", _ => "判定不能"
            };
            await output.WriteLineAsync($"{i + 1}. {point.Label.Name}［{status}］  実行中 {point.Evidence.ReachCount} 回");
            if (point.Label.Description is not null) await output.WriteLineAsync(point.Label.Description);
            if (point.Evidence.FirstConfirmedAt is { } first)
                await output.WriteLineAsync($"  初回 {first.TotalMilliseconds:0.####} ms  最終 {point.Evidence.LastConfirmedAt?.TotalMilliseconds:0.####} ms");
            if (point.Evidence.Initial is { } initial) await Arrival(initial, 0);
            for (int j = 0; j < point.Evidence.Reaches.Count; j++) await Arrival(point.Evidence.Reaches[j], j + 1);
            Task Arrival(CheckpointReach reach, int number)
            {
                var action = reach.PreviousActionNumber is { } n ? $"#{n}" : reach.ActionReferenceIncomplete ? "参照不明" : "なし";
                var refs = string.Join(", ", reach.TraceObservationIds);
                var video = scenes?.GetValueOrDefault((point.Label.Id, number));
                return output.WriteLineAsync($"  {(number == 0 ? "初期成立" : $"{number} 回目")}  観測 #{reach.ObservationNumber}  " +
                    $"{reach.RunElapsed.TotalMilliseconds:0.####} ms{(reach.UsesConfirmationTime ? "（確認時刻）" : "")}  " +
                    $"Action {action}  Game State {refs}{(reach.TraceReferencesIncomplete ? "（参照欠損）" : "")}" +
                    (video is null ? "" : $"  映像 {video.MediaUs / 1000.0:0.###} ms  フレーム {video.Frame}"));
            }
            if (point.Evidence.HistoryTruncated || point.Evidence.LossHistoryTruncated)
                await output.WriteLineAsync($"  履歴の省略  到達 {point.Evidence.OmittedReaches} 件  欠測など {point.Evidence.OmittedLosses} 件");
        }
        return 0;
    }

    private static async Task ExportAsync(string directory, string[] roots, string destination,
        VideoReview video, object data, CancellationToken token)
    {
        const string refused = "ReportWriteRejected";
        var full = ArtifactPathAuthority.LocalPath(destination, refused);
        var parent = ArtifactPathAuthority.AuthorizeDirectory(Path.GetDirectoryName(full)!, roots, refused);
        if (ArtifactPathAuthority.ContainsDirectory(directory, parent)) throw new InvalidDataException("ReportOutputInsideSource");
        if (!full.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException(refused);
        full = Path.Combine(parent, Path.GetFileName(full));
        if (File.Exists(full) || Directory.Exists(full)) throw new InvalidDataException("ReportOutputExists");
        // No executable interpolation. The default JSON encoder escapes '<', '>' and
        // '&' in the inert data block. The only executable script is the pinned asset.
        string Asset(string name)
        {
            using var stream = typeof(LocalReport).Assembly.GetManifestResourceStream("Gua.Playtest.Cli.DashboardAssets." + name)
                ?? throw new InvalidDataException(refused);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().ReplaceLineEndings("\n");
        }
        var script = Asset("review.js");
        var hash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(script)));
        var header = $"""
            <!doctype html><html lang="ja"><head><meta charset="utf-8">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'sha256-{hash}'; style-src 'unsafe-inline'; media-src data:; base-uri 'none'; form-action 'none'">
            <title>Run レポート · Gua Playtest</title><style>{Asset("dashboard.css")}</style></head>
            <body class="standalone"><header class="top"><div class="wrap"><strong>Gua Playtest</strong><span>ローカルレポート</span></div></header>
            <main class="wrap" id="run"></main><script type="application/json" id="saved">
            """;
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { detail = data, media = video.Content }, Json);
        var footer = $"</script><script>{script}</script></body></html>";
        if (Encoding.UTF8.GetByteCount(header) + payload.Length + Encoding.UTF8.GetByteCount(footer) > 48 * 1024 * 1024)
            throw new InvalidDataException("ReportSizeExceeded");
        var pending = Path.Combine(parent, ".report-" + Guid.NewGuid().ToString("N"));
        var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (file)
            {
                await file.WriteAsync(Encoding.UTF8.GetBytes(header), token);
                await file.WriteAsync(payload, token);
                await file.WriteAsync(Encoding.UTF8.GetBytes(footer), token);
                await file.FlushAsync(token);
            }
            token.ThrowIfCancellationRequested();
            File.Move(pending, full, overwrite: false);
        }
        finally { if (File.Exists(pending)) File.Delete(pending); }
    }
}
