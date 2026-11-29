using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Shaping;

/// <param name="Items">Programs in the whole filler list.</param>
/// <param name="UsedBy">
/// Channels that play this filler list: as channel filler (in the channel's flex time) and/or in its slot schedule.
/// </param>
/// <param name="NextOffset">Pass as offset for the next page; null on the last page.</param>
/// <param name="Programs">By show and title: filler is picked at random, so a filler list has no order.</param>
public sealed record FillerListDetail(
    string Id,
    string Name,
    int Items,
    double Minutes,
    IReadOnlyList<string> UsedBy,
    int Offset,
    int? NextOffset,
    IReadOnlyList<FillerListProgram> Programs);

/// <param name="Id">Program id, as update_filler_list takes it.</param>
/// <param name="Type">other_video (most bumpers and commercials), music_video, episode, movie or track.</param>
/// <param name="Missing">The media server no longer has the file.</param>
public sealed record FillerListProgram(
    string Id,
    string Type,
    string Title,
    string? Show,
    int? SeasonNumber,
    int? EpisodeNumber,
    double Seconds,
    bool? Missing);

internal static class FillerListShape
{
    public static FillerListDetail From(FillerList list, IReadOnlyList<ProgramRecord> programs, IReadOnlyList<string> usedBy,
        int offset, int limit)
    {
        var page = programs
            .Select(p => p.Details)
            .OrderBy(p => p.Type == "episode" ? p.Show?.Title : null, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .Skip(offset)
            .Take(limit)
            .Select(Program)
            .ToArray();
        var end = offset + page.Length;

        return new FillerListDetail(
            list.Id,
            list.Name,
            programs.Count,
            Math.Round(programs.Sum(p => p.Details.Duration ?? 0) / TimeSpan.MillisecondsPerMinute, 1),
            usedBy,
            offset,
            end < programs.Count && page.Length > 0 ? end : null,
            page);
    }

    private static FillerListProgram Program(ProgramDetails p)
    {
        var isEpisode = p.Type == "episode";
        return new FillerListProgram(
            p.Uuid,
            p.Type,
            p.Title,
            isEpisode ? p.Show?.Title : null,
            isEpisode ? p.Season?.Index : null,
            isEpisode ? p.EpisodeNumber : null,
            Math.Round((p.Duration ?? 0) / TimeSpan.MillisecondsPerSecond),
            p.State is not null and not "ok" ? true : null);
    }
}
