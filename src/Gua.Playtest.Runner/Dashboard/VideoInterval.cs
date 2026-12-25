using System.Globalization;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Runner.Dashboard;

internal sealed record ReviewFrame(int Number, long Pts, long MediaUs, long? RunUs, bool GapBefore);
internal sealed record FrameReference<T>(int? Frame, long? OffsetUs, T Entry);

/// <summary>Inclusive presentation-order selection. The Run clock is measured
/// independently, never reconstructed from nominal frame rate or engine ticks.</summary>
internal sealed record VideoInterval(ReviewFrame[] Frames, FrameReference<ReviewAction>[] Actions,
    FrameReference<ReviewState>[] States, ReviewScene[] Checkpoints)
{
    internal static VideoInterval Select(VideoReview video, string range)
    {
        var timeline = video.Timeline ?? throw new InvalidDataException("VideoUnavailable");
        int start = 0, end = timeline.Frames.Length - 1;
        bool all = range == "all";
        if (!all && (range.Split("..", StringSplitOptions.None) is not [var a, var b] ||
            !int.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out start) ||
            !int.TryParse(b, NumberStyles.None, CultureInfo.InvariantCulture, out end) ||
            start > end || start < 0 || end >= timeline.Frames.Length))
            throw new InvalidDataException("VideoRangeInvalid");

        var measured = timeline.Frames.Where(f => f.RunUs.HasValue).ToArray();
        var times = measured.Select(f => f.RunUs!.Value).ToArray();
        var frames = timeline.Frames[start..(end + 1)].Select(f =>
            new ReviewFrame(f.Number, f.Pts, timeline.MediaUs(f.Number), f.RunUs, f.GapBefore)).ToArray();
        var lower = frames.FirstOrDefault(f => f.RunUs.HasValue)?.RunUs;
        var upper = frames.LastOrDefault(f => f.RunUs.HasValue)?.RunUs;

        FrameReference<T>[] SelectEntries<T>(T[] entries, Func<T, long> at)
        {
            var result = new List<FrameReference<T>>();
            foreach (var item in entries)
            {
                var time = at(item);
                var pos = Array.BinarySearch(times, time);
                if (pos < 0)
                {
                    pos = ~pos - 1;
                    if (pos < 0 || pos + 1 >= times.Length || measured[pos + 1].GapBefore ||
                        measured[pos + 1].Number != measured[pos].Number + 1) pos = -1;
                }
                if (pos >= 0)
                {
                    var number = measured[pos].Number;
                    if (number >= start && number <= end) result.Add(new(number, time - times[pos], item));
                }
                else if (all || time >= lower && time <= upper)
                    result.Add(new(null, null, item)); // The event exists, the frame association does not.
            }
            return result.ToArray();
        }
        return new(frames, SelectEntries(video.AllActions, a => a.RunUs), SelectEntries(video.AllStates, s => s.RunUs),
            (video.Scenes ?? []).Where(s => s.Frame >= start && s.Frame <= end).ToArray());
    }
}
