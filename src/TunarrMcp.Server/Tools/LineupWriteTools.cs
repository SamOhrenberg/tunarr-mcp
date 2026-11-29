using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Changes;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <param name="Added">What was appended, in order.</param>
/// <param name="TotalItems">Items in the lineup now.</param>
public sealed record AddToChannelResult(
    int Channel,
    string Name,
    IReadOnlyList<string> Added,
    double AddedMinutes,
    int TotalItems,
    string Note);

/// <param name="Removed">What was taken out: episodes per show, airings per program.</param>
/// <param name="RemovedItems">Programs taken out of the lineup, counting each airing.</param>
/// <param name="DroppedPadding">Short flex gaps (under 30 minutes) straight after removed programs, taken out with them.</param>
/// <param name="TotalItems">Items in the lineup now.</param>
public sealed record RemoveFromChannelResult(
    int Channel,
    string Name,
    IReadOnlyList<string> Removed,
    int RemovedItems,
    double RemovedMinutes,
    int? DroppedPadding,
    int TotalItems,
    string Note);

/// <param name="Channel">The channel's number, when the change was to a channel.</param>
/// <param name="CustomShowId">The custom show's id, when the change was to a custom show.</param>
/// <param name="Name">The channel's, custom show's or filler list's name.</param>
/// <param name="Undone">The change that was reverted.</param>
/// <param name="TotalItems">Items in the restored lineup, custom show or filler list (filler lists, for a channel's filler); null when undo deleted it.</param>
/// <param name="MoreToUndo">Earlier changes on this channel, custom show or filler list that undo_last_change can still revert.</param>
/// <param name="FillerListId">The filler list's id, when the change was to a filler list.</param>
public sealed record UndoResult(
    int? Channel,
    string? CustomShowId,
    string Name,
    string Undone,
    DateTimeOffset MadeAt,
    int? TotalItems,
    int MoreToUndo,
    string? Note = null,
    string? FillerListId = null);

/// <summary>
/// Writes to a channel's lineup. Every write snapshots the lineup first and records it in the <see cref="ChangeLog"/>,
/// which is what makes these non-destructive, and so available in Tools:Mode=write. undo_last_change also reverts
/// the custom show and filler list tools' changes, which share the log.
/// </summary>
[McpServerToolType]
public sealed partial class LineupWriteTools(TunarrClient tunarr, ChangeLog changes, WritableChannels writable, TimeProvider clock)
{
    private const int MaxPrograms = 200;

    /// <summary>Flex shorter than this after a removed program is its padding, and goes with it.</summary>
    private const double MaxPaddingMs = 30 * TimeSpan.MillisecondsPerMinute;

