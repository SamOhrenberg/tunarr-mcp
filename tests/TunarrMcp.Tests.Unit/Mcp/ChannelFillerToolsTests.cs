using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;

namespace TunarrMcp.Tests.Unit.Mcp;

/// <summary>
/// set_channel_filler and its undo, against a fake Tunarr that keeps one channel's filler in memory, with the change
/// log in a temporary directory. Channel 99 is writable, channel 2 isn't.
/// </summary>
public sealed class ChannelFillerToolsTests(TestAppFactory factory) : IClassFixture<TestAppFactory>, IAsyncDisposable
{
    private readonly WireMockServer _tunarr = WireMockServer.Start();
    private readonly string _data = Directory.CreateTempSubdirectory("tunarr-mcp-channel-filler-").FullName;
    private readonly List<(string Method, string Path, JsonObject Body)> _writes = [];
    private JsonArray _filler = [];
    private WebApplicationFactory<Program>? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _tunarr.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_data, recursive: true);
    }

    private async Task<McpClient> ConnectAsync()
    {
        _tunarr.Given(Request.Create().WithPath("/api/channels").UsingGet()).RespondWith(Response.Create().WithBody("""
            [{"id":"c2","number":2,"name":"Animation Station Jr.","duration":0,"programCount":1,"startTime":0,"stealth":false},
             {"id":"c99","number":99,"name":"MCP Sandbox","duration":0,"programCount":1,"startTime":0,"stealth":false}]
            """));
        _tunarr.Given(Request.Create().WithPath("/api/filler-lists").UsingGet()).RespondWith(Response.Create().WithBody(
            """[{"id":"f1","name":"Toddler List","contentCount":2},{"id":"f2","name":"Toonami Filler","contentCount":5}]"""));
        _tunarr.Given(Request.Create().WithPath("/api/channels/c99")).RespondWith(Response.Create().WithCallback(Channel));
        _tunarr.Given(Request.Create().WithPath("/api/channels/bulk/fillers").UsingPost()).RespondWith(Response.Create().WithCallback(Bulk));

        _app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Tunarr:BaseUrl", _tunarr.Url + "/api/");
            b.UseSetting("Tools:Mode", "write");
            b.UseSetting("Tools:WritableChannels", "99");
            b.UseSetting("Data:Path", _data);
        });
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_app.Server.BaseAddress, "/mcp") },
            _app.CreateClient(), ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private ResponseMessage Channel(IRequestMessage request)
    {
        lock (_writes)
        {
            if (request.Method == "PUT")
            {
                var body = JsonNode.Parse(request.Body!)!.AsObject();
                _writes.Add(("PUT", request.Path, body));
                _filler = (JsonArray)body["fillerCollections"]!.DeepClone();
            }

            return Json(200, new JsonObject
            {
                ["id"] = "c99", ["number"] = 99, ["name"] = "MCP Sandbox", ["duration"] = 0, ["programCount"] = 1,
                ["startTime"] = 1764374400123, ["stealth"] = false, ["groupTitle"] = "tunarr",
                ["icon"] = new JsonObject { ["path"] = "", ["width"] = 0, ["duration"] = 0, ["position"] = "bottom-right" },
                ["offline"] = new JsonObject { ["picture"] = "", ["soundtrack"] = "", ["mode"] = "pic" },
                ["onDemand"] = new JsonObject { ["enabled"] = false }, ["streamMode"] = "hls", ["transcodeConfigId"] = "t1",
                ["subtitlesEnabled"] = true, ["disableFillerOverlay"] = false, ["guideMinimumDuration"] = 30000,
                ["useEtvNext"] = true, ["fillerRepeatCooldown"] = 30000,
                ["subtitlePreferences"] = new JsonArray(new JsonObject { ["langugeCode"] = "en", ["priority"] = 0 }),
                ["fillerCollections"] = _filler.DeepClone(),
            }.ToJsonString());
        }
    }

    private ResponseMessage Bulk(IRequestMessage request)
    {
        lock (_writes)
        {
            var body = JsonNode.Parse(request.Body!)!.AsObject();
            _writes.Add(("POST", request.Path, body));
            _filler = new JsonArray(body["fillers"]!.AsArray().Select(f => (JsonNode)new JsonObject
            {
                ["id"] = (string?)f!["fillerShowId"],
                ["weight"] = f["weight"]!.GetValue<int>(),
                ["cooldownSeconds"] = f["cooldownSeconds"]!.GetValue<int>(),
            }).ToArray());
            return Json(200, """{"channelsUpdated":1}""");
        }
    }

    private static ResponseMessage Json(int status, string body) => new()
    {
        StatusCode = status,
        BodyData = new BodyData { BodyAsString = body, DetectedBodyType = BodyType.String },
    };

    private static async Task<(bool IsError, string Text)> Call(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args, cancellationToken: Ct);
        return (result.IsError == true, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static object[] Filler(params object[] lists) => lists;

    [Fact]
    public async Task Sets_the_filler_through_the_bulk_route_keeping_current_weights_and_undo_clears_it_again()
    {
        _filler = JsonNode.Parse("""[{"id":"f1","weight":300,"cooldownSeconds":600}]""")!.AsArray();
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "set_channel_filler", new()
        {
            ["channel"] = "MCP Sandbox",
            ["fillerLists"] = Filler(new { fillerList = "toddler list" }, new { fillerList = "Toonami Filler", weight = 50, cooldownMinutes = 1.5 }),
        });

        Assert.False(isError, text);
        Assert.Contains("Channel filler: Toddler List (weight 300, 10 min cooldown), Toonami Filler (weight 50, 1.5 min cooldown) (was Toddler List",
            text, StringComparison.Ordinal);
        var bulk = Assert.Single(_writes);
        Assert.Equal("POST", bulk.Method);
        Assert.Equal("replace", (string?)bulk.Body["mode"]);
        Assert.Equal(["c99"], bulk.Body["channelIds"]!.AsArray().Select(i => (string?)i));
        Assert.Equal(90, bulk.Body["fillers"]![1]!["cooldownSeconds"]!.GetValue<int>());

        var undo = await Call(client, "undo_last_change", new() { ["channel"] = "99" });

        Assert.False(undo.IsError, undo.Text);
        Assert.Equal("""[{"id":"f1","weight":300,"cooldownSeconds":600}]""", _filler.ToJsonString());
    }

    [Fact]
    public async Task Clearing_saves_the_channel_as_read_without_the_fields_a_put_would_change()
    {
        _filler = JsonNode.Parse("""[{"id":"f1","weight":100,"cooldownSeconds":0}]""")!.AsArray();
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "set_channel_filler", new() { ["channel"] = "99", ["fillerLists"] = Array.Empty<object>() });

        Assert.False(isError, text);
        Assert.Contains("Channel filler: none (was Toddler List (weight 100))", text, StringComparison.Ordinal);
        var put = Assert.Single(_writes).Body;
        Assert.Empty(put["fillerCollections"]!.AsArray());
        Assert.False(put.ContainsKey("startTime"));     // Tunarr would round it, shifting the lineup
        Assert.False(put.ContainsKey("onDemand"));      // re-sending it resets on-demand state
        Assert.False(put.ContainsKey("programCount"));
        Assert.True(put["useEtvNext"]!.GetValue<bool>()); // defaults to false when left out
        Assert.Equal("en", (string?)put["subtitlePreferences"]![0]!["langugeCode"]);
        Assert.Equal("t1", (string?)put["transcodeConfigId"]);
    }

    [Fact]
    public async Task Refuses_read_only_channels_unknown_lists_repeats_and_no_ops_without_writing()
    {
        _filler = JsonNode.Parse("""[{"id":"f1","weight":100,"cooldownSeconds":0}]""")!.AsArray();
        await using var client = await ConnectAsync();

        var readOnly = await Call(client, "set_channel_filler", new() { ["channel"] = "2", ["fillerLists"] = Filler(new { fillerList = "f1" }) });
        var unknown = await Call(client, "set_channel_filler", new() { ["channel"] = "99", ["fillerLists"] = Filler(new { fillerList = "Holiday" }) });
        var twice = await Call(client, "set_channel_filler", new() { ["channel"] = "99", ["fillerLists"] = Filler(new { fillerList = "f2" }, new { fillerList = "toonami filler" }) });
        var weight = await Call(client, "set_channel_filler", new() { ["channel"] = "99", ["fillerLists"] = Filler(new { fillerList = "f2", weight = 0 }) });
        var same = await Call(client, "set_channel_filler", new() { ["channel"] = "99", ["fillerLists"] = Filler(new { fillerList = "Toddler List" }) });

        Assert.Contains("read-only here", readOnly.Text, StringComparison.Ordinal);
        Assert.Contains("No filler list 'Holiday'", unknown.Text, StringComparison.Ordinal);
        Assert.Contains("Filler lists: Toddler List, Toonami Filler.", unknown.Text, StringComparison.Ordinal);
        Assert.Contains("Toonami Filler is given twice", twice.Text, StringComparison.Ordinal);
        Assert.Contains("weight must be at least 1", weight.Text, StringComparison.Ordinal);
        Assert.Contains("already has exactly that filler", same.Text, StringComparison.Ordinal);
        Assert.All([readOnly, unknown, twice, weight, same], r => Assert.True(r.IsError));
        Assert.Empty(_writes);
    }

    [Fact]
    public async Task Undo_refuses_when_the_filler_changed_since_unless_forced()
    {
        await using var client = await ConnectAsync();
        await Call(client, "set_channel_filler", new() { ["channel"] = "99", ["fillerLists"] = Filler(new { fillerList = "f1" }) });
        _filler = JsonNode.Parse("""[{"id":"f2","weight":100,"cooldownSeconds":0}]""")!.AsArray();

        var refused = await Call(client, "undo_last_change", new() { ["channel"] = "99" });
        var forced = await Call(client, "undo_last_change", new() { ["channel"] = "99", ["force"] = true });

        Assert.True(refused.IsError);
        Assert.Contains("Channel 99 MCP Sandbox's filler changed after", refused.Text, StringComparison.Ordinal);
        Assert.False(forced.IsError, forced.Text);
        Assert.Empty(_filler);
        using var json = JsonDocument.Parse(forced.Text);
        Assert.Equal(99, json.RootElement.GetProperty("channel").GetInt32());
    }
}
