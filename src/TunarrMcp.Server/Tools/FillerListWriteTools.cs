using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Changes;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <param name="Change">What was done, in a sentence.</param>
/// <param name="Items">Programs in the filler list now.</param>
/// <param name="UsedBy">Channels that play this filler list, as channel filler and/or in their schedule.</param>
public sealed record FillerListChangeResult(
    string Id,
    string Name,
    string Change,
    int Items,
    double Minutes,
    IReadOnlyList<string> UsedBy,
    string Note);

/// <summary>
/// Creates and edits filler lists, on the same terms as <see cref="CustomShowWriteTools"/>: any filler list can be
/// edited, there is no delete, and each write is recorded in the <see cref="ChangeLog"/> first, so undo_last_change
/// can restore it (or delete one these tools created).
/// </summary>
[McpServerToolType]
public sealed class FillerListWriteTools(TunarrClient tunarr, ChangeLog changes)
{
    private const int MaxAdded = 200;

    [McpServerTool(Name = "create_filler_list", Title = "Create a filler list", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Creates a filler list: bumpers, promos, commercials or music videos that a schedule plays between programs or
        in gaps. Find them with search_library (most are type other_video). A filler list holds each program once, and
        has no order: filler is picked at random. undo_last_change with fillerList deletes it again, as long as no
        channel plays it.
        """)]
    public async Task<FillerListChangeResult> CreateFillerList(
        [Description("Name for the filler list, as Tunarr and schedules show it.")] string name,
        [Description("Program ids for it; repeats are ignored.")] string[] programIds,
        CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            throw new McpException("Give the filler list a name.");
        var ids = programIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length is 0 or > MaxAdded)
            throw new McpException($"Give between 1 and {MaxAdded} program ids; update_filler_list can add more afterwards.");

        var lists = await tunarr.GetFillerListsAsync(cancellationToken).ConfigureAwait(false);
        if (NameMatch.Find(lists, f => f.Name, trimmed) is { } existing)
        {
            throw new McpException(
                $"There's already a filler list called {existing.Name} ({existing.Id}). Use update_filler_list to change it, or pick another name.");
        }

        var programs = await ProgramLookup.FindPlayableRecordsAsync(tunarr, ids, cancellationToken).ConfigureAwait(false);

        return await changes.RunExclusiveAsync(async () =>
        {
            var id = await tunarr.CreateFillerListAsync(trimmed, programs, cancellationToken).ConfigureAwait(false);
            var (list, items) = await ReadAsync(id, cancellationToken).ConfigureAwait(false);

            var summary = $"Created filler list {list.Name} with {Programs(items.Count)}";
            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = list.Id,
                ChannelName = list.Name,
                Tool = FillerListChanges.CreateTool,
                Summary = summary,
                Before = "null",
                AfterFingerprint = FillerListChanges.Fingerprint(list.Name, items),
            }, cancellationToken).ConfigureAwait(false);

            return Result(list, items, summary, [],
                "No channel plays it yet: set_channel_filler puts it in a channel's flex time, and set_channel_schedule " +
                "can use it in a filler slot or around a slot's programs. undo_last_change with fillerList deletes it again.");
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "update_filler_list", Title = "Change a filler list", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Changes a filler list: rename it, add programs, or take programs out. Works on any filler list, including ones
        made in Tunarr. Channels with it as channel filler use the change straight away; schedules that play it pick it
        up the next time their lineup is generated. The filler list is snapshotted first: undo_last_change with
        fillerList reverts this.
        """)]
    public async Task<FillerListChangeResult> UpdateFillerList(
        [Description("Filler list name or id.")] string fillerList,
        [Description("New name.")] string? name = null,
        [Description("Program ids to add; ones already in it are skipped.")] string[]? add = null,
        [Description("Program ids to take out; get_filler_list lists them.")] string[]? remove = null,
        CancellationToken cancellationToken = default)
    {
        add = add is { Length: > 0 } ? [.. add.Distinct(StringComparer.Ordinal)] : null;
        remove = remove is { Length: > 0 } ? [.. remove.Distinct(StringComparer.Ordinal)] : null;
        var newName = name?.Trim();
        if (newName is { Length: 0 })
            throw new McpException("A filler list's name can't be empty.");
        if (newName is null && add is null && remove is null)
            throw new McpException("Nothing to change: give name, add or remove.");
        if (add?.Length > MaxAdded)
            throw new McpException($"Add at most {MaxAdded} programs at a time.");
        if (add is not null && remove is not null && add.Intersect(remove, StringComparer.Ordinal).ToArray() is { Length: > 0 } both)
            throw new McpException($"Both added and taken out: {string.Join(", ", both)}. Nothing was changed.");

        var list = await FillerListTools.FindAsync(tunarr, fillerList, cancellationToken).ConfigureAwait(false);
        if (newName is not null && !string.Equals(newName, list.Name, StringComparison.Ordinal))
        {
            var others = (await tunarr.GetFillerListsAsync(cancellationToken).ConfigureAwait(false)).Where(f => f.Id != list.Id).ToArray();
            if (NameMatch.Find(others, f => f.Name, newName) is { } taken)
                throw new McpException($"There's already a filler list called {taken.Name} ({taken.Id}). Pick another name.");
        }

        // Only programs not in the list yet are looked up (and checked).
        var inList = (await tunarr.GetFillerListProgramsAsync(list.Id, cancellationToken).ConfigureAwait(false))
            .Select(p => p.Details.Uuid).ToHashSet(StringComparer.Ordinal);
        var looked = await ProgramLookup.FindPlayableRecordsAsync(tunarr,
            (add ?? []).Where(id => !inList.Contains(id)), cancellationToken).ConfigureAwait(false);

        return await changes.RunExclusiveAsync(async () =>
        {
            var (before, programs) = await ReadAsync(list.Id, cancellationToken).ConfigureAwait(false);
            var held = programs.Select(p => p.Details.Uuid).ToHashSet(StringComparer.Ordinal);

            var parts = new List<string>();
            if (newName is not null && !string.Equals(newName, before.Name, StringComparison.Ordinal))
                parts.Add($"renamed it {newName}");

            var after = programs.ToList();
            if (remove is not null)
            {
                var missing = remove.Where(id => !held.Contains(id)).ToArray();
                if (missing.Length > 0)
                {
                    throw new McpException(
                        $"Not in {before.Name}: {string.Join(", ", missing)}. get_filler_list lists its program ids. Nothing was changed.");
                }

                var removed = programs.Where(p => remove.Contains(p.Details.Uuid, StringComparer.Ordinal)).ToArray();
                after.RemoveAll(p => remove.Contains(p.Details.Uuid, StringComparer.Ordinal));
                parts.Add(removed.Length == 1 ? $"took out {ProgramLookup.Describe(removed[0].Details)}" : $"took out {Programs(removed.Length)}");
            }

            if (add is not null)
            {
                // Looked up before the lock; one added in Tunarr meanwhile counts as already in.
                var added = looked.Where(p => !held.Contains(p.Details.Uuid)).ToArray();
                var already = add.Length - added.Length;
                after.AddRange(added);
                if (added.Length > 0)
                    parts.Add(added.Length == 1 ? $"added {ProgramLookup.Describe(added[0].Details)}" : $"added {Programs(added.Length)}");
                if (already > 0)
                    parts.Add($"skipped {already.ToString(CultureInfo.InvariantCulture)} already in it");
            }

            if (after.Count == 0)
                throw new McpException($"That would leave {before.Name} empty, which Tunarr doesn't allow. Nothing was changed.");
            var finalName = newName ?? before.Name;
            if (finalName == before.Name && after.Count == programs.Count && after.All(p => held.Contains(p.Details.Uuid)))
                throw new McpException($"{before.Name} already holds exactly that. Nothing was changed.");

            await tunarr.UpdateFillerListAsync(list.Id, finalName, after, cancellationToken).ConfigureAwait(false);
            var (saved, savedItems) = await ReadAsync(list.Id, cancellationToken).ConfigureAwait(false);

            var summary = $"{before.Name}: {string.Join(", ", parts)}";
            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = list.Id,
                ChannelName = saved.Name,
                Tool = FillerListChanges.UpdateTool,
                Summary = summary,
                Before = JsonSerializer.Serialize(new FillerListState(before.Name, [.. programs.Select(p => p.Json)]), JsonSerializerOptions.Web),
                AfterFingerprint = FillerListChanges.Fingerprint(saved.Name, savedItems),
            }, cancellationToken).ConfigureAwait(false);

            var usedBy = await FillerListTools.UsedByAsync(tunarr, list.Id, cancellationToken).ConfigureAwait(false);
            return Result(saved, savedItems, summary, usedBy, usedBy.Count == 0
                ? "No channel plays it yet. undo_last_change with fillerList reverts this."
                : "Channel filler uses the change straight away; schedules pick it up the next time their lineup is " +
                  "generated (saving the schedule does it now). undo_last_change with fillerList reverts this.");
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(FillerList List, IReadOnlyList<ProgramRecord> Programs)> ReadAsync(string id, CancellationToken ct)
    {
        var list = tunarr.GetFillerListAsync(id, ct);
        var programs = tunarr.GetFillerListProgramsAsync(id, ct);
        await Task.WhenAll(list, programs).ConfigureAwait(false);

        return (await list.ConfigureAwait(false) ?? throw new McpException($"Filler list {id} disappeared from Tunarr mid-change."),
            await programs.ConfigureAwait(false));
    }

    private static FillerListChangeResult Result(FillerList list, IReadOnlyList<ProgramRecord> programs, string change,
        IReadOnlyList<string> usedBy, string note) =>
        new(list.Id, list.Name, change, programs.Count,
            Math.Round(programs.Sum(p => p.Details.Duration ?? 0) / TimeSpan.MillisecondsPerMinute, 1), usedBy, note);

    private static string Programs(int count) => count == 1 ? "1 program" : $"{count.ToString(CultureInfo.InvariantCulture)} programs";
}
