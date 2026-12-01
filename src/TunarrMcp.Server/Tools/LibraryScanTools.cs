using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <param name="Library">Source and library, e.g. "Jellyfin / TV Shows".</param>
/// <param name="Outcome">queued, or why it wasn't.</param>
public sealed record LibraryScanOutcome(string Library, string Outcome);

public sealed record ScanLibraryResult(IReadOnlyList<LibraryScanOutcome> Libraries, string Note);

/// <summary>
/// Media libraries and their scans. Scanning is how Tunarr learns about new or changed programs on the media servers;
/// it runs on its own every few hours (ScanLibrariesTask), and scan_library starts one now. A scan only reads the
/// media server and updates Tunarr's copy of the library: it never changes a channel.
/// </summary>
[McpServerToolType]
public sealed class LibraryScanTools(TunarrClient tunarr, TimeProvider clock)
{
    [McpServerTool(Name = "list_libraries", Title = "List libraries", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        The media servers (sources) Tunarr reads from and their libraries: what each holds, whether it's enabled, when
        it was last scanned, and whether a scan is queued or running (with how far along it is).
        """)]
    public async Task<LibraryList> ListLibraries(CancellationToken cancellationToken)
    {
        var sources = await tunarr.GetMediaSourcesAsync(cancellationToken).ConfigureAwait(false);
        var progress = await ProgressAsync(sources.SelectMany(s => s.Libraries.Where(l => l.Enabled).Select(l => (s, l))), cancellationToken)
            .ConfigureAwait(false);
        return LibraryStatusShape.From(sources, progress, clock);
    }

    [McpServerTool(Name = "scan_library", Title = "Scan a library", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("""
        Scans media libraries now, so Tunarr picks up programs added to (or changed on) the media server since its
        last scan, instead of waiting for the scheduled scan. Give a library, a source, or neither for every enabled
        library. Scans run in Tunarr's background one at a time; list_libraries shows progress, and new programs
        appear in search_library as the scan reaches them. Scanning never changes a channel.
        """)]
    public async Task<ScanLibraryResult> ScanLibrary(
        [Description("Library name or id from list_libraries, e.g. TV Shows. Leave out to scan every enabled library.")] string? library = null,
        [Description("Media server name or id, to pick a library that several sources have or to scan one source.")] string? source = null,
        [Description("Re-read every program, not just the ones the media server reports changed. Much slower; for fixing wrong metadata.")] bool full = false,
        CancellationToken cancellationToken = default)
    {
        var sources = await tunarr.GetMediaSourcesAsync(cancellationToken).ConfigureAwait(false);
        var targets = Targets(sources, library, source);
        var progress = await ProgressAsync(targets.Where(t => t.Library.Enabled), cancellationToken).ConfigureAwait(false);

        var outcomes = new List<LibraryScanOutcome>();
        var queuedSources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (s, l) in targets)
        {
            var name = $"{s.Name} / {l.Name}";
            var state = progress.GetValueOrDefault(l.Id);
            string outcome;
            if (!l.Enabled)
                outcome = "skipped: not enabled in Tunarr";
            else if (l.UnavailableSince is not null)
                outcome = $"skipped: {s.Name} hasn't reported this library since {LibraryStatusShape.Time(l.UnavailableSince, clock):yyyy-MM-dd}";
            else if (state?.State == "in_progress")
                outcome = $"already scanning, {(state.PercentComplete ?? 0).ToString("0", CultureInfo.InvariantCulture)}% done";
            else if (state?.State == "queued")
                outcome = "already queued";
            else if (IsLocal(s))
            {
                // Tunarr scans a local source as a whole.
                if (queuedSources.Add(s.Id))
                    await tunarr.ScanMediaSourceAsync(s.Id, full, cancellationToken).ConfigureAwait(false);
                outcome = full ? "queued (full)" : "queued";
            }
            else
            {
                await tunarr.ScanLibraryAsync(s.Id, l.Id, full, cancellationToken).ConfigureAwait(false);
                outcome = full ? "queued (full)" : "queued";
            }

            outcomes.Add(new LibraryScanOutcome(name, outcome));
        }

        var queued = outcomes.Count(o => o.Outcome.StartsWith("queued", StringComparison.Ordinal));
        return new ScanLibraryResult(outcomes, queued == 0
            ? "Nothing was queued."
            : "Scans run in Tunarr's background, one library at a time; list_libraries shows progress. New programs " +
              "appear in search_library as the scan reaches them.");
    }

    private static List<(MediaSource Source, MediaLibrary Library)> Targets(IReadOnlyList<MediaSource> sources, string? library, string? source)
    {
        var from = sources;
        if (source is not null)
        {
            var match = sources.FirstOrDefault(s => s.Id == source) ?? NameMatch.Find(sources, s => s.Name, source)
                ?? throw new McpException($"No media source '{source}'. Sources: {string.Join(", ", sources.Select(s => s.Name))}.");
            from = [match];
        }

        var all = from.SelectMany(s => s.Libraries.Select(l => (Source: s, Library: l))).ToList();
        if (library is null)
            return [.. all.Where(t => t.Library.Enabled)];

        var byId = all.Where(t => t.Library.Id == library).ToList();
        if (byId.Count > 0)
            return byId;

        // Several sources often have a library of the same name (Movies, TV Shows): match by name in each.
        var byName = from.Select(s => (Source: s, Library: NameMatch.Find(s.Libraries, l => l.Name, library)))
            .Where(t => t.Library is not null)
            .Select(t => (t.Source, Library: t.Library!))
            .ToList();
        return byName.Count switch
        {
            1 => byName,
            0 => throw new McpException($"No library '{library}'{(source is null ? "" : $" in {from[0].Name}")}. Libraries: " +
                string.Join("; ", from.Select(s => $"{s.Name}: {string.Join(", ", s.Libraries.Select(l => l.Name))}")) + "."),
            _ => throw new McpException($"{string.Join(" and ", byName.Select(t => t.Source.Name))} both have a library " +
                $"called {byName[0].Library.Name}. Give source too, or the library id from list_libraries."),
        };
    }

    /// <summary>Scan progress by library id. A local source reports one scan for the whole source.</summary>
    private async Task<Dictionary<string, ScanProgress?>> ProgressAsync(
        IEnumerable<(MediaSource Source, MediaLibrary Library)> libraries, CancellationToken ct)
    {
        var list = libraries.ToList();
        using var limit = new SemaphoreSlim(4);
        var states = await Task.WhenAll(list.Select(async t =>
        {
            await limit.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await tunarr.GetLibraryScanAsync(t.Source.Id, IsLocal(t.Source) ? "all" : t.Library.Id, ct).ConfigureAwait(false);
            }
            finally
            {
                limit.Release();
            }
        })).ConfigureAwait(false);

        return list.Select((t, i) => (t.Library.Id, State: states[i])).ToDictionary(x => x.Id, x => x.State, StringComparer.Ordinal);
    }

    private static bool IsLocal(MediaSource source) => source.Type == "local";
}
