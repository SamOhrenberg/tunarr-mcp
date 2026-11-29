using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace TunarrMcp.Tunarr.Models;

/// <summary>
/// One entry of GET /custom-shows: a hand-picked, ordered list of programs. SchedulableContentCount leaves out
/// items that can't air (no duration, or gone from the media server). TotalDuration is in ms.
/// </summary>
public sealed record CustomShow(string Id, string Name, int ContentCount, int? SchedulableContentCount, double TotalDuration)
{
    /// <summary>Which audio and subtitle tracks to prefer; sent back unchanged when the show is updated.</summary>
    public string? StreamSelectionProfileId { get; init; }
}

/// <summary>
/// One entry of GET /custom-shows/:id/programs. Id is the program's id; Index its 0-based place in the show;
/// Duration in ms. Program wraps the program's details, as lineup pages do.
/// </summary>
public sealed record CustomShowItem(string Id, int Index, double Duration, LineupProgramEntry? Program);

/// <summary>A program to save in a custom show: its id, and its duration in ms.</summary>
public sealed record CustomShowEntry(string Id, double Duration);

/// <summary>One entry of GET /filler-lists: short videos (bumpers, commercials) that fill gaps between programs.</summary>
public sealed record FillerList(string Id, string Name, int ContentCount);

/// <summary>
/// A program in Tunarr's full form, as GET /programs/:id and GET /filler-lists/:id/programs give it: Details for
/// reading, and Json, the record exactly as Tunarr sent it. Filler list writes need each program's whole record.
/// </summary>
public sealed record ProgramRecord(ProgramDetails Details, JsonObject Json);

/// <summary>One entry of GET /smart_collections: a saved library search. FilterString is the search in Tunarr's query syntax.</summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Tunarr's name for it.")]
public sealed record SmartCollection(string Uuid, string Name, string? FilterString, string? Keywords);
