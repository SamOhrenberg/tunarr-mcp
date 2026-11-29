using System.Globalization;
using ModelContextProtocol;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <summary>Programs the write tools are asked to add, looked up and checked before anything is written.</summary>
internal static class ProgramLookup
{
    private static readonly HashSet<string> Playable = ["movie", "episode", "other_video", "music_video", "track"];

    /// <summary>
    /// Looks every id up in Tunarr (for its real duration) and fails with all the problems at once. Returns one
    /// program per id given, in order, repeats included.
    /// </summary>
    public static Task<IReadOnlyList<ProgramDetails>> FindPlayableAsync(TunarrClient tunarr, IEnumerable<string> ids, CancellationToken ct) =>
        FindAsync(ids, tunarr.GetProgramAsync, p => p, ct);

    /// <summary><see cref="FindPlayableAsync"/>, with each program's whole record, as filler list writes need.</summary>
    public static Task<IReadOnlyList<ProgramRecord>> FindPlayableRecordsAsync(TunarrClient tunarr, IEnumerable<string> ids, CancellationToken ct) =>
        FindAsync(ids, tunarr.GetProgramRecordAsync, r => r.Details, ct);

    private static async Task<IReadOnlyList<T>> FindAsync<T>(IEnumerable<string> ids, Func<string, CancellationToken, Task<T?>> get,
        Func<T, ProgramDetails> details, CancellationToken ct) where T : class
    {
        var wanted = ids.ToArray();
        var unique = wanted.Distinct(StringComparer.Ordinal).ToArray();
        var found = new Dictionary<string, T?>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(unique, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (id, token) =>
        {
            var program = await get(id, token).ConfigureAwait(false);
            lock (found)
                found[id] = program;
        }).ConfigureAwait(false);

        var problems = new List<string>();
        var unknown = unique.Where(id => found[id] is null).ToArray();
        if (unknown.Length > 0)
            problems.Add($"Not episodes or movies: {string.Join(", ", unknown)} (show and season ids don't work here; get_show lists a season's episode ids)");
        var unplayable = unique.Select(id => found[id]).OfType<T>().Select(details)
            .Where(p => !Playable.Contains(p.Type) || p.State is not (null or "ok") || p.Duration is not > 0).ToArray();
        if (unplayable.Length > 0)
            problems.Add("Can't be played (missing from the media server, or no runtime): " + string.Join(", ", unplayable.Select(p => $"{Describe(p)} [{p.Uuid}]")));
        if (problems.Count > 0)
            throw new McpException(string.Join(". ", problems) + ". Nothing was changed.");

        return wanted.Select(id => found[id]!).ToArray();
    }

    /// <summary>"Bluey (2018) S1E2 Hospital" for an episode, "Frozen II (2019)" for a movie.</summary>
    public static string Describe(ProgramDetails p) => p.Type == "episode" && p.Show?.Title is { } show
        ? $"{show} S{p.Season?.Index?.ToString(CultureInfo.InvariantCulture) ?? "?"}E{p.EpisodeNumber?.ToString(CultureInfo.InvariantCulture) ?? "?"} {p.Title}"
        : p.Year is { } year ? $"{p.Title} ({year})" : p.Title;
}
