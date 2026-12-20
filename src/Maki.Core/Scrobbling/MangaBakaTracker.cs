namespace Maki.Core.Scrobbling;

public class MangaBakaTracker(
    IHttpClientFactory httpClientFactory, IUserSettingsStore userSettings, IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options, ILogger<MangaBakaTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger) {
    public override string Name => "mangabaka";
    public override double ScoreStep => 0.1;
    public override string Label => "MangaBaka";
    public override bool UsesOAuth => false;
    readonly TrackerCircuit _circuit = new("MangaBaka");
    readonly ConcurrentDictionary<int, (DateTime CheckedAt, string? Name)> _usernameCache = new();
    static readonly Dictionary<string, ScrobbleStatus> StateToInternal = new() {
        ["reading"] = ScrobbleStatus.Reading, ["rereading"] = ScrobbleStatus.Reading, ["completed"] = ScrobbleStatus.Completed,
        ["plan_to_read"] = ScrobbleStatus.PlanToRead, ["paused"] = ScrobbleStatus.Paused, ["dropped"] = ScrobbleStatus.Dropped
    };
    static readonly Dictionary<ScrobbleStatus, string> InternalToState = new() {
        [ScrobbleStatus.Reading] = "reading", [ScrobbleStatus.Completed] = "completed",
        [ScrobbleStatus.PlanToRead] = "plan_to_read", [ScrobbleStatus.Paused] = "paused", [ScrobbleStatus.Dropped] = "dropped"
    };

    public override Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) => !Blank(await ApiKeyAsync(userId, ct));
    Task<string?> ApiKeyAsync(int userId, CancellationToken ct) => userSettings.GetAsync(userId, SettingKeys.ScrobbleMangaBakaToken, ct);

    public override async Task<string?> UsernameAsync(int userId, CancellationToken ct = default) {
        if (await base.UsernameAsync(userId, ct) is { Length: > 0 } stored) return stored;
        if (_usernameCache.TryGetValue(userId, out var cached) && UtcNow - cached.CheckedAt < Hours(1))
            return cached.Name;
        string? name = null;
        try {
            var profile = (await RequestAsync(userId, HttpMethod.Get, "/v1/my/profile", true, ct: ct)).Obj("data");
            name = profile.Str("preferred_username") ?? profile.Str("nickname") ?? profile.Str("id");
            if (name is not null) await Tokens.SaveAsync(new ScrobbleToken { UserId = userId, Service = Name, Username = name }, ct);
        } catch (TrackerException e) { Logger.LogWarning("MangaBaka profile lookup failed: {Error}", e.Message); }
        _usernameCache[userId] = (UtcNow, name);
        return name;
    }

    Task<JsonElement> RequestAsync(
        int userId, HttpMethod method, string path, bool auth = false, int[]? okStatuses = null,
        object? jsonBody = null, bool notFoundIsGone = false, CancellationToken ct = default) =>
        _circuit.RunAsync(() => RequestCoreAsync(userId, method, path, auth, okStatuses, jsonBody, notFoundIsGone, ct));

    async Task<JsonElement> RequestCoreAsync(
        int userId, HttpMethod method, string path, bool auth, int[]? okStatuses, object? jsonBody, bool notFoundIsGone, CancellationToken ct) {
        var client = CreateClient();
        string? apiKey = null;
        if (auth) {
            apiKey = await ApiKeyAsync(userId, ct);
            if (Blank(apiKey)) throw new TrackerException("MangaBaka API key is not configured");
        }
        for (var attempt = 0; attempt < 2; attempt++) {
            HttpResponseMessage res;
            try {
                var msg = new HttpRequestMessage(method, $"{options.MangaBakaApiUrl}{path}");
                if (apiKey is not null) msg.Headers.Add("x-api-key", apiKey);
                if (jsonBody is not null) msg.Content = JsonContent.Create(jsonBody);
                res = await client.SendAsync(msg, ct);
            } catch (HttpRequestException e) {
                if (attempt == 0) { await Delay(Secs(2), ct); continue; }
                throw new TrackerUnreachableException($"MangaBaka request failed: {e.Message}", e);
            } catch (TaskCanceledException e) when (!ct.IsCancellationRequested) {
                throw new TrackerUnreachableException("MangaBaka request timed out", e);
            }
            using (res) {
                var status = (int)res.StatusCode;
                if (status == 429) {
                    var wait = res.Headers.RetryAfter?.Delta ?? Secs(5);
                    await Delay(wait > Secs(60) ? Secs(60) : wait, ct);
                    continue;
                }
                var body = await res.Content.ReadAsStringAsync(ct);
                if (notFoundIsGone && status == 404) throw new TrackerEntryNotFoundException($"MangaBaka {method} {path} not found (404)");
                if (status >= 400 && !(okStatuses ?? []).Contains(status)) {
                    var failed = $"MangaBaka {method} {path} failed ({status}): {Truncate(body)}";
                    throw status >= 500 ? new TrackerUnreachableException(failed) : new TrackerException(failed);
                }
                return body.Length == 0 ? default : CoreJson.ParseJson(body);
            }
        }
        throw new TrackerUnreachableException($"MangaBaka {method} {path} rate limited after retry");
    }

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) {
        var series = (await RequestAsync(userId, HttpMethod.Get, $"/v2/series/{remoteId}", notFoundIsGone: true, ct: ct)).Obj("data");
        var lib = await RequestAsync(userId, HttpMethod.Get, $"/v1/my/library/{remoteId}", true, [404], ct: ct);
        var entry = lib.Int("status") == 200 ? lib.Obj("data") : default;
        var has = entry.ValueKind == JsonValueKind.Object;
        var hasSeries = series.ValueKind == JsonValueKind.Object;
        return new RemoteEntry(
            ProgressChapter: has ? entry.FlexInt("progress_chapter") ?? 0 : 0,
            ProgressVolume: has ? entry.FlexInt("progress_volume") ?? 0 : 0,
            Status: has ? StateToInternal.GetValueOrDefault(entry.Str("state") ?? "", ScrobbleStatus.Other) : null,
            Repeating: has && entry.Str("state") == "rereading",
            TotalChapters: hasSeries ? series.FlexInt("total_chapters") : null,
            TotalVolumes: hasSeries ? series.FlexInt("final_volume") : null,
            Title: hasSeries ? SeriesTitles(series).FirstOrDefault() ?? "" : "",
            Score: has && entry.FlexDbl("rating") is { } r ? TrackerScore.FromHundred(r) : null);
    }

    async Task UpsertLibraryAsync(int userId, string remoteId, object body, CancellationToken ct) {
        var res = await RequestAsync(userId, HttpMethod.Patch, $"/v1/my/library/{remoteId}", true, [404], body, ct: ct);
        if (res.Int("status") == 404) await RequestAsync(userId, HttpMethod.Post, $"/v1/my/library/{remoteId}", true, jsonBody: body, ct: ct);
    }

    public override Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) {
        var state = keepStatus && status == ScrobbleStatus.Reading ? "rereading" : InternalToState[status];
        return UpsertLibraryAsync(userId, remoteId,
            volume > 0 ? new { state, progress_chapter = chapter, progress_volume = volume } : new { state, progress_chapter = chapter }, ct);
    }

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        UpsertLibraryAsync(userId, remoteId, new { rating = TrackerScore.Hundred(score) }, ct);

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) {
        const int pageSize = 100, maxPages = 500;
        List<RemoteListEntry> entries = [];
        HashSet<long> seen = [];
        var remoteStates = statuses.SelectMany<ScrobbleStatus, string>(s => s == ScrobbleStatus.Reading ? ["reading", "rereading"] : InternalToState.TryGetValue(s, out var v) ? [v] : ["considering"]).Distinct();
        foreach (var state in remoteStates) {
            var truncated = false;
            for (var page = 1; page <= maxPages; page++) {
                var data = await RequestAsync(userId, HttpMethod.Get, $"/v2/my/library?limit={pageSize}&page={page}&state={state}", true, ct: ct);
                if (!data.TryArr("data", out var rows)) break;
                var newIds = 0;
                foreach (var row in rows.EnumerateArray()) {
                    var entry = row.Obj("entry");
                    var series = row.Obj("series");
                    var seriesId = series.FlexLong("id") ?? entry.FlexLong("series_id");
                    if (seriesId is not { } id || entry.ValueKind != JsonValueKind.Object || !seen.Add(id)) continue;
                    newIds++;
                    var status = StateToInternal.GetValueOrDefault(entry.Str("state") ?? "", ScrobbleStatus.Other);
                    if (!statuses.Contains(status)) continue;
                    var source = series.Obj("source");
                    entries.Add(new RemoteListEntry(
                        id.ToString(Inv), status, series.ValueKind == JsonValueKind.Object ? SeriesTitles(series).FirstOrDefault() ?? "" : "",
                        AniListId: SourceId(source, "anilist"), MalId: SourceId(source, "my_anime_list"), KitsuId: SourceId(source, "kitsu"), MangaBakaId: id));
                }
                var hasNext = data.Obj("pagination").Str("next") is not null;
                truncated = newIds > 0 && hasNext && page == maxPages;
                if (newIds == 0 || !hasNext) break;
            }
            if (truncated) Logger.LogWarning("MangaBaka {State} list for user {UserId} stopped at {MaxPages}-page cap ({Count} entries)", state, userId, maxPages, entries.Count);
        }
        return entries;
    }

    static long? SourceId(JsonElement source, string site) =>
        source.Obj(site) is { ValueKind: JsonValueKind.Object } e && e.FlexLong("id") is > 0 and { } id ? id : null;

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) {
        var data = await RequestAsync(userId, HttpMethod.Get, $"/v2/series/match?q={Uri.EscapeDataString(title)}&limit=6", ct: ct);
        List<ScrobbleCandidate> results = [];
        foreach (var series in data.ArrItems("data")) {
            var names = SeriesTitles(series);
            if (names.Count == 0) continue;
            var id = series.GetProperty("id").GetRawText().Trim('"');
            results.Add(new ScrobbleCandidate(id, names[0], names[1..], EntryUrl(id)));
        }
        return results;
    }

    public async Task<JsonElement?> ResolveFromSourceAsync(string source, string sourceId, CancellationToken ct = default) {
        JsonElement data;
        try { data = await RequestAsync(0, HttpMethod.Get, $"/v1/source/{source}/{sourceId}?with_series=true", okStatuses: [404], ct: ct); }
        catch (TrackerException) { return null; }
        if (data.Int("status") != 200) return null;
        return data.Obj("data").Prop("series") switch {
            { ValueKind: JsonValueKind.Array } a when a.GetArrayLength() > 0 => a[0],
            { ValueKind: JsonValueKind.Object } o => o,
            _ => null
        };
    }

    public override string EntryUrl(string remoteId) => $"https://mangabaka.org/{remoteId}";

    static List<string> SeriesTitles(JsonElement series) {
        List<string> names = [];
        void Add(string? n) { if (!Empty(n) && !names.Contains(n)) names.Add(n); }
        Add(series.Str("title"));
        var entries = series.ArrItems("titles").Where(t => t.ValueKind == JsonValueKind.Object).ToList();
        Func<JsonElement, bool>[] order = [
            t => t.Str("language") == "en", t => t.Str("language") == "ja-Latn", t => t.Bool("is_primary"), _ => true
        ];
        foreach (var pred in order)
            foreach (var t in entries.Where(pred)) Add(t.Str("title"));
        return names;
    }
}
