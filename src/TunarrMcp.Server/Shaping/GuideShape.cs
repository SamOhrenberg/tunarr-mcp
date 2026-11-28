using System.Globalization;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Shaping;

/// <param name="Now">The time now. Every time here is in the server's local time zone.</param>
/// <param name="Search">Only airings whose title or show contains this are listed.</param>
public sealed record GuideView(
    DateTimeOffset Now,
    DateTimeOffset From,
    DateTimeOffset To,
    string? Search,
    IReadOnlyList<ChannelGuide> Channels,
    string? Note);

/// <param name="Airings">In order. The first one may have started before From: it's what's on at From.</param>
public sealed record ChannelGuide(int Channel, string Name, IReadOnlyList<GuideItem> Airings, string? Note);

/// <param name="Type">movie, episode, other_video, music_video, track, flex (offline screen or filler) or redirect (plays another channel).</param>
/// <param name="Minutes">The program's own length; a short gap after it isn't counted.</param>
public sealed record GuideItem(
    DateTimeOffset StartsAt,
    string Type,
    string? Title,
    string? Show,
    int? SeasonNumber,
    int? EpisodeNumber,
    double Minutes);

internal static class GuideShape
{
    /// <summary>Tunarr's guide doesn't list the short flex gaps between programs either.</summary>
    internal static readonly TimeSpan ShortestListedFlex = TimeSpan.FromMinutes(30);

    public static ChannelGuide For(Channel channel, ChannelLineup lineup, DateTimeOffset from, DateTimeOffset to, string? search,
        int maxAirings, TimeProvider clock)
    {
        var airings = new List<GuideItem>();
        var notes = new List<string>();
        DateTimeOffset? loopsAt = null;
        var first = true;

        foreach (var (index, at) in LineupTimeline.AiringFrom(lineup.Lineup, channel.StartTime, from))
        {
            if (at >= to)
                break;
            if (index == 0 && !first)
                loopsAt ??= at;
            first = false;

            var item = lineup.Lineup[index];
            if (item.Type == "flex" && item.Duration < ShortestListedFlex.TotalMilliseconds)
                continue;

            var view = LineupShape.Item(item, index, 0, lineup.Programs);
            if (search is not null && !Matches(view.Title, search) && !Matches(view.Show, search))
                continue;

            var startsAt = LineupTimeline.WholeSeconds(at).ToLocal(clock);
            if (airings.Count == maxAirings)
            {
                notes.Add($"Stopped after {maxAirings} airings; ask again from {Format(startsAt)} for more.");
                break;
            }

            airings.Add(new GuideItem(startsAt, view.Type, view.Title, view.Show, view.SeasonNumber, view.EpisodeNumber, view.Minutes));
        }

        if (lineup.Lineup.Count == 0)
            notes.Add("Nothing is programmed on this channel.");
        else if (airings.Count == 0)
            notes.Add(search is null ? "Only short flex gaps in this window." : $"Nothing matching '{search}' airs in this window.");

        if (loopsAt is { } loop)
        {
            notes.Add($"The lineup runs out at {Format(LineupTimeline.WholeSeconds(loop).ToLocal(clock))} and plays again " +
                "from the top; a slot-scheduled channel may get a newly generated lineup instead, so times after that can change.");
        }

        if (channel.OnDemand?.Enabled == true)
            notes.Add("On demand: the channel pauses while no one is watching, so these times move.");

        return new ChannelGuide(channel.Number, channel.Name, airings, notes.Count == 0 ? null : string.Join(" ", notes));
    }

    private static bool Matches(string? text, string search) =>
        text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true;

    private static string Format(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture);
}
