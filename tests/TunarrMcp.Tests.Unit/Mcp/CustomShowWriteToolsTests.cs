using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using WireMock;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;

namespace TunarrMcp.Tests.Unit.Mcp;

/// <summary>
/// create_custom_show, update_custom_show and undo_last_change on custom shows, against a fake Tunarr that keeps
/// its custom shows in memory, with the change log in a temporary directory.
/// </summary>
public sealed class CustomShowWriteToolsTests(TestAppFactory factory) : IClassFixture<TestAppFactory>, IAsyncDisposable
{
    private static readonly Dictionary<string, string> Catalog = new(StringComparer.Ordinal)
    {
        ["m1"] = """{"uuid":"m1","type":"movie","title":"My Neighbor Totoro","year":1988,"duration":5160000,"state":"ok"}""",
        ["m2"] = """{"uuid":"m2","type":"movie","title":"Castle in the Sky","year":1986,"duration":7440000,"state":"ok"}""",
        ["m3"] = """{"uuid":"m3","type":"movie","title":"Ponyo","year":2008,"duration":6060000,"state":"ok"}""",
        ["gone"] = """{"uuid":"gone","type":"movie","title":"Lost","year":2001,"duration":1000,"state":"missing"}""",
    };

    private readonly WireMockServer _tunarr = WireMockServer.Start();
    private readonly string _data = Directory.CreateTempSubdirectory("tunarr-mcp-custom-shows-").FullName;
    private readonly Dictionary<string, FakeShow> _shows = new(StringComparer.Ordinal);
    private readonly List<(string Method, string Path, JsonObject? Body)> _writes = [];
    private string _channelSchedule = "";
    private WebApplicationFactory<Program>? _app;

    private sealed class FakeShow(string name, params string[] programs)
    {
        public string Name { get; set; } = name;
        public List<string> Programs { get; } = [.. programs];
    }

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
        _tunarr.Given(Request.Create().WithPath(new WildcardMatcher("/api/custom-shows*")))
            .RespondWith(Response.Create().WithCallback(CustomShowsRoute));
        _tunarr.Given(Request.Create().WithPath(new WildcardMatcher("/api/programs/*")).UsingGet())
            .RespondWith(Response.Create().WithCallback(r =>
                Catalog.TryGetValue(r.Path["/api/programs/".Length..], out var p) ? Json(200, p) : Json(404, "")));
        _tunarr.Given(Request.Create().WithPath("/api/channels").UsingGet())
            .RespondWith(Response.Create().WithBody(
                """[{"id":"c2","number":2,"name":"Animation Station Jr.","duration":0,"programCount":1,"startTime":0,"stealth":false}]"""));
        _tunarr.Given(Request.Create().WithPath("/api/channels/c2/schedule").UsingGet())
            .RespondWith(Response.Create().WithCallback(_ => Json(200, _channelSchedule)));

