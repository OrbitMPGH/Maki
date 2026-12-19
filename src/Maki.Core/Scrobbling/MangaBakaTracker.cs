using Maki.Core.Configuration;
using static Maki.Core.Scrobbling.TrackerJson;

namespace Maki.Core.Scrobbling;

// MangaBaka REST tracker (per-user PAT via x-api-key) + public /v1/source/* cross-id lookup.
public class MangaBakaTracker(
    IHttpClientFactory httpClientFactory,
    IUserSettingsStore userSettings,
    IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options,
    ILogger<MangaBakaTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger)
{
    public override string Name => "mangabaka";
    public override double ScoreStep => 0.1;
    public override string Label => "MangaBaka";
    public override bool UsesOAuth => false;

    private readonly TrackerCircuit _circuit = new("MangaBaka");
    private readonly ConcurrentDictionary<int, (DateTime CheckedAt, string? Name)> _usernameCache = new();

    private static readonly Dictionary<string, ScrobbleStatus> StateToInternal = new()
    {
        ["reading"] = ScrobbleStatus.Reading,
        ["rereading"] = ScrobbleStatus.Reading,
        ["completed"] = ScrobbleStatus.Completed,
        ["plan_to_read"] = ScrobbleStatus.PlanToRead,
        ["paused"] = ScrobbleStatus.Paused,
        ["dropped"] = ScrobbleStatus.Dropped,
    };

    private static readonly Dictionary<ScrobbleStatus, string> InternalToState = new()
    {
        [ScrobbleStatus.Reading] = "reading",
        [ScrobbleStatus.Completed] = "completed",
        [ScrobbleStatus.PlanToRead] = "plan_to_read",
        [ScrobbleStatus.Paused] = "paused",
        [ScrobbleStatus.Dropped] = "dropped",
    };

    public override Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) =>
        !string.IsNullOrWhiteSpace(await ApiKeyAsync(userId, ct));

    private Task<string?> ApiKeyAsync(int userId, CancellationToken ct) =>
        userSettings.GetAsync(userId, SettingKeys.ScrobbleMangaBakaToken, ct);

    public override async Task<string?> UsernameAsync(int userId, CancellationToken ct = default)
    {
        if (await base.UsernameAsync(userId, ct) is { Length: > 0 } stored) return stored;
        if (_usernameCache.TryGetValue(userId, out var cached) && DateTime.UtcNow - cached.CheckedAt < TimeSpan.FromHours(1))
            return cached.Name;

        string? name = null;
        try
        {
            var data = await RequestAsync(userId, HttpMethod.Get, "/v1/my/profile", auth: true, ct: ct);
            var profile = GetObject(data, "data");
            name = GetString(profile, "preferred_username") ?? GetString(profile, "nickname") ?? GetString(profile, "id");
            if (name is not null)
                await Tokens.SaveAsync(new ScrobbleToken { UserId = userId, Service = Name, Username = name }, ct);
        }
        catch (TrackerException e)
        {
            Logger.LogWarning("MangaBaka profile lookup failed: {Error}", e.Message);
        }

        _usernameCache[userId] = (DateTime.UtcNow, name);
        return name;
    }

    private Task<JsonElement> RequestAsync(
        int userId, HttpMethod method, string path, bool auth = false, int[]? okStatuses = null,
        object? jsonBody = null, bool notFoundIsGone = false, CancellationToken ct = default) =>
        _circuit.RunAsync(() => RequestCoreAsync(userId, method, path, auth, okStatuses, jsonBody, notFoundIsGone, ct));

    private async Task<JsonElement> RequestCoreAsync(
        int userId, HttpMethod method, string path, bool auth, int[]? okStatuses,
        object? jsonBody, bool notFoundIsGone, CancellationToken ct)
    {
        var client = CreateClient();
        string? apiKey = null;
        if (auth)
        {
            apiKey = await ApiKeyAsync(userId, ct);
            if (string.IsNullOrWhiteSpace(apiKey))
                throw new TrackerException("MangaBaka API key is not configured");
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                var message = new HttpRequestMessage(method, $"{options.MangaBakaApiUrl}{path}");
                if (apiKey is not null) message.Headers.Add("x-api-key", apiKey);
                if (jsonBody is not null) message.Content = JsonContent.Create(jsonBody);
                response = await client.SendAsync(message, ct);
            }
            catch (HttpRequestException e)
            {
                if (attempt == 0) { await Delay(TimeSpan.FromSeconds(2), ct); continue; }
                throw new TrackerUnreachableException($"MangaBaka request failed: {e.Message}", e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TrackerUnreachableException("MangaBaka request timed out", e);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 429)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                    await Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct);
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                if (notFoundIsGone && status == 404)
                    throw new TrackerEntryNotFoundException($"MangaBaka {method} {path} not found (404)");
                if (status >= 400 && !(okStatuses ?? []).Contains(status))
                {
                    var failed = $"MangaBaka {method} {path} failed ({status}): {Truncate(body)}";
                    throw status >= 500 ? new TrackerUnreachableException(failed) : new TrackerException(failed);
                }

                if (body.Length == 0) return default;
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
        }

        throw new TrackerUnreachableException($"MangaBaka {method} {path} rate limited after retry");
    }

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default)
    {
        var series = GetObject(
            await RequestAsync(userId, HttpMethod.Get, $"/v2/series/{remoteId}", notFoundIsGone: true, ct: ct), "data");

        var lib = await RequestAsync(userId, HttpMethod.Get, $"/v1/my/library/{remoteId}", auth: true, okStatuses: [404], ct: ct);
        var entry = GetInt(lib, "status") == 200 ? GetObject(lib, "data") : default;
        var hasEntry = entry.ValueKind == JsonValueKind.Object;

        return new RemoteEntry(
            ProgressChapter: hasEntry ? ToInt(entry, "progress_chapter") ?? 0 : 0,
            ProgressVolume: hasEntry ? ToInt(entry, "progress_volume") ?? 0 : 0,
            Status: hasEntry ? StateToInternal.GetValueOrDefault(GetString(entry, "state") ?? "", ScrobbleStatus.Other) : null,
            Repeating: hasEntry && GetString(entry, "state") == "rereading",
            TotalChapters: series.ValueKind == JsonValueKind.Object ? ToInt(series, "total_chapters") : null,
            TotalVolumes: series.ValueKind == JsonValueKind.Object ? ToInt(series, "final_volume") : null,
            Title: series.ValueKind == JsonValueKind.Object ? SeriesTitles(series).FirstOrDefault() ?? "" : "",
            Score: hasEntry && ToDouble(entry, "rating") is { } r ? TrackerScore.FromHundred(r) : null);
    }

    private async Task UpsertLibraryAsync(int userId, string remoteId, object body, CancellationToken ct)
    {
        var response = await RequestAsync(userId, HttpMethod.Patch, $"/v1/my/library/{remoteId}", auth: true,
            okStatuses: [404], jsonBody: body, ct: ct);
        if (GetInt(response, "status") == 404)
            await RequestAsync(userId, HttpMethod.Post, $"/v1/my/library/{remoteId}", auth: true, jsonBody: body, ct: ct);
    }

    public override Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false)
    {
        var state = keepStatus && status == ScrobbleStatus.Reading ? "rereading" : InternalToState[status];
        object body = volume > 0
            ? new { state, progress_chapter = chapter, progress_volume = volume }
            : new { state, progress_chapter = chapter };
        return UpsertLibraryAsync(userId, remoteId, body, ct);
    }

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        UpsertLibraryAsync(userId, remoteId, new { rating = TrackerScore.Hundred(score) }, ct);

    private static IEnumerable<string> RemoteStatesFor(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => ["reading", "rereading"],
        ScrobbleStatus.Completed => ["completed"],
        ScrobbleStatus.PlanToRead => ["plan_to_read"],
        ScrobbleStatus.Paused => ["paused"],
        ScrobbleStatus.Dropped => ["dropped"],
        _ => ["considering"],
    };

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
    {
        const int pageSize = 100, maxPages = 500;
        var entries = new List<RemoteListEntry>();
        var seen = new HashSet<long>();
        foreach (var state in statuses.SelectMany(RemoteStatesFor).Distinct())
        {
            var truncated = false;
            for (var page = 1; page <= maxPages; page++)
            {
                var data = await RequestAsync(userId, HttpMethod.Get,
                    $"/v2/my/library?limit={pageSize}&page={page}&state={state}", auth: true, ct: ct);
                if (!TryArray(data, "data", out var rows)) break;

                var newIds = 0;
                foreach (var row in rows.EnumerateArray())
                {
                    var entry = GetObject(row, "entry");
                    var series = GetObject(row, "series");
                    var seriesId = (series.ValueKind == JsonValueKind.Object ? ToLong(series, "id") : null)
                                   ?? (entry.ValueKind == JsonValueKind.Object ? ToLong(entry, "series_id") : null);
                    if (seriesId is not { } id || entry.ValueKind != JsonValueKind.Object || !seen.Add(id)) continue;

                    newIds++;
                    var status = StateToInternal.GetValueOrDefault(GetString(entry, "state") ?? "", ScrobbleStatus.Other);
                    if (!statuses.Contains(status)) continue;

                    var source = GetObject(series, "source");
                    entries.Add(new RemoteListEntry(
                        id.ToString(CultureInfo.InvariantCulture),
                        status,
                        series.ValueKind == JsonValueKind.Object ? SeriesTitles(series).FirstOrDefault() ?? "" : "",
                        AniListId: SourceId(source, "anilist"),
                        MalId: SourceId(source, "my_anime_list"),
                        KitsuId: SourceId(source, "kitsu"),
                        MangaBakaId: id));
                }

                var hasNext = GetString(GetObject(data, "pagination"), "next") is not null;
                truncated = newIds > 0 && hasNext && page == maxPages;
                if (newIds == 0 || !hasNext) break;
            }

            if (truncated)
                Logger.LogWarning("MangaBaka {State} list for user {UserId} stopped at the {MaxPages}-page cap ({Count} entries); the rest of the list was not read", state, userId, maxPages, entries.Count);
        }

        return entries;
    }

    private static long? SourceId(JsonElement source, string site) =>
        GetObject(source, site) is { ValueKind: JsonValueKind.Object } entry && ToLong(entry, "id") is > 0 and { } id
            ? id
            : null;

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default)
    {
        var data = await RequestAsync(userId, HttpMethod.Get,
            $"/v2/series/match?q={Uri.EscapeDataString(title)}&limit=6", ct: ct);
        var results = new List<ScrobbleCandidate>();
        if (!TryArray(data, "data", out var items)) return results;

        foreach (var series in items.EnumerateArray())
        {
            var names = SeriesTitles(series);
            if (names.Count == 0) continue;
            var id = series.GetProperty("id").GetRawText().Trim('"');
            results.Add(new ScrobbleCandidate(id, names[0], names[1..], EntryUrl(id)));
        }

        return results;
    }

    public async Task<JsonElement?> ResolveFromSourceAsync(string source, string sourceId, CancellationToken ct = default)
    {
        JsonElement data;
        try
        {
            data = await RequestAsync(0, HttpMethod.Get, $"/v1/source/{source}/{sourceId}?with_series=true", okStatuses: [404], ct: ct);
        }
        catch (TrackerException)
        {
            return null;
        }

        if (GetInt(data, "status") != 200) return null;
        var payload = GetObject(data, "data");
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("series", out var series)) return null;
        if (series.ValueKind == JsonValueKind.Array) return series.GetArrayLength() > 0 ? series[0] : null;
        return series.ValueKind == JsonValueKind.Object ? series : null;
    }

    public override string EntryUrl(string remoteId) => $"https://mangabaka.org/{remoteId}";

    private static List<string> SeriesTitles(JsonElement series)
    {
        var names = new List<string>();
        void Add(string? n) { if (!string.IsNullOrEmpty(n) && !names.Contains(n)) names.Add(n); }

        Add(GetString(series, "title"));
        var entries = TryArray(series, "titles", out var titles)
            ? titles.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object).ToList()
            : [];
        Func<JsonElement, bool>[] order =
        [
            t => GetString(t, "language") == "en",
            t => GetString(t, "language") == "ja-Latn",
            t => t.TryGetProperty("is_primary", out var p) && p.ValueKind == JsonValueKind.True,
            _ => true,
        ];
        foreach (var pred in order)
            foreach (var t in entries.Where(pred)) Add(GetString(t, "title"));

        return names;
    }
}
