using System.Globalization;
using ModelContextProtocol;
using TunarrMcp.Tunarr;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Tools;

/// <summary>
/// Channel tools take a channel as its id, number or name, since people say "channel 5". Unknown channels fail with
/// the list of real ones, so Claude can correct itself without another call.
/// </summary>
internal static class ChannelLookup
{
    public static async Task<Channel> FindAsync(TunarrClient tunarr, string channel, CancellationToken ct) =>
        Find(await tunarr.GetChannelsAsync(ct).ConfigureAwait(false), channel);

    public static Channel Find(IReadOnlyList<Channel> channels, string channel) =>
        TryFind(channels, channel)
        ?? throw new McpException($"No channel '{channel}'. Channels: " +
            string.Join(", ", channels.OrderBy(c => c.Number).Select(c => $"{c.Number} {c.Name}")) + ".");

    public static Channel? TryFind(IReadOnlyList<Channel> channels, string channel)
    {
        var trimmed = channel.Trim();
        return channels.FirstOrDefault(c => string.Equals(c.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? (int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                ? channels.FirstOrDefault(c => c.Number == number)
                : null)
            ?? channels.FirstOrDefault(c => string.Equals(c.Name.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            ?? LooseMatch(channels, trimmed);
    }

    /// <summary>
    /// People drop punctuation and spacing: "animation station jr" for "Animation Station Jr.", "sam o rama" for
    /// "Sam-O-Rama". Only letters and digits are compared, and only a single match counts.
    /// </summary>
    private static Channel? LooseMatch(IReadOnlyList<Channel> channels, string channel)
    {
        var wanted = LettersAndDigits(channel);
        if (wanted.Length == 0)
            return null;

        var matches = channels.Where(c => LettersAndDigits(c.Name) == wanted).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string LettersAndDigits(string text) =>
        string.Concat(text.Where(char.IsLetterOrDigit)).ToUpperInvariant();
}
