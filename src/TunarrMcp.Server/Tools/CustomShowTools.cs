using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <summary>Custom shows: hand-picked, ordered lists of programs, which is how movies get into a slot schedule.</summary>
[McpServerToolType]
public sealed class CustomShowTools(TunarrClient tunarr)
{
    private const int MaxPage = 500;

    [McpServerTool(Name = "get_custom_show", Title = "Get a custom show", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        The programs in a custom show, in order: title (and show, season and episode for episodes, or year for
        movies), runtime and program id. list_collections lists the custom shows.
        """)]
    public async Task<CustomShowDetail> GetCustomShow(
        [Description("Custom show name or id.")] string customShow,
        [Description("0-based position to start from.")] int offset = 0,
        [Description("Programs per page, at most 500.")] int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0)
            throw new McpException("offset can't be negative.");
        if (limit is < 1 or > MaxPage)
            throw new McpException($"limit must be between 1 and {MaxPage}.");

        var show = await FindAsync(tunarr, customShow, cancellationToken).ConfigureAwait(false);
        var items = await tunarr.GetCustomShowProgramsAsync(show.Id, cancellationToken).ConfigureAwait(false);

        return CustomShowShape.From(show, items, offset, limit);
    }

    /// <summary>A custom show by id or name; unknown ones fail with the list of real ones.</summary>
    internal static async Task<CustomShow> FindAsync(TunarrClient tunarr, string customShow, CancellationToken ct)
    {
        var shows = await tunarr.GetCustomShowsAsync(ct).ConfigureAwait(false);
        var trimmed = customShow.Trim();

        return shows.FirstOrDefault(s => string.Equals(s.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? NameMatch.Find(shows, s => s.Name, trimmed)
            ?? throw new McpException(shows.Count == 0
                ? "There are no custom shows."
                : $"No custom show '{customShow}'. Custom shows: " +
                  string.Join(", ", shows.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(s => s.Name)) + ".");
    }

    /// <summary>The channels whose slot schedules have a slot playing this custom show, by number.</summary>
    internal static async Task<IReadOnlyList<Channel>> ChannelsUsingAsync(TunarrClient tunarr, string customShowId, CancellationToken ct)
    {
        var channels = await tunarr.GetChannelsAsync(ct).ConfigureAwait(false);
        var users = new List<Channel>();
        await Parallel.ForEachAsync(channels, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (channel, token) =>
        {
            var schedule = await tunarr.GetChannelScheduleAsync(channel.Id, token).ConfigureAwait(false);
            if (schedule?.Schedule?.Slots.Any(s => string.Equals(s.CustomShowId, customShowId, StringComparison.OrdinalIgnoreCase)) == true)
            {
                lock (users)
                    users.Add(channel);
            }
        }).ConfigureAwait(false);

        return [.. users.OrderBy(c => c.Number)];
    }
}
