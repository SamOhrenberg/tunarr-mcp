using ModelContextProtocol;
using TunarrMcp.Server.Tools;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Tests.Unit.Tools;

public sealed class ChannelLookupTests
{
    private static Channel Channel(string id, int number, string name) => new(id, number, name, null, 0, 0, 0, false, null);

    private static readonly Channel[] Channels =
    [
        Channel("c1", 1, "A.S. Movies"),
        Channel("c2", 2, "Animation Station Jr."),
        Channel("c3", 3, "Animation Station"),
        Channel("c5", 5, "Sam-O-Rama"),
    ];

    [Theory]
    [InlineData("c2", 2)]
    [InlineData("2", 2)]
    [InlineData(" animation station jr. ", 2)]
    [InlineData("animation station jr", 2)]
    [InlineData("Animation Station", 3)]
    [InlineData("sam o rama", 5)]
    [InlineData("AS Movies", 1)]
    public void Finds_a_channel_by_id_number_or_name(string query, int number)
    {
        Assert.Equal(number, ChannelLookup.Find(Channels, query).Number);
    }

    [Fact]
    public void An_exact_name_wins_over_a_loose_match()
    {
        Channel[] channels = [Channel("x", 7, "Sam-O-Rama"), Channel("y", 8, "Samorama")];

        Assert.Equal(8, ChannelLookup.Find(channels, "samorama").Number);
    }

    [Fact]
    public void A_loose_match_must_be_the_only_one()
    {
        Channel[] channels = [Channel("x", 7, "Sam-O-Rama"), Channel("y", 8, "Sam O'Rama")];

        Assert.Null(ChannelLookup.TryFind(channels, "sam o rama"));
        Assert.Null(ChannelLookup.TryFind(Channels, "..."));
        Assert.Contains("Channels: 1 A.S. Movies, 2 Animation Station Jr.", Assert.Throws<McpException>(() => ChannelLookup.Find(Channels, "animation")).Message,
            StringComparison.Ordinal);
    }
}
