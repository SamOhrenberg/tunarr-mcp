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

/// <param name="Channel">The channel's number, when the change was to a channel.</param>
/// <param name="CustomShowId">The custom show's id, when the change was to a custom show.</param>
/// <param name="Name">The channel's or custom show's name.</param>
/// <param name="Undone">The change that was reverted.</param>
/// <param name="TotalItems">Items in the restored lineup or custom show; null when undo deleted the custom show.</param>
/// <param name="MoreToUndo">Earlier changes on this channel or custom show that undo_last_change can still revert.</param>
public sealed record UndoResult(
    int? Channel,
    string? CustomShowId,
    string Name,
    string Undone,
    DateTimeOffset MadeAt,
    int? TotalItems,
    int MoreToUndo,
    string? Note = null);

/// <summary>
/// Writes to a channel's lineup. Every write snapshots the lineup first and records it in the <see cref="ChangeLog"/>,
/// which is what makes these non-destructive, and so available in Tools:Mode=write. undo_last_change also reverts
/// the custom show tools' changes, which share the log.
/// </summary>
[McpServerToolType]
public sealed class LineupWriteTools(TunarrClient tunarr, ChangeLog changes, WritableChannels writable, TimeProvider clock)
{
    private const int MaxPrograms = 200;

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

    [McpServerTool(Name = "undo_last_change", Title = "Undo the last change", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Reverts the most recent change a tool made: to a channel (its lineup exactly as it was, and its schedule if the
        change saved one), to a custom show (its name and programs; a custom show the tools created is deleted again),
        or, with neither given, the latest change of either. Call again to step further back. Refuses if the channel or
        custom show was edited some other way since, unless force is set, because those edits would be lost too.
        """)]
    public async Task<UndoResult> UndoLastChange(
        [Description("Channel number, name or id, to undo the latest change on that channel.")] string? channel = null,
        [Description("Custom show name or id, to undo the latest change to that custom show.")] string? customShow = null,
        [Description("Undo even though it changed since, discarding those later edits.")] bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (channel is not null && customShow is not null)
            throw new McpException("Give channel or customShow, not both.");
        var target = channel is null ? null : await ChannelLookup.FindAsync(tunarr, channel, cancellationToken).ConfigureAwait(false);
        var show = customShow is null ? null : await CustomShowTools.FindAsync(tunarr, customShow, cancellationToken).ConfigureAwait(false);

        return await changes.RunExclusiveAsync(async () =>
        {
            var change = await changes.LatestAsync(target?.Id ?? show?.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new McpException(
                    target is not null ? $"There is nothing to undo on channel {target.Number} {target.Name}."
                    : show is not null ? $"There is nothing to undo on custom show {show.Name}."
                    : "There is nothing to undo.");

            return CustomShowChanges.IsCustomShowChange(change)
                ? await UndoCustomShowChangeAsync(change, force, cancellationToken).ConfigureAwait(false)
                : await UndoChannelChangeAsync(change, target, force, cancellationToken).ConfigureAwait(false);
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

    private async Task<UndoResult> DoneAsync(ChannelChange change, string name, int? totalItems, string note, CancellationToken ct) =>
        new(null, change.ChannelId, name, change.Summary, change.MadeAt.ToLocal(clock), totalItems,
            await changes.CountUndoableAsync(change.ChannelId, ct).ConfigureAwait(false), note);

    private McpException ChangedSince(string what, ChannelChange change) => new(
        $"{what} changed after \"{change.Summary}\" " +
        $"({change.MadeAt.ToLocal(clock).ToString("g", CultureInfo.InvariantCulture)}), outside these tools. " +
        "Undoing would discard those edits too. Call again with force: true to undo anyway.");
}
