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
/// <param name="Items">Programs in the custom show now.</param>
/// <param name="UsedBy">Channels whose slot schedules play this custom show.</param>
public sealed record CustomShowChangeResult(
    string Id,
    string Name,
    string Change,
    int Items,
    double Hours,
    IReadOnlyList<string> UsedBy,
    string Note);

/// <summary>
/// Creates and edits custom shows. Any custom show can be edited, not just ones these tools made, and there is no
/// delete. Each write is recorded in the <see cref="ChangeLog"/> first, so undo_last_change can restore the show
/// (or delete one these tools created): that keeps them non-destructive, and so available in Tools:Mode=write.
/// </summary>
[McpServerToolType]
public sealed class CustomShowWriteTools(TunarrClient tunarr, ChangeLog changes)
{
    private const int MaxAdded = 200;
    private const int MaxPrograms = 1000;

    [McpServerTool(Name = "create_custom_show", Title = "Create a custom show", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Creates a custom show: a named, ordered list of episodes or movies that a schedule slot can play, which is
        how movies get into a slot schedule. Get ids from search_library or get_show (with a season); the same id may
        be given more than once. undo_last_change with customShow deletes it again, as long as no schedule uses it.
        """)]
    public async Task<CustomShowChangeResult> CreateCustomShow(
        [Description("Name for the custom show, as Tunarr and schedules show it.")] string name,
        [Description("Episode or movie ids, in the order they should play.")] string[] programIds,
        CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0)
            throw new McpException("Give the custom show a name.");
        if (programIds.Length is 0 or > MaxAdded)
            throw new McpException($"Give between 1 and {MaxAdded} program ids; update_custom_show can add more afterwards.");

        var shows = await tunarr.GetCustomShowsAsync(cancellationToken).ConfigureAwait(false);
        if (NameMatch.Find(shows, s => s.Name, trimmed) is { } existing)
        {
            throw new McpException(
                $"There's already a custom show called {existing.Name} ({existing.Id}). Use update_custom_show to change it, or pick another name.");
        }

        var programs = await ProgramLookup.FindPlayableAsync(tunarr, programIds, cancellationToken).ConfigureAwait(false);
        var entries = programs.Select(p => new CustomShowEntry(p.Uuid, p.Duration!.Value)).ToArray();

        return await changes.RunExclusiveAsync(async () =>
        {
            var created = await tunarr.CreateCustomShowAsync(trimmed, entries, cancellationToken).ConfigureAwait(false);
            var (show, items) = await ReadAsync(created.Id, cancellationToken).ConfigureAwait(false);

            var summary = $"Created custom show {show.Name} with {Programs(items.Count)}";
            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = show.Id,
                ChannelName = show.Name,
                Tool = CustomShowChanges.CreateTool,
                Summary = summary,
                Before = "null",
                AfterFingerprint = CustomShowChanges.Fingerprint(show.Name, CustomShowChanges.Entries(items)),
            }, cancellationToken).ConfigureAwait(false);

            return Result(show, items, summary, [],
                "Use it in a schedule slot by its name or id. undo_last_change with customShow deletes it again.");
        }, cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "update_custom_show", Title = "Change a custom show", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Changes a custom show: rename it, append programs, take programs out, or replace its whole program list
        (to reorder it). Works on any custom show, including ones made in Tunarr. Channels whose slot schedules play
        it pick up the change the next time their lineup is generated. The show is snapshotted first:
        undo_last_change with customShow reverts this.
        """)]
    public async Task<CustomShowChangeResult> UpdateCustomShow(
        [Description("Custom show name or id.")] string customShow,
        [Description("New name.")] string? name = null,
        [Description("Episode or movie ids to append at the end, in order.")] string[]? add = null,
        [Description("Program ids to take out; every occurrence goes. get_custom_show lists them.")] string[]? remove = null,
        [Description("""
            The complete new program list, in order, replacing what's there; for reordering. Can't be combined with
            add or remove.
            """)] string[]? programIds = null,
        CancellationToken cancellationToken = default)
    {
        add = add is { Length: > 0 } ? add : null;
        remove = remove is { Length: > 0 } ? remove : null;
        var newName = name?.Trim();
        if (newName is { Length: 0 })
            throw new McpException("A custom show's name can't be empty.");
        if (newName is null && add is null && remove is null && programIds is null)
            throw new McpException("Nothing to change: give name, add, remove or programIds.");
        if (programIds is not null && (add is not null || remove is not null))
            throw new McpException("programIds replaces the whole list, so it can't be combined with add or remove.");
        if (add?.Length > MaxAdded)
            throw new McpException($"Add at most {MaxAdded} programs at a time.");
        if (programIds?.Length > MaxPrograms)
            throw new McpException($"A custom show can hold at most {MaxPrograms} programs here.");

        var show = await CustomShowTools.FindAsync(tunarr, customShow, cancellationToken).ConfigureAwait(false);
        if (newName is not null && !string.Equals(newName, show.Name, StringComparison.Ordinal))
        {
            var others = (await tunarr.GetCustomShowsAsync(cancellationToken).ConfigureAwait(false)).Where(s => s.Id != show.Id).ToArray();
            if (NameMatch.Find(others, s => s.Name, newName) is { } taken)
                throw new McpException($"There's already a custom show called {taken.Name} ({taken.Id}). Pick another name.");
        }

        // Programs already in the show keep the duration it has for them; only new ones are looked up (and checked).
        var known = (await tunarr.GetCustomShowProgramsAsync(show.Id, cancellationToken).ConfigureAwait(false))
            .GroupBy(i => i.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Duration, StringComparer.Ordinal);
        var looked = await ProgramLookup.FindPlayableAsync(tunarr,
            (add ?? programIds ?? []).Where(id => !known.ContainsKey(id)).Distinct(StringComparer.Ordinal), cancellationToken).ConfigureAwait(false);
        foreach (var program in looked)
            known[program.Uuid] = program.Duration!.Value;

        return await changes.RunExclusiveAsync(async () =>
        {
            var (before, beforeItems) = await ReadAsync(show.Id, cancellationToken).ConfigureAwait(false);
            var programs = CustomShowChanges.Entries(beforeItems);

            var parts = new List<string>();
            if (newName is not null && !string.Equals(newName, before.Name, StringComparison.Ordinal))
                parts.Add($"renamed it {newName}");

            List<CustomShowEntry> after;
            if (programIds is not null)
            {
                after = [.. programIds.Select(id => new CustomShowEntry(id, Duration(id)))];
                parts.Add($"replaced its {Programs(programs.Count)} with {Programs(after.Count)}");
            }
            else
            {
                after = [.. programs];
                if (remove is not null)
                {
                    var missing = remove.Where(id => programs.All(p => p.Id != id)).Distinct(StringComparer.Ordinal).ToArray();
                    if (missing.Length > 0)
                    {
                        throw new McpException(
                            $"Not in {before.Name}: {string.Join(", ", missing)}. get_custom_show lists its program ids. Nothing was changed.");
                    }

                    var gone = new HashSet<string>(remove, StringComparer.Ordinal);
                    var removed = beforeItems.Where(i => gone.Contains(i.Id)).ToArray();
                    after.RemoveAll(p => gone.Contains(p.Id));
                    parts.Add(removed.Length == 1 ? $"took out {Describe(removed[0])}" : $"took out {Programs(removed.Length)}");
                }

                if (add is not null)
                {
                    after.AddRange(add.Select(id => new CustomShowEntry(id, Duration(id))));
                    parts.Add(add.Length == 1 && looked.FirstOrDefault(p => p.Uuid == add[0]) is { } one
                        ? $"added {ProgramLookup.Describe(one)}"
                        : $"added {Programs(add.Length)}");
                }
            }

            if (after.Count == 0)
                throw new McpException($"That would leave {before.Name} empty, and a slot playing it would have nothing to air. Nothing was changed.");
            var finalName = newName ?? before.Name;
            if (finalName == before.Name && after.SequenceEqual(programs))
                throw new McpException($"{before.Name} already holds exactly that. Nothing was changed.");

            await tunarr.UpdateCustomShowAsync(show.Id, finalName, after, before.StreamSelectionProfileId, cancellationToken).ConfigureAwait(false);
            var (saved, savedItems) = await ReadAsync(show.Id, cancellationToken).ConfigureAwait(false);

            var summary = $"{before.Name}: {string.Join(", ", parts)}";
            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = show.Id,
                ChannelName = saved.Name,
                Tool = CustomShowChanges.UpdateTool,
                Summary = summary,
                Before = JsonSerializer.Serialize(new CustomShowState(before.Name, programs), JsonSerializerOptions.Web),
                AfterFingerprint = CustomShowChanges.Fingerprint(saved.Name, CustomShowChanges.Entries(savedItems)),
            }, cancellationToken).ConfigureAwait(false);

            var usedBy = await UsedByAsync(show.Id, cancellationToken).ConfigureAwait(false);
            return Result(saved, savedItems, summary, usedBy, usedBy.Count == 0
                ? "No schedule plays it yet. undo_last_change with customShow reverts this."
                : "Those channels pick up the change the next time their lineup is generated; saving their schedule does it now. " +
                  "undo_last_change with customShow reverts this.");
        }, cancellationToken).ConfigureAwait(false);

        double Duration(string id) => known[id];
    }

    private async Task<(CustomShow Show, IReadOnlyList<CustomShowItem> Items)> ReadAsync(string id, CancellationToken ct)
    {
        var show = tunarr.GetCustomShowAsync(id, ct);
        var items = tunarr.GetCustomShowProgramsAsync(id, ct);
        await Task.WhenAll(show, items).ConfigureAwait(false);

        return (await show.ConfigureAwait(false) ?? throw new McpException($"Custom show {id} disappeared from Tunarr mid-change."),
            [.. (await items.ConfigureAwait(false)).OrderBy(i => i.Index)]);
    }

    private async Task<IReadOnlyList<string>> UsedByAsync(string id, CancellationToken ct) =>
        [.. (await CustomShowTools.ChannelsUsingAsync(tunarr, id, ct).ConfigureAwait(false))
            .Select(c => $"{c.Number.ToString(CultureInfo.InvariantCulture)} {c.Name}")];

    private static CustomShowChangeResult Result(CustomShow show, IReadOnlyList<CustomShowItem> items, string change,
        IReadOnlyList<string> usedBy, string note) =>
        new(show.Id, show.Name, change, items.Count, Math.Round(items.Sum(i => i.Duration) / TimeSpan.MillisecondsPerHour, 1), usedBy, note);

    private static string Describe(CustomShowItem item) => item.Program?.Program is { } p ? ProgramLookup.Describe(p) : item.Id;

    private static string Programs(int count) => count == 1 ? "1 program" : $"{count.ToString(CultureInfo.InvariantCulture)} programs";
}
