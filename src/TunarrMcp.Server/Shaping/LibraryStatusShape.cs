using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Shaping;

public sealed record LibraryList(IReadOnlyList<MediaSourceLibraries> Sources);

/// <param name="Type">plex, jellyfin, emby or local.</param>
public sealed record MediaSourceLibraries(string Id, string Name, string Type, IReadOnlyList<LibraryStatus> Libraries);

/// <param name="MediaType">movies, shows, music_videos, other_videos or tracks.</param>
/// <param name="Enabled">Only enabled libraries are scanned and searchable.</param>
/// <param name="LastScanned">When its last scan finished.</param>
/// <param name="Scan">idle, queued or scanning; null for a library that isn't enabled.</param>
/// <param name="UnavailableSince">Set while the media server no longer reports the library; Tunarr won't scan it.</param>
public sealed record LibraryStatus(
    string Id,
    string Name,
    string MediaType,
    bool Enabled,
    DateTimeOffset? LastScanned,
    string? Scan,
    double? PercentComplete,
    DateTimeOffset? ScanStarted,
    DateTimeOffset? UnavailableSince);

internal static class LibraryStatusShape
{
    /// <param name="progress">Scan progress by library id, for the enabled libraries.</param>
    public static LibraryList From(IReadOnlyList<MediaSource> sources, IReadOnlyDictionary<string, ScanProgress?> progress, TimeProvider clock) =>
        new([.. sources.Select(s => new MediaSourceLibraries(s.Id, s.Name, s.Type,
            [.. s.Libraries.Select(l => Library(l, progress.GetValueOrDefault(l.Id), clock))]))]);

    private static LibraryStatus Library(MediaLibrary library, ScanProgress? progress, TimeProvider clock)
    {
        var scanning = progress?.State == "in_progress";
        return new LibraryStatus(
            library.Id,
            library.Name,
            library.MediaType,
            library.Enabled,
            Time(library.LastScannedAt, clock),
            library.Enabled ? Scan(progress) : null,
            scanning ? Math.Round(progress!.PercentComplete ?? 0, 1) : null,
            scanning ? Time(progress!.StartedAt, clock) : null,
            Time(library.UnavailableSince, clock));
    }

    /// <summary>idle, queued or scanning, in words a person would use.</summary>
    public static string Scan(ScanProgress? progress) => progress?.State switch
    {
        "in_progress" => "scanning",
        "queued" => "queued",
        _ => "idle",
    };

    public static DateTimeOffset? Time(long? epochMs, TimeProvider clock) =>
        epochMs is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocal(clock) : null;
}
