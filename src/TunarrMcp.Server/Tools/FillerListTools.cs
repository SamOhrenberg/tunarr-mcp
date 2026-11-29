using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <summary>Filler lists: bumpers, promos and commercials that schedules play between programs or in gaps.</summary>
[McpServerToolType]
public sealed class FillerListTools(TunarrClient tunarr)
{
    private const int MaxPage = 500;

    [McpServerTool(Name = "get_filler_list", Title = "Get a filler list", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        The programs in a filler list (title, runtime in seconds and program id) and the channels whose schedules play
        it. list_collections lists the filler lists.
        """)]
    public async Task<FillerListDetail> GetFillerList(
        [Description("Filler list name or id.")] string fillerList,
        [Description("0-based position to start from.")] int offset = 0,
        [Description("Programs per page, at most 500.")] int limit = 200,
        CancellationToken cancellationToken = default)
    {
        if (offset < 0)
            throw new McpException("offset can't be negative.");
        if (limit is < 1 or > MaxPage)
            throw new McpException($"limit must be between 1 and {MaxPage}.");

        var list = await FindAsync(tunarr, fillerList, cancellationToken).ConfigureAwait(false);
        var programs = tunarr.GetFillerListProgramsAsync(list.Id, cancellationToken);
        var usedBy = UsedByAsync(tunarr, list.Id, cancellationToken);
        await Task.WhenAll(programs, usedBy).ConfigureAwait(false);

        return FillerListShape.From(list, await programs.ConfigureAwait(false), await usedBy.ConfigureAwait(false), offset, limit);
    }

    /// <summary>A filler list by id or name; unknown ones fail with the list of real ones.</summary>
    internal static async Task<FillerList> FindAsync(TunarrClient tunarr, string fillerList, CancellationToken ct)
    {
        var lists = await tunarr.GetFillerListsAsync(ct).ConfigureAwait(false);
        var trimmed = fillerList.Trim();

        return lists.FirstOrDefault(f => string.Equals(f.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? NameMatch.Find(lists, f => f.Name, trimmed)
            ?? throw new McpException(lists.Count == 0
                ? "There are no filler lists."
                : $"No filler list '{fillerList}'. Filler lists: " +
                  string.Join(", ", lists.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(f => f.Name)) + ".");
    }

    /// <summary>
    /// The channels that play this filler list, as "2 Animation Station Jr. (channel filler)": set on the channel
    /// itself, for its flex time, and/or in its slot schedule (a filler slot, or filler around a slot's programs).
    /// </summary>
    internal static async Task<IReadOnlyList<string>> UsedByAsync(TunarrClient tunarr, string fillerListId, CancellationToken ct)
    {
        var channels = await tunarr.GetChannelsAsync(ct).ConfigureAwait(false);
        var users = new List<(int Number, string Use)>();
        await Parallel.ForEachAsync(channels, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, async (channel, token) =>
        {
            var details = tunarr.GetChannelAsync(channel.Id, token);
            var schedule = tunarr.GetChannelScheduleAsync(channel.Id, token);
            await Task.WhenAll(details, schedule).ConfigureAwait(false);

            var onChannel = (await details.ConfigureAwait(false))?.FillerCollections?.Any(f => Is(f.Id)) == true;
            var inSchedule = (await schedule.ConfigureAwait(false))?.Schedule?.Slots
                .Any(s => Is(s.FillerListId) || s.Filler?.Any(f => Is(f.FillerListId)) == true) == true;
            if (!onChannel && !inSchedule)
                return;

            var how = onChannel && inSchedule ? "channel filler and schedule" : onChannel ? "channel filler" : "schedule";
            lock (users)
                users.Add((channel.Number, $"{channel.Number.ToString(CultureInfo.InvariantCulture)} {channel.Name} ({how})"));
        }).ConfigureAwait(false);

        return [.. users.OrderBy(u => u.Number).Select(u => u.Use)];

        bool Is(string? id) => string.Equals(id, fillerListId, StringComparison.OrdinalIgnoreCase);
    }
}
