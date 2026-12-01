using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TunarrMcp.Tunarr.Models;

namespace TunarrMcp.Tunarr;

/// <summary>
/// Thin facade over Tunarr's REST API. The HttpClient's BaseAddress must point at the API root
/// (for example http://tunarr:8000/api/) and end with a slash; paths here are relative to it.
/// Methods are added as tools need them, with DTOs that cover only the fields the tools use.
/// </summary>
public sealed class TunarrClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Tunarr's schemas accept a missing optional field but reject null, so request bodies leave nulls out.
    private static readonly JsonSerializerOptions JsonWrite = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>GET /version</summary>
    public Task<TunarrVersion> GetVersionAsync(CancellationToken ct = default) =>
        GetAsync<TunarrVersion>("version", ct);

    /// <summary>GET /system/health. One entry per Tunarr health check, keyed by check name.</summary>
    public async Task<IReadOnlyDictionary<string, HealthCheckResult>> GetHealthAsync(CancellationToken ct = default) =>
        await GetAsync<Dictionary<string, HealthCheckResult>>("system/health", ct).ConfigureAwait(false);

    /// <summary>GET /tasks</summary>
    public async Task<IReadOnlyList<TunarrTask>> GetTasksAsync(CancellationToken ct = default) =>
        await GetAsync<List<TunarrTask>>("tasks", ct).ConfigureAwait(false);

    /// <summary>
    /// POST /tasks/:id/run?background=true: Tunarr starts the task and answers 202 straight away. A task that takes
    /// arguments rejects a run without them, so <paramref name="args"/> are sent when given (the ones its schedule
    /// uses) and no body otherwise, as tasks without arguments require.
    /// </summary>
    public async Task RunTaskAsync(string taskId, JsonNode? args, CancellationToken ct = default)
    {
        var path = $"tasks/{Uri.EscapeDataString(taskId)}/run?background=true";
        using var content = args is null ? null : JsonContent.Create(args, options: JsonWrite);
        using var response = await http.PostAsync(new Uri(path, UriKind.Relative), content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Post, path, ct).ConfigureAwait(false);
    }

    /// <summary>GET /guide/status</summary>
    public Task<GuideStatus> GetGuideStatusAsync(CancellationToken ct = default) =>
        GetAsync<GuideStatus>("guide/status", ct);

    /// <summary>GET /channels</summary>
    public async Task<IReadOnlyList<Channel>> GetChannelsAsync(CancellationToken ct = default) =>
        await GetAsync<List<Channel>>("channels", ct).ConfigureAwait(false);

    /// <summary>GET /channels/:id: one channel, with the settings the list leaves out. Null when there's no such channel.</summary>
    public Task<Channel?> GetChannelAsync(string channelId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<Channel>($"channels/{Uri.EscapeDataString(channelId)}", ct);

    /// <summary>
    /// Sets a channel's own filler to exactly these lists. POST /channels/bulk/fillers with mode replace does that
    /// and touches nothing else, but needs at least one list. Clearing goes through PUT /channels/:id instead, which
    /// saves the whole channel: it's sent back as read, without startTime (Tunarr would round it to the minute,
    /// shifting the lineup) or onDemand (re-sending it resets on-demand state). Tunarr replaces subtitle preferences
    /// and filler on every PUT, so the ones read go back too, and filler goes as an empty list.
    /// </summary>
    public async Task SetChannelFillerAsync(string channelId, IReadOnlyList<ChannelFiller> filler, CancellationToken ct = default)
    {
        if (filler.Count > 0)
        {
            await PostAsync<JsonObject, JsonObject>("channels/bulk/fillers", new JsonObject
            {
                ["channelIds"] = new JsonArray(channelId),
                ["fillers"] = new JsonArray(filler.Select(f => (JsonNode)new JsonObject
                {
                    ["fillerShowId"] = f.Id,
                    ["weight"] = f.Weight,
                    ["cooldownSeconds"] = f.CooldownSeconds,
                }).ToArray()),
                ["mode"] = "replace",
            }, ct).ConfigureAwait(false);
            return;
        }

        var path = $"channels/{Uri.EscapeDataString(channelId)}";
        using var read = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(read, HttpMethod.Get, path, ct).ConfigureAwait(false);
        var channel = JsonNode.Parse(await read.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)) as JsonObject
            ?? throw new TunarrApiException(HttpMethod.Get, path, read.StatusCode, "The response isn't a channel.");

        var body = new JsonObject();
        foreach (var field in ChannelPutFields)
        {
            if (channel[field] is { } value)
                body[field] = value.DeepClone();
        }
        body["fillerCollections"] = new JsonArray();

        using var content = JsonContent.Create(body, options: JsonWrite);
        using var response = await http.PutAsync(new Uri(path, UriKind.Relative), content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Put, path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What <see cref="SetChannelFillerAsync"/> sends back of a channel: the fields PUT /channels/:id requires, plus
    /// the ones it would reset when left out. Anything else left out is kept as it is.
    /// </summary>
    private static readonly string[] ChannelPutFields =
    [
        "id", "number", "name", "duration", "groupTitle", "icon", "offline", "stealth", "streamMode", "transcodeConfigId",
        "subtitlesEnabled", "disableFillerOverlay", "guideMinimumDuration", "subtitlePreferences",
        "useEtvNext", // defaults to false when left out
    ];

    /// <summary>GET /channels/:id/schedule. Null when the channel has no slot schedule.</summary>
    public Task<ChannelScheduleResponse?> GetChannelScheduleAsync(string channelId, CancellationToken ct = default) =>
        GetOptionalAsync<ChannelScheduleResponse>($"channels/{Uri.EscapeDataString(channelId)}/schedule", ct);

    /// <summary>GET /channels/:id/programming. A page of the lineup; null when there's no such channel.</summary>
    public Task<ChannelLineup?> GetChannelLineupAsync(string channelId, int offset, int limit, CancellationToken ct = default) =>
        GetOrNotFoundAsync<ChannelLineup>(
            $"channels/{Uri.EscapeDataString(channelId)}/programming?offset={offset}&limit={limit}", ct);

    /// <summary>
    /// GET /channels/:id/programming, whole: every lineup item with its program's details. A couple of MB for a
    /// channel with weeks of lineup. Null when there's no such channel.
    /// </summary>
    public Task<ChannelLineup?> GetWholeChannelLineupAsync(string channelId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<ChannelLineup>($"channels/{Uri.EscapeDataString(channelId)}/programming", ct);

    /// <summary>
    /// GET /channels/:id/programming, whole: just the lineup items, as Tunarr's JSON. They're the same shape
    /// <see cref="ReplaceLineupAsync"/> sends back, so this is what a snapshot stores.
    /// </summary>
    public async Task<string> GetLineupItemsJsonAsync(string channelId, CancellationToken ct = default)
    {
        var path = $"channels/{Uri.EscapeDataString(channelId)}/programming";
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Get, path, ct).ConfigureAwait(false);

        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
        return json.RootElement.TryGetProperty("lineup", out var lineup) && lineup.ValueKind == JsonValueKind.Array
            ? lineup.GetRawText()
            : throw new TunarrApiException(HttpMethod.Get, path, response.StatusCode, "The response has no lineup.");
    }

    /// <summary>
    /// GET /channels/:id/programming, whole, read once two ways: the lineup with its programs' details, and its
    /// items as Tunarr's JSON, for a snapshot and to send back edited with <see cref="ReplaceLineupAsync"/>.
    /// ItemsJson's array lines up with Lineup.Lineup, item for item.
    /// </summary>
    public async Task<(ChannelLineup Lineup, string ItemsJson)> GetLineupWithItemsJsonAsync(string channelId, CancellationToken ct = default)
    {
        var path = $"channels/{Uri.EscapeDataString(channelId)}/programming";
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Get, path, ct).ConfigureAwait(false);

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        using var json = JsonDocument.Parse(body);
        if (!json.RootElement.TryGetProperty("lineup", out var items) || items.ValueKind != JsonValueKind.Array)
            throw new TunarrApiException(HttpMethod.Get, path, response.StatusCode, "The response has no lineup.");

        return (json.RootElement.Deserialize<ChannelLineup>(Json)!, items.GetRawText());
    }

    /// <summary>
    /// POST /channels/:id/programming, manual, append: adds programs at the end of the lineup, like "Add media" in
    /// Tunarr's UI. The programs need their real durations (from <see cref="GetProgramAsync"/>).
    /// </summary>
    public Task<SavedLineup> AppendToLineupAsync(string channelId, IReadOnlyList<ProgramDetails> programs, CancellationToken ct = default)
    {
        var lineup = new JsonArray(programs
            .Select(p => (JsonNode)new JsonObject { ["type"] = "content", ["id"] = p.Uuid, ["duration"] = p.Duration })
            .ToArray());
        return SaveManualLineupAsync(channelId, lineup, append: true, ct);
    }

    /// <summary>POST /channels/:id/programming, manual: replaces the lineup with items from <see cref="GetLineupItemsJsonAsync"/>.</summary>
    public Task<SavedLineup> ReplaceLineupAsync(string channelId, string lineupItemsJson, CancellationToken ct = default) =>
        SaveManualLineupAsync(channelId, JsonNode.Parse(lineupItemsJson)!.AsArray(), append: false, ct);

    private async Task<SavedLineup> SaveManualLineupAsync(string channelId, JsonArray lineup, bool append, CancellationToken ct)
    {
        var body = new JsonObject { ["type"] = "manual", ["lineup"] = lineup, ["append"] = append };
        return await PostAsync<JsonObject, SavedLineup>($"channels/{Uri.EscapeDataString(channelId)}/programming", body, ct)
            .ConfigureAwait(false);
    }

    /// <summary>GET /programs/:id. Null for anything that isn't a playable program (shows and seasons included).</summary>
    public Task<ProgramDetails?> GetProgramAsync(string programId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<ProgramDetails>($"programs/{Uri.EscapeDataString(programId)}", ct);

    /// <summary>
    /// GET /channels/:id/schedule, as Tunarr's JSON: the schedule object, or null without one. Tunarr embeds the
    /// things slots refer to (show, customShow, ...) for display; <see cref="StripSlotDisplayFields"/> removes them.
    /// </summary>
    public async Task<JsonObject?> GetChannelScheduleJsonAsync(string channelId, CancellationToken ct = default)
    {
        var path = $"channels/{Uri.EscapeDataString(channelId)}/schedule";
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Get, path, ct).ConfigureAwait(false);

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return body.Length == 0 ? null : JsonNode.Parse(body)?["schedule"] as JsonObject;
    }

    /// <summary>The display-only fields GET /channels/:id/schedule adds to each slot.</summary>
    public static readonly IReadOnlySet<string> SlotDisplayFields = new HashSet<string>(StringComparer.Ordinal)
    {
        "show", "customShow", "fillerList", "smartCollection", "channel", "missingShow", "isMissing",
    };

    /// <summary>A copy of a slot as read, without the fields Tunarr adds for display, ready to save again.</summary>
    public static JsonObject StripSlotDisplayFields(JsonObject slot)
    {
        var copy = (JsonObject)slot.DeepClone();
        foreach (var field in SlotDisplayFields)
            copy.Remove(field);
        return copy;
    }

    /// <summary>A copy of a schedule as read, with every slot stripped of its display fields, ready to save again.</summary>
    public static JsonObject StripScheduleDisplayFields(JsonObject schedule)
    {
        var copy = (JsonObject)schedule.DeepClone();
        if (copy["slots"] is JsonArray slots)
            copy["slots"] = new JsonArray(slots.OfType<JsonObject>().Select(s => (JsonNode)StripSlotDisplayFields(s)).ToArray());
        return copy;
    }

    /// <summary>
    /// POST /channels/:id/schedule-time-slots or /schedule-slots (by the schedule's type): generates the lineup a
    /// schedule would produce, without saving anything. Tunarr rejects invalid schedules with a 400 and a reason.
    /// </summary>
    public Task<SchedulePreview> PreviewScheduleAsync(string channelId, JsonObject schedule, CancellationToken ct = default)
    {
        var route = (string?)schedule["type"] == "time" ? "schedule-time-slots" : "schedule-slots";
        return PostAsync<JsonObject, SchedulePreview>($"channels/{Uri.EscapeDataString(channelId)}/{route}",
            new JsonObject { ["schedule"] = schedule.DeepClone() }, ct);
    }

    /// <summary>
    /// POST /channels/:id/programming with a time or random schedule: saves the schedule and replaces the lineup with
    /// one Tunarr generates from it. Slots pull their content from the library themselves, so no program pool is sent.
    /// </summary>
    public Task<SavedLineup> SaveScheduleAsync(string channelId, JsonObject schedule, CancellationToken ct = default) =>
        PostAsync<JsonObject, SavedLineup>($"channels/{Uri.EscapeDataString(channelId)}/programming", new JsonObject
        {
            ["type"] = (string?)schedule["type"],
            ["programs"] = new JsonArray(),
            ["schedule"] = schedule.DeepClone(),
        }, ct);

    /// <summary>DELETE /channels/:id/schedule: the channel keeps its lineup and becomes programmed by hand.</summary>
    public async Task DeleteChannelScheduleAsync(string channelId, CancellationToken ct = default)
    {
        var path = $"channels/{Uri.EscapeDataString(channelId)}/schedule";
        using var response = await http.DeleteAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Delete, path, ct).ConfigureAwait(false);
    }

    /// <summary>GET /media-sources</summary>
    public async Task<IReadOnlyList<MediaSource>> GetMediaSourcesAsync(CancellationToken ct = default) =>
        await GetAsync<List<MediaSource>>("media-sources", ct).ConfigureAwait(false);

    /// <summary>GET /media-sources/:id/:libraryId/status: whether a scan of the library is queued or running.</summary>
    public Task<ScanProgress?> GetLibraryScanAsync(string mediaSourceId, string libraryId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<ScanProgress>($"media-sources/{Uri.EscapeDataString(mediaSourceId)}/{Uri.EscapeDataString(libraryId)}/status", ct);

    /// <summary>
    /// POST /media-sources/:id/libraries/:libraryId/scan: queues a scan and answers 202. A normal scan skips items
    /// the media server reports unchanged; <paramref name="full"/> (forceScan) re-reads every one. Tunarr also answers
    /// 202 when it doesn't queue the scan (one is already running, or the library is unavailable), so check first.
    /// </summary>
    public async Task ScanLibraryAsync(string mediaSourceId, string libraryId, bool full, CancellationToken ct = default)
    {
        var path = $"media-sources/{Uri.EscapeDataString(mediaSourceId)}/libraries/{Uri.EscapeDataString(libraryId)}/scan" +
                   (full ? "?forceScan=true" : "");
        using var response = await http.PostAsync(new Uri(path, UriKind.Relative), content: null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Post, path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// POST /media-sources/:id/scan: queues a scan of the source's enabled libraries. Local sources can only be scanned
    /// this way, as a whole.
    /// </summary>
    public async Task ScanMediaSourceAsync(string mediaSourceId, bool full, CancellationToken ct = default)
    {
        var path = $"media-sources/{Uri.EscapeDataString(mediaSourceId)}/scan" + (full ? "?forceScan=true" : "");
        using var response = await http.PostAsync(new Uri(path, UriKind.Relative), content: null, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Post, path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// POST /programs/search (read-only). Text queries match titles only and rank by relevance: Tunarr's defaults
    /// search every field, summaries included, and sort by title, so "bluey" would return Black Mirror on page one.
    /// </summary>
    public Task<ProgramSearchResult> SearchProgramsAsync(LibrarySearch search, CancellationToken ct = default)
    {
        var hasQuery = !string.IsNullOrWhiteSpace(search.Query);

        var filters = new List<SearchFilter>();
        if (search.Types.Count > 0)
            filters.Add(Facet("type", search.Types));
        if (!string.IsNullOrWhiteSpace(search.Genre))
            filters.Add(Facet("genres.name", [search.Genre]));

        var request = new ProgramSearchRequest(
            new ProgramSearchQuery(
                hasQuery ? search.Query : null,
                hasQuery ? ["title"] : null,
                filters.Count switch { 0 => null, 1 => filters[0], _ => new SearchFilterOperator("and", filters) },
                hasQuery ? [] : null), // empty: relevance order; null: Tunarr's title order, fine for browsing
            search.MediaSourceId,
            // Tunarr pages text queries from 1 and browsing from 0, and a text query always returns 20 per page.
            Page: hasQuery ? search.Page : search.Page - 1,
            Limit: SearchPageSize,
            ExpandParents: true);

        return PostAsync<ProgramSearchRequest, ProgramSearchResult>("programs/search", request, ct);

        static SearchFilterValue Facet(string key, IReadOnlyList<string> values) =>
            new(new SearchFieldSpec(key, "faceted_string", "in", values));
    }

    /// <summary>Results per search page. Tunarr ignores the requested limit for text queries and returns 20.</summary>
    public const int SearchPageSize = 20;

    /// <summary>GET /program_groupings/:id. A show with its seasons; null when there's no grouping with that id.</summary>
    public Task<Show?> GetShowAsync(string showId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<Show>($"program_groupings/{Uri.EscapeDataString(showId)}", ct);

    /// <summary>GET /programs/:id/children for a season: its episodes.</summary>
    public Task<SeasonChildren> GetSeasonEpisodesAsync(string seasonId, CancellationToken ct = default) =>
        GetAsync<SeasonChildren>($"programs/{Uri.EscapeDataString(seasonId)}/children", ct);

    /// <summary>GET /custom-shows</summary>
    public async Task<IReadOnlyList<CustomShow>> GetCustomShowsAsync(CancellationToken ct = default) =>
        await GetAsync<List<CustomShow>>("custom-shows", ct).ConfigureAwait(false);

    /// <summary>GET /custom-shows/:id. Null when there's no such custom show.</summary>
    public Task<CustomShow?> GetCustomShowAsync(string customShowId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<CustomShow>($"custom-shows/{Uri.EscapeDataString(customShowId)}", ct);

    /// <summary>
    /// GET /custom-shows/:id/programs: the custom show's programs, in order. Empty, not 404, for an unknown id.
    /// </summary>
    public async Task<IReadOnlyList<CustomShowItem>> GetCustomShowProgramsAsync(string customShowId, CancellationToken ct = default) =>
        await GetAsync<List<CustomShowItem>>($"custom-shows/{Uri.EscapeDataString(customShowId)}/programs", ct).ConfigureAwait(false);

    /// <summary>POST /custom-shows: a new custom show holding these programs, in order. Durations are in ms.</summary>
    public Task<CustomShow> CreateCustomShowAsync(string name, IReadOnlyList<CustomShowEntry> programs, CancellationToken ct = default) =>
        PostAsync<JsonObject, CustomShow>("custom-shows", new JsonObject
        {
            ["name"] = name,
            ["programs"] = CustomShowPrograms(programs),
            // Required, though nullable: a show synced from a media server playlist would set them.
            ["syncMediaSourceId"] = null,
            ["syncMediaSourceType"] = null,
            ["syncExternalPlaylistId"] = null,
        }, ct);

    /// <summary>
    /// PUT /custom-shows/:id: renames it and replaces its programs. Sync stays off, since a synced show would
    /// overwrite the programs from its playlist; the stream selection profile is sent back unchanged.
    /// </summary>
    public async Task UpdateCustomShowAsync(string customShowId, string name, IReadOnlyList<CustomShowEntry> programs,
        string? streamSelectionProfileId, CancellationToken ct = default)
    {
        var path = $"custom-shows/{Uri.EscapeDataString(customShowId)}";
        var body = new JsonObject
        {
            ["name"] = name,
            ["programs"] = CustomShowPrograms(programs),
            ["enableSync"] = false,
        };
        if (streamSelectionProfileId is not null)
            body["streamSelectionProfileId"] = streamSelectionProfileId;

        using var content = JsonContent.Create(body, options: JsonWrite);
        using var response = await http.PutAsync(new Uri(path, UriKind.Relative), content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Put, path, ct).ConfigureAwait(false);
    }

    /// <summary>DELETE /custom-shows/:id. False when it was already gone.</summary>
    public async Task<bool> DeleteCustomShowAsync(string customShowId, CancellationToken ct = default)
    {
        var path = $"custom-shows/{Uri.EscapeDataString(customShowId)}";
        using var response = await http.DeleteAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        await EnsureSuccessAsync(response, HttpMethod.Delete, path, ct).ConfigureAwait(false);
        return true;
    }

    private static JsonArray CustomShowPrograms(IReadOnlyList<CustomShowEntry> programs) =>
        new(programs.Select(p => (JsonNode)new JsonObject { ["type"] = "content", ["id"] = p.Id, ["duration"] = p.Duration }).ToArray());

    /// <summary>GET /filler-lists</summary>
    public async Task<IReadOnlyList<FillerList>> GetFillerListsAsync(CancellationToken ct = default) =>
        await GetAsync<List<FillerList>>("filler-lists", ct).ConfigureAwait(false);

    /// <summary>GET /filler-lists/:id. Null when there's no such filler list.</summary>
    public Task<FillerList?> GetFillerListAsync(string fillerListId, CancellationToken ct = default) =>
        GetOrNotFoundAsync<FillerList>($"filler-lists/{Uri.EscapeDataString(fillerListId)}", ct);

    /// <summary>
    /// GET /filler-lists/:id/programs: the programs in a filler list, each in full. A filler list holds a program
    /// at most once, and its order doesn't matter: filler is picked at random.
    /// </summary>
    public async Task<IReadOnlyList<ProgramRecord>> GetFillerListProgramsAsync(string fillerListId, CancellationToken ct = default)
    {
        var path = $"filler-lists/{Uri.EscapeDataString(fillerListId)}/programs";
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Get, path, ct).ConfigureAwait(false);

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var items = JsonNode.Parse(body) as JsonArray
            ?? throw new TunarrApiException(HttpMethod.Get, path, response.StatusCode, "The response isn't a list.");

        return [.. items.OfType<JsonObject>().Select(item =>
        {
            var program = item["program"] as JsonObject
                ?? throw new TunarrApiException(HttpMethod.Get, path, response.StatusCode, "A filler item has no program.");
            item.Remove("program"); // detach, so the record can go into a request body
            return Record(program);
        })];
    }

    /// <summary>GET /programs/:id, whole, for a filler list write. Null for anything that isn't a playable program.</summary>
    public async Task<ProgramRecord?> GetProgramRecordAsync(string programId, CancellationToken ct = default)
    {
        var path = $"programs/{Uri.EscapeDataString(programId)}";
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, HttpMethod.Get, path, ct).ConfigureAwait(false);

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return body.Length == 0 || JsonNode.Parse(body) is not JsonObject program ? null : Record(program);
    }

    /// <summary>POST /filler-lists: a new filler list holding these programs. Returns its id.</summary>
    public async Task<string> CreateFillerListAsync(string name, IReadOnlyList<ProgramRecord> programs, CancellationToken ct = default)
    {
        var created = await PostAsync<JsonObject, JsonObject>("filler-lists", new JsonObject
        {
            ["name"] = name,
            ["programs"] = FillerPrograms(programs),
        }, ct).ConfigureAwait(false);

        return (string?)created["id"] ?? throw new TunarrApiException(HttpMethod.Post, "filler-lists", HttpStatusCode.Created, "No id in the response.");
    }

    /// <summary>
    /// PUT /filler-lists/:id: renames it and replaces its programs. The stream selection profile is left out, which
    /// keeps it as it is.
    /// </summary>
    public async Task UpdateFillerListAsync(string fillerListId, string name, IReadOnlyList<ProgramRecord> programs, CancellationToken ct = default)
    {
        var path = $"filler-lists/{Uri.EscapeDataString(fillerListId)}";
        using var content = JsonContent.Create(new JsonObject { ["name"] = name, ["programs"] = FillerPrograms(programs) }, options: JsonWrite);
        using var response = await http.PutAsync(new Uri(path, UriKind.Relative), content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Put, path, ct).ConfigureAwait(false);
    }

    /// <summary>DELETE /filler-lists/:id. Tunarr also takes it off any channel that had it as channel filler. False when it was already gone.</summary>
    public async Task<bool> DeleteFillerListAsync(string fillerListId, CancellationToken ct = default)
    {
        var path = $"filler-lists/{Uri.EscapeDataString(fillerListId)}";
        using var response = await http.DeleteAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        await EnsureSuccessAsync(response, HttpMethod.Delete, path, ct).ConfigureAwait(false);
        return true;
    }

    // Unlike custom shows, Tunarr wants each filler program's whole record alongside its id.
    private static JsonArray FillerPrograms(IReadOnlyList<ProgramRecord> programs) =>
        new(programs.Select(p => (JsonNode)new JsonObject
        {
            ["type"] = "content",
            ["id"] = p.Details.Uuid,
            ["duration"] = p.Details.Duration ?? 0,
            ["program"] = p.Json.DeepClone(),
        }).ToArray());

    private static ProgramRecord Record(JsonObject program) =>
        new(program.Deserialize<ProgramDetails>(Json) ?? throw new JsonException("Empty program record."), program);

    /// <summary>GET /smart_collections</summary>
    public async Task<IReadOnlyList<SmartCollection>> GetSmartCollectionsAsync(CancellationToken ct = default) =>
        await GetAsync<List<SmartCollection>>("smart_collections", ct).ConfigureAwait(false);

    private async Task<T?> GetOrNotFoundAsync<T>(string path, CancellationToken ct) where T : class
    {
        try
        {
            return await GetOptionalAsync<T>(path, ct).ConfigureAwait(false);
        }
        catch (TunarrApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken ct)
    {
        using var content = JsonContent.Create(body, options: JsonWrite);
        using var response = await http.PostAsync(new Uri(path, UriKind.Relative), content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Post, path, ct).ConfigureAwait(false);

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return (bytes.Length == 0 ? default : JsonSerializer.Deserialize<TResponse>(bytes, Json))
               ?? throw new TunarrApiException(HttpMethod.Post, path, response.StatusCode, "Tunarr returned an empty body.");
    }

    private async Task<T> GetAsync<T>(string path, CancellationToken ct) =>
        await GetOptionalAsync<T>(path, ct).ConfigureAwait(false)
        ?? throw new TunarrApiException(HttpMethod.Get, path, HttpStatusCode.OK, "Tunarr returned an empty body.");

    /// <summary>Some routes answer "nothing here" with 200 and no body rather than 404; that maps to null.</summary>
    private async Task<T?> GetOptionalAsync<T>(string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(new Uri(path, UriKind.Relative), ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, HttpMethod.Get, path, ct).ConfigureAwait(false);

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return body.Length == 0 ? default : JsonSerializer.Deserialize<T>(body, Json);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, HttpMethod method, string path, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        throw new TunarrApiException(method, path, response.StatusCode, TunarrApiException.Truncate(body));
    }
}
