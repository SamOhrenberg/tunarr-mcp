using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

[McpServerToolType]
public sealed partial class GuideTools(TunarrClient tunarr, TimeProvider clock)
{
    private const int MaxHours = 7 * 24;
    private const int MaxAirings = 300;
    private const int MinAiringsPerChannel = 20;
    private static readonly TimeSpan FarthestFrom = TimeSpan.FromDays(366);

    [McpServerTool(Name = "get_guide", Title = "TV guide", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("""
        What's on, with real clock times in the server's local time zone: what's airing at the start time and what
        follows, for one channel or every channel. With search, only airings whose title or show contains it are
        listed, which answers "when is Bluey on next?". Times come from the channel's lineup, so they reach days
        ahead, unlike Tunarr's own guide, which only covers the next few hours. Flex gaps under 30 minutes are left
        out, as in Tunarr's guide.
        """)]
    public async Task<GuideView> GetGuide(
        [Description("Channel number, name or id. Leave out for every channel.")] string? channel = null,
        [Description("""
            Where to start, in the server's local time: "20:00" (the next time the clock reads that) or a date and
            time such as "2026-12-24T18:00". Default: now.
            """)] string? from = null,
        [Description("""
            How many hours to cover, at most 168 (a week). Default: 168 with search, 12 for one channel, 2 for every
            channel.
            """)] int? hours = null,
        [Description("Only list airings whose title or show contains this, e.g. Bluey.")] string? search = null,
        CancellationToken cancellationToken = default)
    {
        search = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var span = hours ?? (search is not null ? MaxHours : channel is not null ? 12 : 2);
        if (span is < 1 or > MaxHours)
            throw new McpException($"hours must be between 1 and {MaxHours}.");

        var now = LineupTimeline.WholeSeconds(clock.GetUtcNow());
        var start = ParseFrom(from, now);
        var end = start.AddHours(span);

        var channels = await tunarr.GetChannelsAsync(cancellationToken).ConfigureAwait(false);
        Channel[] wanted = string.IsNullOrWhiteSpace(channel)
            ? channels.OrderBy(c => c.Number).ToArray()
            : [ChannelLookup.Find(channels, channel)];
        var perChannel = Math.Max(MinAiringsPerChannel, MaxAirings / Math.Max(1, wanted.Length));

        // A whole lineup is a couple of MB; a few at a time keeps a big setup from flooding Tunarr.
        var guides = new ChannelGuide?[wanted.Length];
        await Parallel.ForEachAsync(Enumerable.Range(0, wanted.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
            async (i, ct) =>
            {
                var lineup = await tunarr.GetWholeChannelLineupAsync(wanted[i].Id, ct).ConfigureAwait(false);
                guides[i] = lineup is null ? null : GuideShape.For(wanted[i], lineup, start, end, search, perChannel, clock);
            }).ConfigureAwait(false);

        // Searching every channel lists only the ones where it airs.
        var shown = guides.OfType<ChannelGuide>()
            .Where(g => wanted.Length == 1 || search is null || g.Airings.Count > 0)
            .ToArray();
        var note = shown.Length == 0 && search is not null
            ? $"Nothing matching '{search}' airs on any channel in this window."
            : null;

        return new GuideView(now.ToLocal(clock), start.ToLocal(clock), end.ToLocal(clock), search, shown, note);
    }

    private DateTimeOffset ParseFrom(string? from, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(from))
            return now;

        var text = from.Trim();
        var zone = clock.LocalTimeZone;
        DateTimeOffset at;

        if (ClockTime().Match(text) is { Success: true } time)
        {
            var hour = int.Parse(time.Groups["h"].Value, CultureInfo.InvariantCulture);
            var minute = int.Parse(time.Groups["m"].Value, CultureInfo.InvariantCulture);
            if (hour > 23 || minute > 59)
                throw new McpException($"from '{from}' isn't a time of day.");

            var local = TimeZoneInfo.ConvertTime(now, zone);
            var today = local.Date.Add(new TimeSpan(hour, minute, 0));
            at = new DateTimeOffset(today, zone.GetUtcOffset(today));
            if (at < now)
            {
                var tomorrow = today.AddDays(1);
                at = new DateTimeOffset(tomorrow, zone.GetUtcOffset(tomorrow));
            }
        }
        else if (HasOffset().IsMatch(text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            at = exact;
        }
        else if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var plain))
        {
            var unspecified = DateTime.SpecifyKind(plain, DateTimeKind.Unspecified);
            at = new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
        }
        else
        {
            throw new McpException($"from '{from}' isn't a time: use \"20:00\" or a date and time like \"2026-12-24T18:00\".");
        }

        if ((at - now).Duration() > FarthestFrom)
            throw new McpException("from must be within a year of now.");
        return at;
    }

    [GeneratedRegex(@"^(?<h>\d{1,2}):(?<m>\d{2})$")]
    private static partial Regex ClockTime();

    [GeneratedRegex(@"(?:Z|[+-]\d{2}:?\d{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex HasOffset();
}
