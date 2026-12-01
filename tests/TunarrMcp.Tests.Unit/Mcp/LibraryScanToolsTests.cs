using System.Text.Json;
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
/// list_libraries, scan_library and run_task against a fake Tunarr with two sources that both have a TV Shows library.
/// Jellyfin's TV Shows is mid-scan, its Movies idle, its YouTube disabled and its Filler gone from Jellyfin.
/// </summary>
public sealed class LibraryScanToolsTests(TestAppFactory factory) : IClassFixture<TestAppFactory>, IAsyncDisposable
{
    private readonly WireMockServer _tunarr = WireMockServer.Start();
    private readonly List<(string Path, string? Body)> _posts = [];
    private WebApplicationFactory<Program>? _app;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
            await _app.DisposeAsync();
        _tunarr.Dispose();
    }

    private async Task<McpClient> ConnectAsync(string tasks = "[]")
    {
        _tunarr.Given(Request.Create().WithPath("/api/media-sources").UsingGet()).RespondWith(Response.Create().WithBody("""
            [{"id":"jf","name":"Jellyfin","type":"jellyfin","accessToken":"secret","libraries":[
               {"id":"jf-movies","name":"Movies","mediaType":"movies","enabled":true,"lastScannedAt":1796063409840},
               {"id":"jf-tv","name":"TV Shows","mediaType":"shows","enabled":true,"lastScannedAt":1796063608516},
               {"id":"jf-yt","name":"YouTube","mediaType":"shows","enabled":false},
               {"id":"jf-filler","name":"Filler","mediaType":"other_videos","enabled":true,"unavailableSince":1794866400196}]},
             {"id":"px","name":"Jhanflix","type":"plex","libraries":[
               {"id":"px-tv","name":"TV Shows","mediaType":"shows","enabled":true}]}]
            """));
        Status("jf", "jf-movies", """{"state":"not_scanning"}""");
        Status("jf", "jf-tv", """{"state":"in_progress","startedAt":1796063000000,"percentComplete":42.37}""");
        Status("jf", "jf-filler", """{"state":"not_scanning"}""");
        Status("px", "px-tv", """{"state":"queued"}""");
        _tunarr.Given(Request.Create().WithPath("/api/tasks").UsingGet()).RespondWith(Response.Create().WithBody(tasks));
        _tunarr.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithCallback(Post));

        _app = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Tunarr:BaseUrl", _tunarr.Url + "/api/");
            b.UseSetting("Tools:Mode", "write");
        });
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(_app.Server.BaseAddress, "/mcp") },
            _app.CreateClient(), ownsHttpClient: true);
        return await McpClient.CreateAsync(transport, cancellationToken: Ct);
    }

    private void Status(string source, string library, string body) =>
        _tunarr.Given(Request.Create().WithPath($"/api/media-sources/{source}/{library}/status").UsingGet())
            .RespondWith(Response.Create().WithBody(body));

    private ResponseMessage Post(IRequestMessage request)
    {
        lock (_posts)
            _posts.Add((request.AbsolutePath + (request.RawQuery is { Length: > 0 } q ? "?" + q.TrimStart('?') : ""), request.Body));
        return new ResponseMessage { StatusCode = 202, BodyData = new BodyData { DetectedBodyType = BodyType.None } };
    }

    private static async Task<(bool IsError, string Text)> Call(McpClient client, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(tool, args, cancellationToken: Ct);
        return (result.IsError == true, Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text);
    }

    [Fact]
    public async Task List_libraries_shows_each_librarys_scan_state_without_asking_about_disabled_ones()
    {
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "list_libraries");

        Assert.False(isError, text);
        Assert.DoesNotContain("secret", text, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(text);
        var jellyfin = json.RootElement.GetProperty("sources")[0].GetProperty("libraries");
        Assert.Equal("idle", jellyfin[0].GetProperty("scan").GetString());
        Assert.Equal("scanning", jellyfin[1].GetProperty("scan").GetString());
        Assert.Equal(42.4, jellyfin[1].GetProperty("percentComplete").GetDouble());
        Assert.False(jellyfin[2].TryGetProperty("scan", out _)); // nulls are left out
        Assert.False(jellyfin[0].TryGetProperty("percentComplete", out _));
        Assert.True(jellyfin[3].TryGetProperty("unavailableSince", out _));
        Assert.Equal("queued", json.RootElement.GetProperty("sources")[1].GetProperty("libraries")[0].GetProperty("scan").GetString());
        Assert.DoesNotContain(_tunarr.LogEntries, e => e.RequestMessage!.Path.Contains("jf-yt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scan_library_needs_the_source_for_a_name_two_sources_share_and_passes_full_on()
    {
        await using var client = await ConnectAsync();

        var ambiguous = await Call(client, "scan_library", new() { ["library"] = "tv shows" });
        var unknown = await Call(client, "scan_library", new() { ["library"] = "Anime", ["source"] = "Jellyfin" });
        var movies = await Call(client, "scan_library", new() { ["library"] = "movies", ["source"] = "jellyfin", ["full"] = true });

        Assert.True(ambiguous.IsError);
        Assert.Contains("Jellyfin and Jhanflix both have a library called TV Shows", ambiguous.Text, StringComparison.Ordinal);
        Assert.True(unknown.IsError);
        Assert.Contains("Libraries: Jellyfin: Movies, TV Shows, YouTube, Filler.", unknown.Text, StringComparison.Ordinal);
        Assert.False(movies.IsError, movies.Text);
        Assert.Contains("""{"library":"Jellyfin / Movies","outcome":"queued (full)"}""", movies.Text, StringComparison.Ordinal);
        var post = Assert.Single(_posts);
        Assert.Equal("/api/media-sources/jf/libraries/jf-movies/scan?forceScan=true", post.Path);
    }

    [Fact]
    public async Task Scanning_everything_queues_only_the_enabled_libraries_that_are_idle_and_available()
    {
        await using var client = await ConnectAsync();

        var (isError, text) = await Call(client, "scan_library");

        Assert.False(isError, text);
        using var json = JsonDocument.Parse(text);
        var outcomes = json.RootElement.GetProperty("libraries").EnumerateArray()
            .ToDictionary(o => o.GetProperty("library").GetString()!, o => o.GetProperty("outcome").GetString()!);
        Assert.Equal(new Dictionary<string, string>
        {
            ["Jellyfin / Movies"] = "queued",
            ["Jellyfin / TV Shows"] = "already scanning, 42% done",
            ["Jellyfin / Filler"] = "skipped: Jellyfin hasn't reported this library since " +
                DateTimeOffset.FromUnixTimeMilliseconds(1794866400196).ToLocalTime().ToString("yyyy-MM-dd", null),
            ["Jhanflix / TV Shows"] = "already queued",
        }, outcomes);
        Assert.Equal("/api/media-sources/jf/libraries/jf-movies/scan", Assert.Single(_posts).Path);
    }

    [Fact]
    public async Task Run_task_sends_the_schedules_arguments_or_no_body_and_refuses_running_and_unknown_tasks()
    {
        await using var client = await ConnectAsync("""
            [{"id":"UpdateXmlTvTask","name":"UpdateXmlTvTask","description":"Generates Tunarr guide data","scheduledTasks":[{"running":false,"args":{}}]},
             {"id":"BackupTask","name":"BackupTask","scheduledTasks":[]},
             {"id":"ScanLibrariesTask","name":"ScanLibrariesTask","scheduledTasks":[{"running":true}]}]
            """);

        var guide = await Call(client, "run_task", new() { ["task"] = "update xmltv" });
        var backup = await Call(client, "run_task", new() { ["task"] = "BackupTask" });
        var running = await Call(client, "run_task", new() { ["task"] = "ScanLibrariesTask" });
        var unknown = await Call(client, "run_task", new() { ["task"] = "Defrag" });

        Assert.False(guide.IsError, guide.Text);
        Assert.Contains("\"task\":\"UpdateXmlTvTask\"", guide.Text, StringComparison.Ordinal);
        Assert.False(backup.IsError, backup.Text);
        Assert.True(running.IsError);
        Assert.Contains("ScanLibrariesTask is already running", running.Text, StringComparison.Ordinal);
        Assert.True(unknown.IsError);
        Assert.Contains("Tasks: UpdateXmlTvTask, BackupTask, ScanLibrariesTask.", unknown.Text, StringComparison.Ordinal);
        Assert.Equal(
            [("/api/tasks/UpdateXmlTvTask/run?background=true", "{}"), ("/api/tasks/BackupTask/run?background=true", null)],
            _posts.Select(p => (p.Path, string.IsNullOrEmpty(p.Body) ? null : p.Body)));
    }
}
