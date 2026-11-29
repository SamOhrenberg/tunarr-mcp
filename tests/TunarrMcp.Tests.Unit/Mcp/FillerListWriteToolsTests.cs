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
/// create_filler_list, update_filler_list and undo_last_change on filler lists, against a fake Tunarr that keeps its
/// filler lists in memory, with the change log in a temporary directory.
/// </summary>
public sealed class FillerListWriteToolsTests(TestAppFactory factory) : IClassFixture<TestAppFactory>, IAsyncDisposable
{
    // Whole records, with fields the tools never read: they must reach Tunarr untouched.
    private static readonly Dictionary<string, string> Catalog = new(StringComparer.Ordinal)
    {
        ["p1"] = """{"uuid":"p1","type":"other_video","title":"Toy Story Promo","duration":15000,"state":"ok","externalId":"x1","identifiers":[{"id":"x1","type":"jellyfin"}]}""",
        ["p2"] = """{"uuid":"p2","type":"other_video","title":"Bumper","duration":30000,"state":"ok","externalId":"x2","identifiers":[]}""",
        ["p3"] = """{"uuid":"p3","type":"music_video","title":"Theme Song","duration":60000,"state":"ok","externalId":"x3","identifiers":[]}""",
        ["gone"] = """{"uuid":"gone","type":"other_video","title":"Lost","duration":1000,"state":"missing"}""",
    };

    private readonly WireMockServer _tunarr = WireMockServer.Start();
    private readonly string _data = Directory.CreateTempSubdirectory("tunarr-mcp-filler-lists-").FullName;
    private readonly Dictionary<string, FakeList> _lists = new(StringComparer.Ordinal);
    private readonly List<(string Method, string Path, JsonObject? Body)> _writes = [];
    private string _channelFiller = "[]";
    private string _channelSchedule = "";
    private WebApplicationFactory<Program>? _app;

    private sealed class FakeList(string name, params string[] programs)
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
        _tunarr.Given(Request.Create().WithPath(new WildcardMatcher("/api/filler-lists*")))
            .RespondWith(Response.Create().WithCallback(FillerListsRoute));
        _tunarr.Given(Request.Create().WithPath(new WildcardMatcher("/api/programs/*")).UsingGet())
            .RespondWith(Response.Create().WithCallback(r =>
                Catalog.TryGetValue(r.Path["/api/programs/".Length..], out var p) ? Json(200, p) : Json(404, "")));
        _tunarr.Given(Request.Create().WithPath("/api/channels").UsingGet())
            .RespondWith(Response.Create().WithBody(
                """[{"id":"c2","number":2,"name":"Animation Station Jr.","duration":0,"programCount":1,"startTime":0,"stealth":false}]"""));
        _tunarr.Given(Request.Create().WithPath("/api/channels/c2").UsingGet())
            .RespondWith(Response.Create().WithCallback(_ => Json(200,
                $$"""{"id":"c2","number":2,"name":"Animation Station Jr.","duration":0,"programCount":1,"startTime":0,"stealth":false,"fillerCollections":{{_channelFiller}}}""")));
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

    private ResponseMessage FillerListsRoute(IRequestMessage request)
    {
        var parts = request.Path.Split('/', StringSplitOptions.RemoveEmptyEntries); // api, filler-lists, id?, programs?
        var id = parts.Length > 2 ? parts[2] : null;
        var body = request.Body is { Length: > 0 } text ? JsonNode.Parse(text)!.AsObject() : null;
        if (request.Method != "GET")
        {
            lock (_writes)
                _writes.Add((request.Method, request.Path, body));
        }

        lock (_lists)
        {
            switch (request.Method, id, parts.Length)
            {
                case ("GET", null, _):
                    return Json(200, "[" + string.Join(",", _lists.Select(l => Summary(l.Key, l.Value))) + "]");
                case ("GET", { } listId, 3):
                    return _lists.TryGetValue(listId, out var list) ? Json(200, Summary(listId, list)) : Json(404, "");
                case ("GET", { } listId, 4):
                    return Json(200, _lists.TryGetValue(listId, out var listed) ? Items(listed) : "[]");
                case ("POST", null, _):
                    _lists["new1"] = new FakeList((string)body!["name"]!, [.. Ids(body)]);
                    return Json(201, """{"id":"new1"}""");
                case ("PUT", { } listId, 3):
                    if (!_lists.TryGetValue(listId, out var edited))
                        return Json(404, "");
                    edited.Name = (string)body!["name"]!;
                    edited.Programs.Clear();
                    edited.Programs.AddRange(Ids(body));
                    return Json(200, Summary(listId, edited));
                case ("DELETE", { } listId, 3):
                    return Json(_lists.Remove(listId) ? 200 : 404, "");
                default:
                    return Json(400, "");
            }
        }

        // Tunarr's schema requires each program's record; a write without one would fail there.
        static IEnumerable<string> Ids(JsonObject body) => body["programs"]!.AsArray().Select(p =>
            (string)p!["program"]!["uuid"]! is var uuid && uuid == (string)p["id"]! ? uuid : throw new InvalidOperationException("id and record disagree"));
    }

