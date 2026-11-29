using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Changes;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

public sealed record ChannelFillerInput(
    [property: Description("Filler list name or id.")]
    string FillerList,
    [property: Description("Its share against the channel's other filler lists. Default: what it has now on this channel, or 100.")]
    int? Weight = null,
    [property: Description("Minimum minutes before the channel plays from this list again. Default: what it has now, or 0.")]
    double? CooldownMinutes = null);

/// <param name="Change">What was done, in a sentence.</param>
/// <param name="Filler">The channel's own filler now; empty when it has none.</param>
public sealed record SetChannelFillerResult(
    int Channel,
    string Name,
    string Change,
    IReadOnlyList<ChannelFillerView> Filler,
    string Note);

/// <summary>
/// A channel's own filler: filler lists Tunarr plays in the channel's flex time, whatever programs the channel.
/// Writable channels only, and snapshotted first like the lineup tools, so undo_last_change reverts it.
/// </summary>
[McpServerToolType]
public sealed class ChannelFillerTools(TunarrClient tunarr, ChangeLog changes, WritableChannels writable)
{
    private const int DefaultWeight = 100;

    [McpServerTool(Name = "set_channel_filler", Title = "Set a channel's filler", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("""
        Sets which filler lists a channel plays in its flex time (the gaps between programs), with their weights and
        cooldowns: the channel's own filler, as in Tunarr's channel settings. Give the complete new set, which replaces
        what's there; an empty list clears it. get_channel_schedule shows the current set as channelFiller. Filler
        around a schedule's slots is set per slot with set_channel_schedule instead. undo_last_change reverts this.
        """)]
    public async Task<SetChannelFillerResult> SetChannelFiller(
        [Description("Channel number, name or id.")] string channel,
        [Description("Every filler list the channel should play, replacing what it has; empty to clear.")] ChannelFillerInput[] fillerLists,
        CancellationToken cancellationToken = default)
    {
        var problems = new List<string>();
        foreach (var f in fillerLists)
        {
            if (f.Weight is < 1)
                problems.Add($"{f.FillerList}: weight must be at least 1");
            if (f.CooldownMinutes is < 0)
                problems.Add($"{f.FillerList}: cooldownMinutes can't be negative");
        }
        if (problems.Count > 0)
            throw new McpException(string.Join("; ", problems) + ". Nothing was changed.");

        var target = await ChannelLookup.FindAsync(tunarr, channel, cancellationToken).ConfigureAwait(false);
        writable.EnsureWritable(target);

        var lists = await tunarr.GetFillerListsAsync(cancellationToken).ConfigureAwait(false);
        var wanted = new List<(FillerList List, ChannelFillerInput Input)>();
        foreach (var input in fillerLists)
        {
            var trimmed = input.FillerList.Trim();
            var list = lists.FirstOrDefault(l => string.Equals(l.Id, trimmed, StringComparison.OrdinalIgnoreCase))
                ?? NameMatch.Find(lists, l => l.Name, trimmed);
            if (list is null)
                problems.Add($"No filler list '{input.FillerList}'");
            else if (wanted.Any(w => w.List.Id == list.Id))
                problems.Add($"{list.Name} is given twice");
            else
                wanted.Add((list, input));
        }
        if (problems.Count > 0)
        {
            throw new McpException(string.Join("; ", problems) + ". Filler lists: " +
                string.Join(", ", lists.OrderBy(l => l.Name, StringComparer.OrdinalIgnoreCase).Select(l => l.Name)) + ". Nothing was changed.");
        }

        var names = lists.ToDictionary(l => l.Id, l => l.Name);
        return await changes.RunExclusiveAsync(async () =>
        {
            var before = await ReadAsync(target.Id, cancellationToken).ConfigureAwait(false);
            var after = wanted.Select(w =>
            {
                var current = before.FirstOrDefault(b => b.Id == w.List.Id);
                return new ChannelFiller(
                    w.List.Id,
                    w.Input.Weight ?? current?.Weight ?? DefaultWeight,
                    w.Input.CooldownMinutes is { } minutes
                        ? (int)Math.Round(minutes * 60)
                        : current?.CooldownSeconds ?? 0);
            }).ToArray();

            if (ChannelFillerChanges.Fingerprint(after) == ChannelFillerChanges.Fingerprint(before))
                throw new McpException($"Channel {target.Number} {target.Name} already has exactly that filler. Nothing was changed.");

            await tunarr.SetChannelFillerAsync(target.Id, after, cancellationToken).ConfigureAwait(false);
            var saved = await ReadAsync(target.Id, cancellationToken).ConfigureAwait(false);

            var summary = $"Channel filler: {Describe(saved, names)} (was {Describe(before, names)})";
            await changes.RecordAsync(new ChannelChange
            {
                ChannelId = target.Id,
                ChannelNumber = target.Number,
                ChannelName = target.Name,
                Tool = ChannelFillerChanges.Tool,
                Summary = summary,
                Before = JsonSerializer.Serialize(new ChannelFillerState(before), JsonSerializerOptions.Web),
                AfterFingerprint = ChannelFillerChanges.Fingerprint(saved),
            }, cancellationToken).ConfigureAwait(false);

            return new SetChannelFillerResult(target.Number, target.Name, summary,
                ScheduleShape.ChannelFiller(saved, names) ?? [],
                saved.Count == 0
                    ? "The channel's flex time now shows the offline screen. undo_last_change reverts this."
                    : "Plays in the channel's flex time from now on; a lineup with no flex never plays it. undo_last_change reverts this.");
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A channel's own filler, as Tunarr has it now.</summary>
    internal static async Task<IReadOnlyList<ChannelFiller>> ReadAsync(TunarrClient tunarr, string channelId, CancellationToken ct) =>
        (await tunarr.GetChannelAsync(channelId, ct).ConfigureAwait(false))?.FillerCollections ?? [];

    private Task<IReadOnlyList<ChannelFiller>> ReadAsync(string channelId, CancellationToken ct) => ReadAsync(tunarr, channelId, ct);

    /// <summary>"Toddler List (weight 100), Toonami Filler (weight 50, 30 min cooldown)", or "none".</summary>
    internal static string Describe(IReadOnlyList<ChannelFiller> filler, IReadOnlyDictionary<string, string> names) =>
        filler.Count == 0
            ? "none"
            : string.Join(", ", filler.Select(f =>
                $"{(names.TryGetValue(f.Id, out var name) ? name : f.Id)} (weight {f.Weight.ToString(CultureInfo.InvariantCulture)}" +
                (f.CooldownSeconds > 0 ? $", {Math.Round(f.CooldownSeconds / 60.0, 1).ToString(CultureInfo.InvariantCulture)} min cooldown)" : ")")));
}