        _app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Tunarr:BaseUrl", _tunarr.Url + "/api/");
            b.UseSetting("Tools:Mode", "write");
            b.UseSetting("Data:Path", _data);
        });
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_app.Server.BaseAddress, "/mcp") },
            _app.CreateClient(), ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private ResponseMessage CustomShowsRoute(IRequestMessage request)
    {
        var parts = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries); // api, custom-shows, id?, programs?
        var id = parts.Length > 2 ? parts[2] : null;
        var body = request.Body is { Length: > 0 } text ? JsonNode.Parse(text)!.AsObject() : null;
        if (request.Method != "GET")
        {
            lock (_writes)
                _writes.Add((request.Method, request.Path, body));
        }

        lock (_shows)
        {
            switch (request.Method, id, parts.Length)
            {
                case ("GET", null, _):
                    return Json(200, "[" + string.Join(",", _shows.Select(s => Summary(s.Key, s.Value))) + "]");
                case ("GET", { } showId, 3):
                    return _shows.TryGetValue(showId, out var show) ? Json(200, Summary(showId, show)) : Json(404, "");
                case ("GET", { } showId, 4):
                    return Json(200, _shows.TryGetValue(showId, out var listed) ? Items(showId, listed) : "[]");
                case ("POST", null, _):
                    var created = new FakeShow((string)body!["name"]!, [.. Ids(body)]);
                    _shows["new1"] = created;
                    return Json(201, Summary("new1", created));
                case ("PUT", { } showId, 3):
                    if (!_shows.TryGetValue(showId, out var edited))
                        return Json(404, "");
                    edited.Name = (string)body!["name"]!;
                    edited.Programs.Clear();
                    edited.Programs.AddRange(Ids(body));
                    return Json(200, Summary(showId, edited));
                case ("DELETE", { } showId, 3):
                    return Json(_shows.Remove(showId) ? 200 : 404, "");
                default:
                    return Json(400, "");
            }
        }

        static IEnumerable<string> Ids(JsonObject body) => body["programs"]!.AsArray().Select(p => (string)p!["id"]!);
    }

    private static string Summary(string id, FakeShow show) =>
        $$"""{"id":"{{id}}","name":"{{show.Name}}","contentCount":{{show.Programs.Count}},"schedulableContentCount":{{show.Programs.Count}},"totalDuration":0,"isSyncing":false,"streamSelectionProfileId":null}""";

    private static string Items(string showId, FakeShow show) => "[" + string.Join(",", show.Programs.Select((p, i) =>
    {
        var duration = JsonNode.Parse(Catalog[p])!["duration"]!.GetValue<double>();
        return $$"""{"type":"custom","id":"{{p}}","customShowId":"{{showId}}","index":{{i}},"duration":{{duration}},"program":{"type":"content","id":"{{p}}","duration":{{duration}},"program":""" +
            Catalog[p] + "}}";
    })) + "]";

    private static ResponseMessage Json(int status, string body) => new()
    {
        StatusCode = status,
        BodyData = new BodyData { BodyAsString = body, DetectedBodyType = BodyType.String },
    };

    private static async Task<(bool IsError, string Text)> Call(McpClient client, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(tool, args, cancellationToken: Ct);
        return (result.IsError == true, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    private static Task<(bool IsError, string Text)> Undo(McpClient client, Dictionary<string, object?>? args = null) =>
        Call(client, "undo_last_change", args);

    private static JsonElement Parse(string text)
    {
        using var json = JsonDocument.Parse(text);
        return json.RootElement.Clone();
    }

    [Fact]
    public async Task Create_saves_the_programs_in_order_and_undo_deletes_the_show_again()
    {
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "create_custom_show",
            new() { ["name"] = " Movie Night ", ["programIds"] = new[] { "m1", "m2", "m1" } });

        Assert.False(isError, text);
        var result = Parse(text);
        Assert.Equal("new1", result.GetProperty("id").GetString());
        Assert.Equal("Movie Night", result.GetProperty("name").GetString());
        Assert.Equal(3, result.GetProperty("items").GetInt32());
        Assert.Equal(["m1", "m2", "m1"], _shows["new1"].Programs);

        var post = Assert.Single(_writes).Body!;
        Assert.Equal(5160000, post["programs"]![0]!["duration"]!.GetValue<double>());
        Assert.Equal("content", (string?)post["programs"]![0]!["type"]);
        Assert.True(post.ContainsKey("syncMediaSourceId")); // required, though null
        Assert.Null(post["syncMediaSourceId"]);

        var undo = await Undo(client, new() { ["customShow"] = "movie night" });

        Assert.False(undo.IsError, undo.Text);
        var undone = Parse(undo.Text);
        Assert.Equal("Deleted the custom show.", undone.GetProperty("note").GetString());
        Assert.False(undone.TryGetProperty("channel", out _));
        Assert.Empty(_shows);
        Assert.Equal("DELETE", _writes[^1].Method);
    }

    [Fact]
    public async Task Create_refuses_a_name_that_is_taken_and_unplayable_programs()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1");
        await using var client = await ConnectAsync();

        var taken = await Call(client, "create_custom_show", new() { ["name"] = "trcpd movies", ["programIds"] = new[] { "m2" } });
        var unplayable = await Call(client, "create_custom_show", new() { ["name"] = "New", ["programIds"] = new[] { "m2", "gone", "show1" } });

        Assert.True(taken.IsError);
        Assert.Contains("already a custom show called TRCPD Movies", taken.Text, StringComparison.Ordinal);
        Assert.True(unplayable.IsError);
        Assert.Contains("Not episodes or movies: show1", unplayable.Text, StringComparison.Ordinal);
        Assert.Contains("Can't be played", unplayable.Text, StringComparison.Ordinal);
        Assert.Empty(_writes);
    }

    [Fact]
    public async Task Update_renames_removes_and_adds_and_undo_puts_it_back()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1", "m2", "m1");
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "update_custom_show", new()
        {
            ["customShow"] = "TRCPD Movies",
            ["name"] = "TRCPD Films",
            ["remove"] = new[] { "m1" },
            ["add"] = new[] { "m3" },
        });

        Assert.False(isError, text);
        Assert.Equal(["m2", "m3"], _shows["cs1"].Programs);
        Assert.Equal("TRCPD Films", _shows["cs1"].Name);
        var result = Parse(text);
        Assert.Equal("TRCPD Movies: renamed it TRCPD Films, took out 2 programs, added Ponyo (2008)", result.GetProperty("change").GetString());
        Assert.Equal(2, result.GetProperty("items").GetInt32());
        var put = Assert.Single(_writes).Body!;
        Assert.False(put["enableSync"]!.GetValue<bool>());
        Assert.Equal(6060000, put["programs"]![1]!["duration"]!.GetValue<double>());

        var undo = await Undo(client);

        Assert.False(undo.IsError, undo.Text);
        Assert.Equal("TRCPD Movies", _shows["cs1"].Name);
        Assert.Equal(["m1", "m2", "m1"], _shows["cs1"].Programs);
        var undone = Parse(undo.Text);
        Assert.Equal("cs1", undone.GetProperty("customShowId").GetString());
        Assert.Equal(3, undone.GetProperty("totalItems").GetInt32());
        Assert.Equal(0, undone.GetProperty("moreToUndo").GetInt32());
    }

    [Fact]
    public async Task Update_replaces_the_whole_list_to_reorder()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1", "m2");
        await using var client = await ConnectAsync();

        var mixed = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["programIds"] = new[] { "m2" }, ["add"] = new[] { "m3" } });
        var (isError, text) = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["programIds"] = new[] { "m2", "m1" } });

        Assert.True(mixed.IsError);
        Assert.Contains("can't be combined", mixed.Text, StringComparison.Ordinal);
        Assert.False(isError, text);
        Assert.Equal(["m2", "m1"], _shows["cs1"].Programs);
        Assert.Contains("replaced its 2 programs with 2 programs", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Update_refuses_unknown_removals_emptying_and_no_ops_without_writing()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1");
        await using var client = await ConnectAsync();

        var unknown = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["remove"] = new[] { "m9" } });
        var empty = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["remove"] = new[] { "m1" } });
        var same = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["programIds"] = new[] { "m1" } });
        var nothing = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1" });

        Assert.Contains("Not in TRCPD Movies: m9", unknown.Text, StringComparison.Ordinal);
        Assert.Contains("would leave TRCPD Movies empty", empty.Text, StringComparison.Ordinal);
        Assert.Contains("already holds exactly that", same.Text, StringComparison.Ordinal);
        Assert.Contains("Nothing to change", nothing.Text, StringComparison.Ordinal);
        Assert.All([unknown, empty, same, nothing], r => Assert.True(r.IsError));
        Assert.Empty(_writes);
    }

    [Fact]
    public async Task Update_lists_the_channels_whose_schedules_play_the_show()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1");
        _channelSchedule = """{"schedule":{"type":"random","slots":[{"type":"custom-show","customShowId":"cs1"}]}}""";
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["add"] = new[] { "m2" } });

        Assert.False(isError, text);
        var result = Parse(text);
        Assert.Equal(["2 Animation Station Jr."], result.GetProperty("usedBy").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("next time their lineup is generated", result.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_refuses_when_the_show_changed_since_unless_forced()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1");
        await using var client = await ConnectAsync();
        await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["add"] = new[] { "m2" } });
        _shows["cs1"].Name = "Renamed in Tunarr";

        var refused = await Undo(client, new() { ["customShow"] = "cs1" });

        Assert.True(refused.IsError);
        Assert.Contains("Custom show Renamed in Tunarr changed after", refused.Text, StringComparison.Ordinal);
        Assert.Single(_writes);

        var forced = await Undo(client, new() { ["customShow"] = "cs1", ["force"] = true });
        Assert.False(forced.IsError, forced.Text);
        Assert.Equal("TRCPD Movies", _shows["cs1"].Name);
    }

    [Fact]
    public async Task Undo_wont_delete_a_created_show_that_a_schedule_plays()
    {
        await using var client = await ConnectAsync();
        await Call(client, "create_custom_show", new() { ["name"] = "Movie Night", ["programIds"] = new[] { "m1" } });
        _channelSchedule = """{"schedule":{"type":"time","slots":[{"type":"custom-show","customShowId":"new1","startTime":0}]}}""";

        var refused = await Undo(client, new() { ["force"] = true });

        Assert.True(refused.IsError);
        Assert.Contains("schedules of 2 Animation Station Jr. play it", refused.Text, StringComparison.Ordinal);
        Assert.True(_shows.ContainsKey("new1"));
    }

    [Fact]
    public async Task Undo_skips_a_change_to_a_show_deleted_in_tunarr_since()
    {
        _shows["cs1"] = new FakeShow("TRCPD Movies", "m1");
        await using var client = await ConnectAsync();
        await Call(client, "update_custom_show", new() { ["customShow"] = "cs1", ["add"] = new[] { "m2" } });
        _shows.Remove("cs1");

        var skipped = await Undo(client);
        var again = await Undo(client);

        Assert.True(skipped.IsError);
        Assert.Contains("deleted in Tunarr since", skipped.Text, StringComparison.Ordinal);
        Assert.Contains("nothing to undo", again.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_takes_one_target_at_most()
    {
        await using var client = await ConnectAsync();

        var (isError, text) = await Undo(client, new() { ["channel"] = "2", ["customShow"] = "cs1" });

        Assert.True(isError);
        Assert.Contains("Give one of channel, customShow or fillerList", text, StringComparison.Ordinal);
    }
}
