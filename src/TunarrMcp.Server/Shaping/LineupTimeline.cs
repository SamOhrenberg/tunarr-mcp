using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Shaping;

/// <summary>
/// Tunarr airs a lineup from the channel's start time and loops it at the end, so when any item airs follows from
/// the durations alone. Tunarr's own guide only covers the next few hours; this reaches any time.
/// </summary>
internal static class LineupTimeline
{
    /// <summary>
    /// Each lineup item with the time it starts, beginning with the one on the air at <paramref name="from"/> (or the
    /// first item, when the channel starts later) and looping without end, so the caller decides when to stop.
    /// Nothing when the lineup has no length.
    /// </summary>
    /// <param name="startMs">The channel's start time, in epoch ms.</param>
    public static IEnumerable<(int Index, DateTimeOffset StartsAt)> AiringFrom(IReadOnlyList<LineupItem> items, double startMs, DateTimeOffset from)
    {
        var total = items.Sum(i => i.Duration);
        if (items.Count == 0 || total <= 0)
            yield break;

        // Epoch ms in a double, as Tunarr keeps them: a whole number of loops never drifts.
        var at = startMs;
        var index = 0;
        var fromMs = (from - DateTimeOffset.UnixEpoch).TotalMilliseconds;
        if (fromMs > startMs)
        {
            var into = (fromMs - startMs) % total;
            at = fromMs - into;
            while (index < items.Count - 1 && into >= items[index].Duration)
            {
                into -= items[index].Duration;
                at += items[index].Duration;
                index++;
            }
        }

        while (true)
        {
            yield return (index, DateTimeOffset.UnixEpoch.AddMilliseconds(at));
            at += items[index].Duration;
            index = (index + 1) % items.Count;
        }
    }

    /// <summary>Program lengths aren't whole seconds; sub-second start times are noise to a reader.</summary>
    public static DateTimeOffset WholeSeconds(DateTimeOffset at) =>
        new(at.Ticks - (at.Ticks % TimeSpan.TicksPerSecond), at.Offset);
}
