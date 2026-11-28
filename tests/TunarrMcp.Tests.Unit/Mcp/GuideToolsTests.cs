using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using TunarrMcp.Tests.Unit.Scheduling;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace TunarrMcp.Tests.Unit.Mcp;

/// <summary>get_guide against a stubbed Tunarr, with the clock at 09:00 in a UTC-6 zone.</summary>
public sealed class GuideToolsTests(TestAppFactory factory) : IClassFixture<TestAppFactory>, IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 15, 0, 0, TimeSpan.Zero);

    // Both channels started an hour ago, at 08:00 local.
    private const string Channels = """
        [{"id":"c2","number":2,"name":"Animation Station Jr.","duration":3600000,"programCount":2,"startTime":1795874400000,"stealth":false},
         {"id":"c3","number":3,"name":"Animation Station","duration":3600000,"programCount":1,"startTime":1795874400000,"stealth":false}]
        """;

    private const string BlueyLineup = """
        {"name":"Animation Station Jr.","number":2,"totalPrograms":2,
         "lineup":[{"type":"content","id":"p1","duration":1800000},{"type":"content","id":"p2","duration":1800000}],
         "programs":{
           "p1":{"program":{"uuid":"p1","type":"episode","title":"Magic Xylophone","episodeNumber":1,"state":"ok","show":{"title":"Bluey (2018)"},"season":{"index":1}}},
           "p2":{"program":{"uuid":"p2","type":"episode","title":"The Wheel Deal","episodeNumber":1,"state":"ok","show":{"title":"Baby Looney Tunes"},"season":{"index":1}}}}}
        """;

    private const string KorraLineup = """
        {"name":"Animation Station","number":3,"totalPrograms":1,
         "lineup":[{"type":"content","id":"k1","duration":3600000}],
         "programs":{"k1":{"program":{"uuid":"k1","type":"episode","title":"Welcome to Republic City","episodeNumber":1,"state":"ok","show":{"title":"The Legend of Korra"},"season":{"index":1}}}}}
        """;

    private readonly WireMockServer _tunarr = WireMockServer.Start();
    private WebApplicationFactory<Program>? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _tunarr.Dispose();
    }

    private async Task<McpClient> ConnectAsync()
    {
        Stub("channels", Channels);
        Stub("channels/c2/programming", BlueyLineup);
        Stub("channels/c3/programming", KorraLineup);

        _app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Tunarr:BaseUrl", _tunarr.Url + "/api/");
            b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(new FixedClock(Now, TimeSpan.FromHours(-6))));
        });
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_app.Server.BaseAddress, "/mcp") },
            _app.CreateClient(), ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private void Stub(string path, string body) =>
        _tunarr.Given(Request.Create().WithPath("/api/" + path).UsingGet())
            .RespondWith(Response.Create().WithBody(body));

    private static async Task<JsonElement> CallAsync(McpClient client, Dictionary<string, object?> arguments)
    {
        var result = await client.CallToolAsync("get_guide", arguments, cancellationToken: Ct);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.True(result.IsError != true, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    [Fact]
    public async Task Searching_every_channel_lists_only_where_it_airs_over_the_next_week()
    {
        await using var client = await ConnectAsync();

        var guide = await CallAsync(client, new() { ["search"] = "bluey" });

        Assert.Equal("2026-12-05T09:00:00-06:00", guide.GetProperty("to").GetString());
        var channel = Assert.Single(guide.GetProperty("channels").EnumerateArray());
        Assert.Equal(2, channel.GetProperty("channel").GetInt32());
        var first = channel.GetProperty("airings")[0];
        Assert.Equal("2026-11-28T09:00:00-06:00", first.GetProperty("startsAt").GetString());
        Assert.Equal("Bluey (2018)", first.GetProperty("show").GetString());
        // Once an hour is 168 in a week, but two channels share the 300-airing limit.
        Assert.Equal(150, channel.GetProperty("airings").GetArrayLength());
        Assert.StartsWith("Stopped after 150 airings; ask again from 2026-12-04T15:00", channel.GetProperty("note").GetString(), StringComparison.Ordinal);

        // The whole lineup is fetched, not a page of it.
        Assert.All(_tunarr.LogEntries.Where(e => e.RequestMessage!.Path.EndsWith("/programming", StringComparison.Ordinal)),
            e => Assert.Empty(e.RequestMessage!.Query!));
    }

    [Fact]
    public async Task A_clock_time_that_has_passed_today_means_tomorrow()
    {
        await using var client = await ConnectAsync();

        var guide = await CallAsync(client, new() { ["channel"] = "3", ["from"] = "08:00" });

        Assert.Equal("2026-11-29T08:00:00-06:00", guide.GetProperty("from").GetString());
        Assert.Equal("2026-11-29T20:00:00-06:00", guide.GetProperty("to").GetString());
        var channel = Assert.Single(guide.GetProperty("channels").EnumerateArray());
        Assert.Equal(12, channel.GetProperty("airings").GetArrayLength());
    }

    [Fact]
    public async Task A_date_without_an_offset_is_local_time()
    {
        await using var client = await ConnectAsync();

        var guide = await CallAsync(client, new() { ["channel"] = "2", ["from"] = "2026-12-24T18:15", ["hours"] = 1 });

        Assert.Equal("2026-12-24T18:15:00-06:00", guide.GetProperty("from").GetString());
        var airings = Assert.Single(guide.GetProperty("channels").EnumerateArray()).GetProperty("airings");
        Assert.Equal("2026-12-24T18:00:00-06:00", airings[0].GetProperty("startsAt").GetString()); // on at 18:15
    }

    [Theory]
    [InlineData("hours", 169, "hours must be between 1 and 168.")]
    [InlineData("from", "tonight", "from 'tonight' isn't a time")]
    [InlineData("from", "2028-01-01T00:00", "from must be within a year of now.")]
    public async Task Bad_arguments_are_explained(string name, object value, string message)
    {
        await using var client = await ConnectAsync();

        var result = await client.CallToolAsync("get_guide", new Dictionary<string, object?> { [name] = value }, cancellationToken: Ct);

        Assert.True(result.IsError);
        Assert.Contains(message, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text, StringComparison.Ordinal);
    }
}
