using System.Text.Json.Nodes;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Changes;

/// <summary>
/// What a snapshot keeps of a filler list before a tool edits it: its name, and each program's whole record, since
/// that's what Tunarr needs to put it back.
/// </summary>
public sealed record FillerListState(string Name, IReadOnlyList<JsonObject> Programs);

/// <summary>
/// Filler list changes share the change log the same way custom show changes do (see <see cref="CustomShowChanges"/>):
/// ChannelId holds the filler list's id, ChannelName its name; Before is a <see cref="FillerListState"/>, or JSON null
/// for a filler list the tools created (undo deletes it).
/// </summary>
public static class FillerListChanges
{
    public const string CreateTool = "create_filler_list";
    public const string UpdateTool = "update_filler_list";

    public static bool IsFillerListChange(ChannelChange change) => change.Tool is CreateTool or UpdateTool;

    /// <summary>
    /// A hash of the name and the programs (id and whole-ms duration), so undo notices a filler list changed in
    /// Tunarr since. The programs are sorted by id first: a filler list has no order, and Tunarr doesn't keep one.
    /// </summary>
    public static string Fingerprint(string name, IEnumerable<ProgramRecord> programs) =>
        LineupFingerprint.Of(programs
            .Select(p => new LineupItem("content", p.Details.Uuid, p.Details.Duration ?? 0, null, null))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .Prepend(new LineupItem("name", name, 0, null, null)));
}