    [McpServerTool(Name = "add_to_channel", Title = "Add programs to a channel", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Appends specific episodes or movies to the end of a channel's lineup, in the order given, like "Add media" in
        Tunarr. Get ids from search_library or get_show (with a season). The same id may be given more than once.
        The lineup is snapshotted first: undo_last_change reverts this.
        """)]
    public async Task<AddToChannelResult> AddToChannel(
        [Description("Channel number, name or id.")] string channel,
        [Description("Episode or movie ids, in the order they should play.")] string[] programIds,
        [Description("""
            Needed for a channel programmed by a time-slot or random-slot schedule. Tunarr keeps the schedule, but
            the lineup becomes hand-edited, and the next time the schedule is saved the lineup is regenerated without
            these additions.
            """)] bool allowOnScheduledChannel = false,
        CancellationToken cancellationToken = default)
    {
        if (programIds.Length is 0 or > MaxPrograms)
            throw new McpException($"Give between 1 and {MaxPrograms} program ids.");

        var target = await ChannelLookup.FindAsync(tunarr, channel, cancellationToken).ConfigureAwait(false);
        writable.EnsureWritable(target);

        var schedule = await tunarr.GetChannelScheduleAsync(target.Id, cancellationToken).ConfigureAwait(false);
        if (schedule?.Schedule is { } slots && !allowOnScheduledChannel)
        {
            throw new McpException(
                $"Channel {target.Number} {target.Name} is programmed by {(slots.Type == "time" ? "time" : "random")} slots. " +
                "Adding programs by hand makes its lineup hand-edited, and the next schedule save regenerates the lineup " +
                "without them. To add them anyway, call again with allowOnScheduledChannel: true; to change what the " +
                "schedule plays, edit the schedule instead.");
        }

        var programs = await ProgramLookup.FindPlayableAsync(tunarr, programIds, cancellationToken).ConfigureAwait(false);

        return await changes.RunExclusiveAsync(async () =>
        {
            var before = await tunarr.GetLineupItemsJsonAsync(target.Id, cancellationToken).ConfigureAwait(false);
            var saved = await tunarr.AppendToLineupAsync(target.Id, programs, cancellationToken).ConfigureAwait(false);

            var added = programs.Select(ProgramLookup.Describe).ToArray();
            var minutes = Math.Round(programs.Sum(p => p.Duration ?? 0) / TimeSpan.MillisecondsPerMinute, 1);
            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = target.Id,
                ChannelNumber = target.Number,
                ChannelName = target.Name,
                Tool = "add_to_channel",
                Summary = programs.Count == 1 ? $"Added {added[0]}" : $"Added {programs.Count} programs ({minutes} min), starting with {added[0]}",
                Before = JsonSerializer.Serialize(new ChannelState(JsonSerializer.Deserialize<JsonElement>(before)), JsonSerializerOptions.Web),
                AfterFingerprint = LineupFingerprint.Of(saved.Lineup),
            }, cancellationToken).ConfigureAwait(false);

            return new AddToChannelResult(target.Number, target.Name, added, minutes, saved.TotalPrograms,
                schedule?.Schedule is null
                    ? "Appended at the end of the lineup. undo_last_change reverts it."
                    : "Appended at the end of the hand-edited lineup; saving the schedule will regenerate the lineup without them. undo_last_change reverts it.");
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "remove_from_channel", Title = "Remove programs from a channel", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Takes programs out of a channel's lineup: every episode of the given shows, and every airing of the given
        episodes or movies. Name shows as get_channel_lineup shows them (the year can be left off) or by show id. For
        particular episodes ("Bluey S2E5"), get_show lists each season's episode ids; get_channel_lineup lists the
        ids of everything on the channel. Everything else keeps its order, except that a short flex gap (under 30
        minutes) straight after a removed program, its padding, goes with it. The lineup is snapshotted first:
        undo_last_change reverts this.
        """)]
    public async Task<RemoveFromChannelResult> RemoveFromChannel(
        [Description("Channel number, name or id.")] string channel,
        [Description("Show names or ids; every episode of each is taken out.")] string[]? shows = null,
        [Description("Episode or movie ids; every airing of each is taken out.")] string[]? programIds = null,
        [Description("""
            Needed for a channel programmed by a time-slot or random-slot schedule. Tunarr keeps the schedule, but
            the lineup becomes hand-edited, and the next time the schedule is saved the lineup is regenerated with
            these programs back in.
            """)] bool allowOnScheduledChannel = false,
        CancellationToken cancellationToken = default)
    {
        shows = shows is { Length: > 0 } ? shows : null;
        programIds = programIds is { Length: > 0 } ? programIds : null;
        if (shows is null && programIds is null)
            throw new McpException("Give shows or programIds to take out.");

        var target = await ChannelLookup.FindAsync(tunarr, channel, cancellationToken).ConfigureAwait(false);
        writable.EnsureWritable(target);

        var schedule = await tunarr.GetChannelScheduleAsync(target.Id, cancellationToken).ConfigureAwait(false);
        if (schedule?.Schedule is { } slots && !allowOnScheduledChannel)
        {
            throw new McpException(
                $"Channel {target.Number} {target.Name} is programmed by {(slots.Type == "time" ? "time" : "random")} slots, " +
                "so the next schedule save would put these programs back. To keep a show off the channel, change the " +
                "schedule (get_channel_schedule, then set_channel_schedule). To take them out of the current lineup " +
                "anyway, call again with allowOnScheduledChannel: true.");
        }

        return await changes.RunExclusiveAsync(async () =>
        {
            var (lineup, before) = await tunarr.GetLineupWithItemsJsonAsync(target.Id, cancellationToken).ConfigureAwait(false);
            var items = lineup.Lineup;
            var details = items.Select(i => i.Id is not null && lineup.Programs?.TryGetValue(i.Id, out var e) == true ? e.Program : null).ToArray();

            var problems = new List<string>();
            var removed = new List<string>();
            var gone = new bool[items.Count];

            var showsInLineup = details.OfType<ProgramDetails>().Where(p => p.Type == "episode" && p.Show?.Title is not null)
                .Select(p => p.Show!).DistinctBy(s => (s.Uuid, s.Title)).ToArray();
            foreach (var show in shows ?? [])
            {
                if (MatchShow(show, showsInLineup, problems) is not { } match)
                    continue;
                var airings = 0;
                var episodes = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < items.Count; i++)
                {
                    if (details[i] is { Type: "episode", Show: { } s } && match(s))
                    {
                        airings += gone[i] ? 0 : 1;
                        episodes.Add(items[i].Id!);
                        gone[i] = true;
                    }
                }

                var title = showsInLineup.First(match).Title;
                var episodeCount = episodes.Count == 1 ? "1 episode" : $"{episodes.Count} episodes";
                removed.Add(airings == episodes.Count ? $"{title}: {episodeCount}" : $"{title}: {airings} airings of {episodeCount}");
            }

            var notInLineup = new List<string>();
            foreach (var id in (programIds ?? []).Distinct(StringComparer.Ordinal))
            {
                var at = Enumerable.Range(0, items.Count).Where(i => items[i].Id == id).ToArray();
                if (at.Length == 0)
                {
                    notInLineup.Add(id);
                    continue;
                }

                foreach (var i in at)
                    gone[i] = true;
                var what = details[at[0]] is { } p ? ProgramLookup.Describe(p) : id;
                removed.Add(at.Length == 1 ? what : $"{what} ({at.Length} airings)");
            }

            if (notInLineup.Count > 0)
                problems.Add($"Not in the lineup: {string.Join(", ", notInLineup)} (get_channel_lineup lists its program ids)");
            if (problems.Count > 0)
                throw new McpException(string.Join(". ", problems) + ". Nothing was changed.");
            var removedItems = gone.Count(g => g);
            var minutes = Math.Round(Enumerable.Range(0, items.Count).Where(i => gone[i]).Sum(i => items[i].Duration) / TimeSpan.MillisecondsPerMinute, 1);

            // Slot schedules pad each program with flex up to the next start time. Without its program that padding
            // is only more time off the air, so a short flex gap straight after a removed program goes with it.
            var padding = 0;
            for (var i = 1; i < items.Count; i++)
            {
                if (items[i].Type == "flex" && items[i].Duration < MaxPaddingMs && gone[i - 1] && items[i - 1].Type != "flex")
                {
                    gone[i] = true;
                    padding++;
                }
            }

            if (Enumerable.Range(0, items.Count).All(i => gone[i] || items[i].Type == "flex"))
                throw new McpException($"That would leave channel {target.Number} {target.Name} with nothing to play. Nothing was changed.");

            var raw = JsonNode.Parse(before)!.AsArray();
            if (raw.Count != items.Count)
                throw new McpException("Tunarr's lineup changed shape while it was being read. Nothing was changed; try again.");
            var kept = new JsonArray(raw.Where((_, i) => !gone[i]).Select(n => n!.DeepClone()).ToArray());
            var saved = await tunarr.ReplaceLineupAsync(target.Id, kept.ToJsonString(), cancellationToken).ConfigureAwait(false);

            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = target.Id,
                ChannelNumber = target.Number,
                ChannelName = target.Name,
                Tool = "remove_from_channel",
                Summary = $"Removed {string.Join("; ", removed)}",
                Before = JsonSerializer.Serialize(new ChannelState(JsonSerializer.Deserialize<JsonElement>(before)), JsonSerializerOptions.Web),
                AfterFingerprint = LineupFingerprint.Of(saved.Lineup),
            }, cancellationToken).ConfigureAwait(false);

