using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Server.Changes;

/// <summary>What a snapshot keeps of a channel before set_channel_filler: its own filler lists, with their weights and cooldowns.</summary>
public sealed record ChannelFillerState(IReadOnlyList<ChannelFiller> Filler);

/// <summary>
/// set_channel_filler changes are channel changes like the lineup tools' (ChannelId is the channel), but Before is a
/// <see cref="ChannelFillerState"/> and AfterFingerprint is <see cref="Fingerprint"/> of the filler, not the lineup.
/// </summary>
public static class ChannelFillerChanges
{
    public const string Tool = "set_channel_filler";

    public static bool IsChannelFillerChange(ChannelChange change) => change.Tool == Tool;

    /// <summary>A hash of the filler lists, weights and cooldowns, sorted by id: their order means nothing.</summary>
    public static string Fingerprint(IEnumerable<ChannelFiller> filler)
    {
        var text = new StringBuilder("filler;");
        foreach (var f in filler.OrderBy(f => f.Id, StringComparer.Ordinal))
        {
            text.Append(f.Id).Append(':').Append(f.Weight.ToString(CultureInfo.InvariantCulture)).Append(':')
                .Append(f.CooldownSeconds.ToString(CultureInfo.InvariantCulture)).Append(';');
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}