    private static string Summary(string id, FakeList list) =>
        $$"""{"id":"{{id}}","name":"{{list.Name}}","contentCount":{{list.Programs.Count}},"streamSelectionProfileId":null}""";

    private static string Items(FakeList list) => "[" + string.Join(",", list.Programs.Select(p =>
    {
        var duration = JsonNode.Parse(Catalog[p])!["duration"]!.GetValue<double>();
        return $$"""{"type":"content","id":"{{p}}","duration":{{duration}},"program":""" + Catalog[p] + "}";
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
    public async Task Create_sends_each_program_whole_once_and_undo_deletes_the_list_again()
    {
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "create_filler_list",
            new() { ["name"] = " Promos ", ["programIds"] = new[] { "p1", "p2", "p1" } });

        Assert.False(isError, text);
        var result = Parse(text);
        Assert.Equal("new1", result.GetProperty("id").GetString());
        Assert.Equal("Promos", result.GetProperty("name").GetString());
        Assert.Equal(2, result.GetProperty("items").GetInt32());
        Assert.Equal(0.8, result.GetProperty("minutes").GetDouble());
        Assert.Equal(["p1", "p2"], _lists["new1"].Programs);

        var item = Assert.Single(_writes).Body!["programs"]![0]!;
        Assert.Equal("content", (string?)item["type"]);
        Assert.Equal(15000, item["duration"]!.GetValue<double>());
        Assert.Equal("x1", (string?)item["program"]!["identifiers"]![0]!["id"]);

        var undo = await Undo(client, new() { ["fillerList"] = "promos" });

        Assert.False(undo.IsError, undo.Text);
        var undone = Parse(undo.Text);
        Assert.Equal("Deleted the filler list.", undone.GetProperty("note").GetString());
        Assert.Equal("new1", undone.GetProperty("fillerListId").GetString());
        Assert.False(undone.TryGetProperty("customShowId", out _));
        Assert.Empty(_lists);
        Assert.Equal("DELETE", _writes[^1].Method);
    }

    [Fact]
    public async Task Create_refuses_a_name_that_is_taken_and_unplayable_programs()
    {
        _lists["f1"] = new FakeList("Toddler List", "p1");
        await using var client = await ConnectAsync();

        var taken = await Call(client, "create_filler_list", new() { ["name"] = "toddler list", ["programIds"] = new[] { "p2" } });
        var unplayable = await Call(client, "create_filler_list", new() { ["name"] = "New", ["programIds"] = new[] { "p2", "gone", "show1" } });

        Assert.True(taken.IsError);
        Assert.Contains("already a filler list called Toddler List", taken.Text, StringComparison.Ordinal);
        Assert.True(unplayable.IsError);
        Assert.Contains("show1", unplayable.Text, StringComparison.Ordinal);
        Assert.Contains("Can't be played", unplayable.Text, StringComparison.Ordinal);
        Assert.Empty(_writes);
    }

    [Fact]
    public async Task Update_renames_removes_and_adds_skipping_ones_already_in_and_undo_puts_it_back()
    {
        _lists["f1"] = new FakeList("Toddler List", "p1", "p2");
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "update_filler_list", new()
        {
            ["fillerList"] = "Toddler List",
            ["name"] = "Toddler Promos",
            ["remove"] = new[] { "p1" },
            ["add"] = new[] { "p3", "p2" },
        });

        Assert.False(isError, text);
        Assert.Equal(["p2", "p3"], _lists["f1"].Programs);
        Assert.Equal("Toddler Promos", _lists["f1"].Name);
        var result = Parse(text);
        Assert.Equal("Toddler List: renamed it Toddler Promos, took out Toy Story Promo, added Theme Song, skipped 1 already in it",
            result.GetProperty("change").GetString());
        var put = Assert.Single(_writes).Body!;
        Assert.False(put.ContainsKey("streamSelectionProfileId")); // left out keeps it

        var undo = await Undo(client);

        Assert.False(undo.IsError, undo.Text);
        Assert.Equal("Toddler List", _lists["f1"].Name);
        Assert.Equal(["p1", "p2"], _lists["f1"].Programs);
        Assert.Equal("x1", (string?)_writes[^1].Body!["programs"]![0]!["program"]!["identifiers"]![0]!["id"]);
        var undone = Parse(undo.Text);
        Assert.Equal(2, undone.GetProperty("totalItems").GetInt32());
        Assert.Equal(0, undone.GetProperty("moreToUndo").GetInt32());
    }

    [Fact]
    public async Task Update_refuses_unknown_removals_emptying_and_no_ops_without_writing()
    {
        _lists["f1"] = new FakeList("Toddler List", "p1");
        await using var client = await ConnectAsync();

        var unknown = await Call(client, "update_filler_list", new() { ["fillerList"] = "f1", ["remove"] = new[] { "p9" } });
        var empty = await Call(client, "update_filler_list", new() { ["fillerList"] = "f1", ["remove"] = new[] { "p1" } });
        var same = await Call(client, "update_filler_list", new() { ["fillerList"] = "f1", ["add"] = new[] { "p1" } });
        var both = await Call(client, "update_filler_list", new() { ["fillerList"] = "f1", ["add"] = new[] { "p2" }, ["remove"] = new[] { "p2" } });
        var nothing = await Call(client, "update_filler_list", new() { ["fillerList"] = "f1" });

        Assert.Contains("Not in Toddler List: p9", unknown.Text, StringComparison.Ordinal);
        Assert.Contains("would leave Toddler List empty", empty.Text, StringComparison.Ordinal);
        Assert.Contains("already holds exactly that", same.Text, StringComparison.Ordinal);
        Assert.Contains("Both added and taken out: p2", both.Text, StringComparison.Ordinal);
        Assert.Contains("Nothing to change", nothing.Text, StringComparison.Ordinal);
        Assert.All([unknown, empty, same, both, nothing], r => Assert.True(r.IsError));
        Assert.Empty(_writes);
    }

    [Fact]
    public async Task Update_lists_channels_that_play_it_as_channel_filler_or_in_their_schedule()
    {
        _lists["f1"] = new FakeList("Toddler List", "p1");
        _channelFiller = """[{"id":"f1","weight":100,"cooldownSeconds":0}]""";
        _channelSchedule = """{"schedule":{"type":"random","slots":[{"type":"show","showId":"s1","filler":[{"types":["post"],"fillerListId":"f1"}]}]}}""";
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "update_filler_list", new() { ["fillerList"] = "f1", ["add"] = new[] { "p2" } });

        Assert.False(isError, text);
        var result = Parse(text);
        Assert.Equal(["2 Animation Station Jr. (channel filler and schedule)"], result.GetProperty("usedBy").EnumerateArray().Select(c => c.GetString()));
        Assert.Contains("Channel filler uses the change straight away", result.GetProperty("note").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Undo_refuses_when_the_list_changed_since_unless_forced()
    {
        _lists["f1"] = new FakeList("Toddler List", "p1");
        await using var client = await ConnectAsync();
        await Call(client, "update_filler_list", new() { ["fillerList"] = "f1", ["add"] = new[] { "p2" } });
        _lists["f1"].Programs.Add("p3");

        var refused = await Undo(client, new() { ["fillerList"] = "f1" });

        Assert.True(refused.IsError);
        Assert.Contains("Filler list Toddler List changed after", refused.Text, StringComparison.Ordinal);
        Assert.Single(_writes);

        var forced = await Undo(client, new() { ["fillerList"] = "f1", ["force"] = true });
        Assert.False(forced.IsError, forced.Text);
        Assert.Equal(["p1"], _lists["f1"].Programs);
    }

    [Fact]
    public async Task Undo_wont_delete_a_created_list_that_a_channel_plays()
    {
        await using var client = await ConnectAsync();
        await Call(client, "create_filler_list", new() { ["name"] = "Promos", ["programIds"] = new[] { "p1" } });
        _channelFiller = """[{"id":"new1","weight":100,"cooldownSeconds":0}]""";

        var refused = await Undo(client, new() { ["force"] = true });

        Assert.True(refused.IsError);
        Assert.Contains("but 2 Animation Station Jr. (channel filler) plays it", refused.Text, StringComparison.Ordinal);
        Assert.True(_lists.ContainsKey("new1"));
    }
}
