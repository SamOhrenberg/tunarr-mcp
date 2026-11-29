using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Shaping;

/// <param name="Items">Programs in the whole custom show.</param>
/// <param name="Unschedulable">Items that can't air (no runtime, or gone from the media server); left out when 0.</param>
/// <param name="NextOffset">Pass as offset for the next page; null on the last page.</param>
public sealed record CustomShowDetail(
    string Id,
    string Name,
    int Items,
    int? Unschedulable,
    double Hours,
    int Offset,
    int? NextOffset,
    IReadOnlyList<CustomShowProgram> Programs);

/// <param name="Position">0-based place in the custom show; a slot plays them in this order unless it shuffles.</param>
/// <param name="Id">Program id, as add_to_channel and the custom show tools take it.</param>
/// <param name="Type">movie, episode, other_video, music_video or track.</param>
/// <param name="Missing">The media server no longer has the file.</param>
public sealed record CustomShowProgram(
    int Position,
    string Id,
    string Type,
    string? Title,
    string? Show,
    int? SeasonNumber,
    int? EpisodeNumber,
    int? Year,
    double Minutes,
    bool? Missing);

internal static class CustomShowShape
{
    public static CustomShowDetail From(CustomShow show, IReadOnlyList<CustomShowItem> items, int offset, int limit)
    {
        var page = items.OrderBy(i => i.Index).Skip(offset).Take(limit).Select(Program).ToArray();
        var end = offset + page.Length;

        return new CustomShowDetail(
            show.Id,
            show.Name,
            items.Count,
            show.ContentCount - show.SchedulableContentCount is > 0 and var n ? n : null,
            Math.Round(items.Sum(i => i.Duration) / TimeSpan.MillisecondsPerHour, 1),
            offset,
            end < items.Count && page.Length > 0 ? end : null,
            page);
    }

    private static CustomShowProgram Program(CustomShowItem item)
    {
        var minutes = Math.Round(item.Duration / TimeSpan.MillisecondsPerMinute, 1);
        if (item.Program?.Program is not { } p)
            return new CustomShowProgram(item.Index, item.Id, "unknown", null, null, null, null, null, minutes, null);

        var isEpisode = p.Type == "episode";
        return new CustomShowProgram(
            item.Index,
            item.Id,
            p.Type,
            p.Title,
            isEpisode ? p.Show?.Title : null,
            isEpisode ? p.Season?.Index : null,
            isEpisode ? p.EpisodeNumber : null,
            isEpisode ? null : p.Year,
            minutes,
            p.State is not null and not "ok" ? true : null);
    }
}
