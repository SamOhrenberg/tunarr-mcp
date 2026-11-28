using TunarrMcp.Server.Shaping;
using TunarrMcp.Tests.Unit.Scheduling;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Tests.Unit.Shaping;

public sealed class GuideShapeTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeProvider Chicago = new FixedClock(Start, TimeSpan.FromHours(-6));
    private static readonly Channel Channel = new("c2", 2, "Animation Station Jr.", null, 4 * Hour, 4, Start.ToUnixTimeMilliseconds(), false, null);

    private const int Hour = 3_600_000;
    private const int Minute = 60_000;

    private static readonly Dictionary<string, LineupProgramEntry> Programs = new()
    {
        ["a"] = new(new ProgramDetails("a", "episode", "Magic Xylophone", null, 1, new SearchHitParent("s", "Bluey (2018)", null), new SearchHitParent("se", null, 1), "ok")),
        ["b"] = new(new ProgramDetails("b", "movie", "Castle in the Sky", 1986, null, null, null, "ok")),
    };

    // A four-hour loop: Bluey 0:00, a short gap 0:50, the movie 1:00, an hour of flex 3:00.
    private static readonly ChannelLineup Lineup = new("Animation Station Jr.", 2, 4,
    [
        new LineupItem("content", "a", 50 * Minute, null, null),
        new LineupItem("flex", null, 10 * Minute, null, null),
        new LineupItem("content", "b", 2 * Hour, null, null),
        new LineupItem("flex", null, Hour, null, null),
    ], Programs, null);

    private static ChannelGuide Guide(DateTimeOffset from, double hours, string? search = null, int max = 300,
        Channel? channel = null, ChannelLineup? lineup = null) =>
        GuideShape.For(channel ?? Channel, lineup ?? Lineup, from, from.AddHours(hours), search, max, Chicago);

    [Fact]
    public void Starts_with_what_is_on_and_lists_local_times_without_short_gaps()
    {
        // 9:30 is in the third loop's movie (9:00 to 11:00); the window ends at 13:30.
        var guide = Guide(Start.AddHours(9.5), hours: 4);

        Assert.Equal(["movie", "flex", "episode", "movie"], guide.Airings.Select(a => a.Type));
        Assert.Equal(Start.AddHours(9), guide.Airings[0].StartsAt);
        Assert.Equal(TimeSpan.FromHours(-6), guide.Airings[0].StartsAt.Offset);
        Assert.Equal(Start.AddHours(13), guide.Airings[3].StartsAt); // the 10-minute gap before it isn't listed
        Assert.Equal(50, guide.Airings[2].Minutes);
    }

    [Fact]
    public void Says_where_the_lineup_starts_over()
    {
        Assert.Contains("runs out at 2026-11-27T06:00", Guide(Start.AddHours(9.5), hours: 4).Note, StringComparison.Ordinal);
        Assert.Null(Guide(Start.AddHours(9.5), hours: 1).Note);
    }

    [Theory]
    [InlineData("bluey", "episode")]
    [InlineData("SKY", "movie")]
    public void Search_matches_the_title_or_the_show_ignoring_case(string search, string type)
    {
        var guide = Guide(Start, hours: 8, search);

        Assert.Equal(2, guide.Airings.Count);
        Assert.All(guide.Airings, a => Assert.Equal(type, a.Type));
    }

    [Fact]
    public void Stops_at_the_limit_and_says_where_to_continue()
    {
        var guide = Guide(Start, hours: 12, max: 2);

        Assert.Equal(2, guide.Airings.Count);
        Assert.StartsWith("Stopped after 2 airings; ask again from 2026-11-26T21:00 for more.", guide.Note, StringComparison.Ordinal);
    }

    [Fact]
    public void A_channel_that_has_not_started_lists_from_its_start()
    {
        var guide = Guide(Start.AddHours(-2), hours: 3);

        Assert.Equal(Start, guide.Airings[0].StartsAt);
        Assert.Equal("Magic Xylophone", guide.Airings[0].Title);
    }

    [Fact]
    public void Explains_an_empty_answer()
    {
        Assert.Equal("Nothing is programmed on this channel.",
            Guide(Start, hours: 1, lineup: Lineup with { Lineup = [] }).Note);
        Assert.Equal("Nothing matching 'paw patrol' airs in this window.", Guide(Start, hours: 3, "paw patrol").Note);
    }

    [Fact]
    public void Warns_that_on_demand_times_move()
    {
        var guide = Guide(Start, hours: 1, channel: Channel with { OnDemand = new ChannelOnDemand(true) });

        Assert.Contains("On demand", guide.Note, StringComparison.Ordinal);
    }
}
