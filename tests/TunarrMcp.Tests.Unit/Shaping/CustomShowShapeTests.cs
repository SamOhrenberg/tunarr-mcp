using TunarrMcp.Server.Shaping;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Tests.Unit.Shaping;

public sealed class CustomShowShapeTests
{
    private const int Minute = 60_000;

    private static readonly CustomShow Show = new("cs1", "Movie Night", 3, 2, 0);

    private static readonly CustomShowItem[] Items =
    [
        // Out of order on purpose: Index decides.
        new("m2", 1, 100 * Minute, new(new ProgramDetails("m2", "movie", "Castle in the Sky", 1986, null, null, null, "missing"))),
        new("m1", 0, 86 * Minute, new(new ProgramDetails("m1", "movie", "My Neighbor Totoro", 1988, null, null, null, "ok"))),
        new("e1", 2, 8 * Minute, new(new ProgramDetails("e1", "episode", "Magic Xylophone", 2018, 1, new SearchHitParent("s", "Bluey (2018)", null), new SearchHitParent("se", null, 1), "ok"))),
    ];

    [Fact]
    public void Lists_programs_in_their_order_with_year_for_movies_only()
    {
        var detail = CustomShowShape.From(Show, Items, offset: 0, limit: 10);

        Assert.Equal(["m1", "m2", "e1"], detail.Programs.Select(p => p.Id));
        Assert.Equal(1988, detail.Programs[0].Year);
        Assert.True(detail.Programs[1].Missing);
        Assert.Null(detail.Programs[0].Missing);
        Assert.Null(detail.Programs[2].Year);
        Assert.Equal("Bluey (2018)", detail.Programs[2].Show);
        Assert.Equal(1, detail.Unschedulable);
        Assert.Equal(3.2, detail.Hours);
        Assert.Null(detail.NextOffset);
    }

    [Fact]
    public void Pages_through_the_programs()
    {
        var first = CustomShowShape.From(Show, Items, offset: 0, limit: 2);
        var last = CustomShowShape.From(Show, Items, offset: 2, limit: 2);

        Assert.Equal(2, first.NextOffset);
        Assert.Equal("e1", Assert.Single(last.Programs).Id);
        Assert.Null(last.NextOffset);
        Assert.Equal(3, last.Items);
    }
}
