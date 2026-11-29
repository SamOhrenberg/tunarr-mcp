using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Changes;

/// <summary>What a snapshot keeps of a custom show before a tool edits it: its name and programs, in order.</summary>
public sealed record CustomShowState(string Name, IReadOnlyList<CustomShowEntry> Programs);

/// <summary>
/// Custom show changes share the change log with channel changes. Such a <see cref="ChannelChange"/> holds the
/// custom show's id in ChannelId, its name in ChannelName and 0 in ChannelNumber; the tool name tells them apart.
/// Before is a <see cref="CustomShowState"/>, or JSON null for a show the tools created (undo deletes it).
/// </summary>
public static class CustomShowChanges
{
    public const string CreateTool = "create_custom_show";
    public const string UpdateTool = "update_custom_show";

    public static bool IsCustomShowChange(ChannelChange change) => change.Tool is CreateTool or UpdateTool;

    public static IReadOnlyList<CustomShowEntry> Entries(IEnumerable<CustomShowItem> items) =>
        items.OrderBy(i => i.Index).Select(i => new CustomShowEntry(i.Id, i.Duration)).ToArray();

    /// <summary>
    /// A hash of the name and the programs (id and whole-ms duration, in order), so undo notices a custom show that
    /// was renamed or re-filled in Tunarr after the change it reverts. The name goes in as a leading pseudo-item.
    /// </summary>
    public static string Fingerprint(string name, IEnumerable<CustomShowEntry> programs) =>
        LineupFingerprint.Of(programs
            .Select(p => new LineupItem("content", p.Id, p.Duration, null, null))
            .Prepend(new LineupItem("name", name, 0, null, null)));
}