            return new RemoveFromChannelResult(target.Number, target.Name, removed, removedItems, minutes, padding > 0 ? padding : null, saved.TotalPrograms,
                schedule?.Schedule is null
                    ? "Taken out of the lineup; what came after moves up. undo_last_change reverts it."
                    : "Taken out of the hand-edited lineup; saving the schedule will regenerate the lineup with them back. undo_last_change reverts it.");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Which of the lineup's shows a name or id means, as a test on a program's show; null after adding the problem.
    /// A title picks every show with that title, since the same show can come from more than one media source.
    /// </summary>
    private static Func<SearchHitParent, bool>? MatchShow(string query, SearchHitParent[] showsInLineup, List<string> problems)
    {
        var trimmed = query.Trim();
        if (showsInLineup.Any(s => string.Equals(s.Uuid, trimmed, StringComparison.OrdinalIgnoreCase)))
            return s => string.Equals(s.Uuid, trimmed, StringComparison.OrdinalIgnoreCase);

        var titles = showsInLineup.Select(s => s.Title!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var title = NameMatch.Find(titles, t => t, trimmed);
        if (title is null)
        {
            // People leave off the year Jellyfin and Plex add: "Bluey" for "Bluey (2018)".
            var withoutYear = titles.Where(t => NameMatch.Find([t], WithoutYear, trimmed) is not null).ToArray();
            if (withoutYear.Length > 1)
            {
                problems.Add($"'{query}' could mean {string.Join(" or ", withoutYear)}; give the full title");
                return null;
            }

            title = withoutYear.FirstOrDefault();
        }

        if (title is null)
        {
            problems.Add($"No show '{query}' in the lineup" + (titles.Length == 0
                ? " (it has no episodes)"
                : $" (its shows: {string.Join(", ", titles.Order(StringComparer.OrdinalIgnoreCase).Take(30))}{(titles.Length > 30 ? ", ..." : "")})"));
            return null;
        }

        return s => string.Equals(s.Title, title, StringComparison.OrdinalIgnoreCase);
    }

    private static string WithoutYear(string title) => YearSuffix().Replace(title, "");

    [System.Text.RegularExpressions.GeneratedRegex(@"\s*\(\d{4}\)\s*$")]
    private static partial System.Text.RegularExpressions.Regex YearSuffix();

    [McpServerTool(Name = "undo_last_change", Title = "Undo the last change", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Reverts the most recent change a tool made: to a channel (its lineup exactly as it was, and its schedule if the
        change saved one, or its filler), to a custom show or filler list (its name and programs; one the tools created is deleted
        again), or, with none given, the latest change of any. Call again to step further back. Refuses if the thing
        was edited some other way since, unless force is set, because those edits would be lost too.
        """)]
    public async Task<UndoResult> UndoLastChange(
        [Description("Channel number, name or id, to undo the latest change on that channel.")] string? channel = null,
        [Description("Custom show name or id, to undo the latest change to that custom show.")] string? customShow = null,
        [Description("Filler list name or id, to undo the latest change to that filler list.")] string? fillerList = null,
        [Description("Undo even though it changed since, discarding those later edits.")] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (new[] { channel, customShow, fillerList }.Count(t => t is not null) > 1)
            throw new McpException("Give one of channel, customShow or fillerList, not several.");
        var target = channel is null ? null : await ChannelLookup.FindAsync(tunarr, channel, cancellationToken).ConfigureAwait(false);
        var show = customShow is null ? null : await CustomShowTools.FindAsync(tunarr, customShow, cancellationToken).ConfigureAwait(false);
        var filler = fillerList is null ? null : await FillerListTools.FindAsync(tunarr, fillerList, cancellationToken).ConfigureAwait(false);

        return await changes.RunExclusiveAsync(async () =>
        {
            var change = await changes.LatestAsync(target?.Id ?? show?.Id ?? filler?.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new McpException(
                    target is not null ? $"There is nothing to undo on channel {target.Number} {target.Name}."
                    : show is not null ? $"There is nothing to undo on custom show {show.Name}."
                    : filler is not null ? $"There is nothing to undo on filler list {filler.Name}."
                    : "There is nothing to undo.");

            if (CustomShowChanges.IsCustomShowChange(change))
                return await UndoCustomShowChangeAsync(change, force, cancellationToken).ConfigureAwait(false);
            if (FillerListChanges.IsFillerListChange(change))
                return await UndoFillerListChangeAsync(change, force, cancellationToken).ConfigureAwait(false);
            if (ChannelFillerChanges.IsChannelFillerChange(change))
                return await UndoChannelFillerChangeAsync(change, target, force, cancellationToken).ConfigureAwait(false);
            return await UndoChannelChangeAsync(change, target, force, cancellationToken).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<UndoResult> UndoChannelChangeAsync(ChannelChange change, Channel? target, bool force, CancellationToken ct)
    {
        var channelNow = target ?? await ChannelLookup.FindAsync(tunarr, change.ChannelId, ct).ConfigureAwait(false);
        writable.EnsureWritable(channelNow);

        var current = await tunarr.GetLineupItemsJsonAsync(change.ChannelId, ct).ConfigureAwait(false);
        if (!force && LineupFingerprint.Of(current) != change.AfterFingerprint)
            throw ChangedSince($"Channel {channelNow.Number} {channelNow.Name}", change);

        var state = JsonSerializer.Deserialize<ChannelState>(change.Before, JsonSerializerOptions.Web)!;
        if (state.ScheduleCaptured)
        {
            // Put the schedule back first. Saving it regenerates the lineup, which the exact snapshot then
            // replaces; a hand-edit keeps the stored schedule, so both end up as they were.
            if (state.Schedule is { } schedule)
                await tunarr.SaveScheduleAsync(change.ChannelId, JsonNode.Parse(schedule.GetRawText())!.AsObject(), ct).ConfigureAwait(false);
            else
                await tunarr.DeleteChannelScheduleAsync(change.ChannelId, ct).ConfigureAwait(false);
        }

        var restored = await tunarr.ReplaceLineupAsync(change.ChannelId, state.Lineup.GetRawText(), ct).ConfigureAwait(false);
        await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);

        return new UndoResult(channelNow.Number, null, channelNow.Name, change.Summary, change.MadeAt.ToLocal(clock),
            restored.TotalPrograms, await changes.CountUndoableAsync(change.ChannelId, ct).ConfigureAwait(false));
    }

    private async Task<UndoResult> UndoChannelFillerChangeAsync(ChannelChange change, Channel? target, bool force, CancellationToken ct)
    {
        var channelNow = target ?? await ChannelLookup.FindAsync(tunarr, change.ChannelId, ct).ConfigureAwait(false);
        writable.EnsureWritable(channelNow);

        var current = await ChannelFillerTools.ReadAsync(tunarr, change.ChannelId, ct).ConfigureAwait(false);
        if (!force && ChannelFillerChanges.Fingerprint(current) != change.AfterFingerprint)
            throw ChangedSince($"Channel {channelNow.Number} {channelNow.Name}'s filler", change);

        // Filler lists deleted since can't go back on; Tunarr would refuse the whole set over them.
        var state = JsonSerializer.Deserialize<ChannelFillerState>(change.Before, JsonSerializerOptions.Web)!;
        var lists = (await tunarr.GetFillerListsAsync(ct).ConfigureAwait(false)).Select(l => l.Id).ToHashSet(StringComparer.Ordinal);
        var restored = state.Filler.Where(f => lists.Contains(f.Id)).ToArray();
        await tunarr.SetChannelFillerAsync(change.ChannelId, restored, ct).ConfigureAwait(false);
        await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);

        var dropped = state.Filler.Count - restored.Length;
        return new UndoResult(channelNow.Number, null, channelNow.Name, change.Summary, change.MadeAt.ToLocal(clock), restored.Length,
            await changes.CountUndoableAsync(change.ChannelId, ct).ConfigureAwait(false),
            "Restored the channel's filler." + (dropped > 0
                ? $" {dropped.ToString(CultureInfo.InvariantCulture)} of its filler lists have been deleted since, so they couldn't go back on."
                : ""));
    }

    private async Task<UndoResult> UndoCustomShowChangeAsync(ChannelChange change, bool force, CancellationToken ct)
    {
        var id = change.ChannelId;
        var current = await tunarr.GetCustomShowAsync(id, ct).ConfigureAwait(false);
        if (current is null)
        {
            // Deleted in Tunarr since. Nothing can bring it back under the same id, so the change is skipped, which
            // also stops it blocking undo of the changes before it.
            await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);
            if (change.Tool == CustomShowChanges.CreateTool)
                return await DoneAsync(change, change.ChannelName, null, "It had already been deleted in Tunarr.", ct).ConfigureAwait(false);
            throw new McpException(
                $"Custom show {change.ChannelName} has been deleted in Tunarr since, so \"{change.Summary}\" can't be undone. " +
                "It's been taken off the undo list: call undo_last_change again for the change before it.");
        }

        var items = await tunarr.GetCustomShowProgramsAsync(id, ct).ConfigureAwait(false);
        if (!force && CustomShowChanges.Fingerprint(current.Name, CustomShowChanges.Entries(items)) != change.AfterFingerprint)
            throw ChangedSince($"Custom show {current.Name}", change);

        if (change.Tool == CustomShowChanges.CreateTool)
        {
            // Force can't override this: deleting it would leave those schedules with a slot that plays nothing.
            var users = await CustomShowTools.ChannelsUsingAsync(tunarr, id, ct).ConfigureAwait(false);
            if (users.Count > 0)
            {
                throw new McpException(
                    $"Undoing \"{change.Summary}\" deletes the custom show, but the schedules of " +
                    string.Join(", ", users.Select(c => $"{c.Number} {c.Name}")) +
                    " play it. Take it out of those schedules first (or undo the schedule changes).");
            }

            await tunarr.DeleteCustomShowAsync(id, ct).ConfigureAwait(false);
            await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);
            return await DoneAsync(change, current.Name, null, "Deleted the custom show.", ct).ConfigureAwait(false);
        }

        var state = JsonSerializer.Deserialize<CustomShowState>(change.Before, JsonSerializerOptions.Web)!;
        await tunarr.UpdateCustomShowAsync(id, state.Name, state.Programs, current.StreamSelectionProfileId, ct).ConfigureAwait(false);
        await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);
        return await DoneAsync(change, state.Name, state.Programs.Count,
            "Restored its name and programs. Slot schedules that play it pick this up the next time their lineup is generated.", ct).ConfigureAwait(false);
    }

    private async Task<UndoResult> UndoFillerListChangeAsync(ChannelChange change, bool force, CancellationToken ct)
    {
        var id = change.ChannelId;
        var current = await tunarr.GetFillerListAsync(id, ct).ConfigureAwait(false);
        if (current is null)
        {
            // Deleted in Tunarr since: skipped, as for custom shows.
            await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);
            if (change.Tool == FillerListChanges.CreateTool)
                return await DoneAsync(change, change.ChannelName, null, "It had already been deleted in Tunarr.", ct).ConfigureAwait(false);
            throw new McpException(
                $"Filler list {change.ChannelName} has been deleted in Tunarr since, so \"{change.Summary}\" can't be undone. " +
                "It's been taken off the undo list: call undo_last_change again for the change before it.");
        }

        var programs = await tunarr.GetFillerListProgramsAsync(id, ct).ConfigureAwait(false);
        if (!force && FillerListChanges.Fingerprint(current.Name, programs) != change.AfterFingerprint)
            throw ChangedSince($"Filler list {current.Name}", change);

        if (change.Tool == FillerListChanges.CreateTool)
        {
            // As for custom shows, force can't override this: those channels would lose filler they rely on.
            var users = await FillerListTools.UsedByAsync(tunarr, id, ct).ConfigureAwait(false);
            if (users.Count > 0)
            {
                throw new McpException(
                    $"Undoing \"{change.Summary}\" deletes the filler list, but {string.Join(", ", users)} " +
                    $"{(users.Count == 1 ? "plays" : "play")} it. " +
                    "Take it off those channels first (or undo the schedule changes).");
            }

            await tunarr.DeleteFillerListAsync(id, ct).ConfigureAwait(false);
            await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);
            return await DoneAsync(change, current.Name, null, "Deleted the filler list.", ct).ConfigureAwait(false);
        }

        var state = JsonSerializer.Deserialize<FillerListState>(change.Before, JsonSerializerOptions.Web)!;
        var restored = state.Programs
            .Select(p => new ProgramRecord(p.Deserialize<ProgramDetails>(JsonSerializerOptions.Web)!, p))
            .ToArray();
        await tunarr.UpdateFillerListAsync(id, state.Name, restored, ct).ConfigureAwait(false);
        await changes.MarkUndoneAsync(change.Id, ct).ConfigureAwait(false);
        return await DoneAsync(change, state.Name, restored.Length,
            "Restored its name and programs. Schedules that play it pick this up the next time their lineup is generated.", ct).ConfigureAwait(false);
    }

    private async Task<UndoResult> DoneAsync(ChannelChange change, string name, int? totalItems, string note, CancellationToken ct)
    {
        var isFiller = FillerListChanges.IsFillerListChange(change);
        return new(null, isFiller ? null : change.ChannelId, name, change.Summary, change.MadeAt.ToLocal(clock), totalItems,
            await changes.CountUndoableAsync(change.ChannelId, ct).ConfigureAwait(false), note, isFiller ? change.ChannelId : null);
    }

    private McpException ChangedSince(string what, ChannelChange change) => new(
        $"{what} changed after \"{change.Summary}\" " +
        $"({change.MadeAt.ToLocal(clock).ToString("g", CultureInfo.InvariantCulture)}), outside these tools. " +
        "Undoing would discard those edits too. Call again with force: true to undo anyway.");
}
