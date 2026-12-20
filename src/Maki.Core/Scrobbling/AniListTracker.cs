using Maki.Core.Ratings;

namespace Maki.Core.Scrobbling;

public class AniListTracker(
    IHttpClientFactory httpClientFactory, IAppSettings settings, IScrobbleTokenStore tokens, ScrobbleTrackerOptions options,
    ILogger<AniListTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger), IAnimeListSource {
    public override string Name => "anilist";
    public override double ScoreStep => 0.1;
    public override string Label => "AniList";
    public override bool UsesOAuth => true;
    readonly TrackerCircuit _circuit = new("AniList");
    static readonly Dictionary<string, ScrobbleStatus> StatusToInternal = new() {
        ["CURRENT"] = ScrobbleStatus.Reading, ["REPEATING"] = ScrobbleStatus.Reading, ["COMPLETED"] = ScrobbleStatus.Completed,
        ["PLANNING"] = ScrobbleStatus.PlanToRead, ["PAUSED"] = ScrobbleStatus.Paused, ["DROPPED"] = ScrobbleStatus.Dropped
    };
    static readonly Dictionary<ScrobbleStatus, string> InternalToStatus = new() {
        [ScrobbleStatus.Reading] = "CURRENT", [ScrobbleStatus.Completed] = "COMPLETED", [ScrobbleStatus.PlanToRead] = "PLANNING",
        [ScrobbleStatus.Paused] = "PAUSED", [ScrobbleStatus.Dropped] = "DROPPED"
    };
    static readonly Dictionary<string, AnimeWatchStatus> AnimeStatusToInternal = new() {
        ["CURRENT"] = AnimeWatchStatus.Watching, ["REPEATING"] = AnimeWatchStatus.Watching,
        ["COMPLETED"] = AnimeWatchStatus.Completed, ["PAUSED"] = AnimeWatchStatus.OnHold, ["DROPPED"] = AnimeWatchStatus.Dropped,
        ["PLANNING"] = AnimeWatchStatus.Planning
    };

    Task<string> ClientIdAsync(CancellationToken ct) => TrimmedSettingAsync(settings, SettingKeys.ScrobbleAniListClientId, ct);
    Task<string> ClientSecretAsync(CancellationToken ct) => TrimmedSettingAsync(settings, SettingKeys.ScrobbleAniListClientSecret, ct);
    public override async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;
    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) =>
        await Tokens.GetAsync(userId, Name, ct) is { AccessToken.Length: > 0 } t && (t.ExpiresAt is null || t.ExpiresAt > UtcNow);

    public async Task<string> AuthorizeUrlAsync(string redirectUri, string state, CancellationToken ct = default) =>
        $"{options.AniListOAuthUrl}/authorize?client_id={Uri.EscapeDataString(await ClientIdAsync(ct))}" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&state={Uri.EscapeDataString(state)}";

    public async Task ExchangeCodeAsync(int userId, string code, string redirectUri, CancellationToken ct = default) {
        HttpResponseMessage res;
        try {
            res = await CreateClient().PostAsJsonAsync($"{options.AniListOAuthUrl}/token", new {
                grant_type = "authorization_code", client_id = await ClientIdAsync(ct),
                client_secret = await ClientSecretAsync(ct), redirect_uri = redirectUri, code
            }, ct);
        } catch (HttpRequestException e) { throw new TrackerException($"AniList token request failed: {e.Message}", e); }
        using var _ = res;
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new TrackerException($"AniList token exchange failed ({(int)res.StatusCode}): {Truncate(body)}");
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var token = new ScrobbleToken {
            UserId = userId, Service = Name,
            AccessToken = root.Str("access_token") ?? throw new TrackerException("AniList token exchange returned no access token"),
            RefreshToken = root.Str("refresh_token"),
            ExpiresAt = UtcNow.AddSeconds(root.Dbl("expires_in") ?? 31536000)
        };
        await Tokens.SaveAsync(token, ct);
        token.Username = (await QueryAsync(userId, "query { Viewer { id name } }", new { }, true, ct)).Obj("Viewer").Str("name");
        await Tokens.SaveAsync(token, ct);
    }

    Task<JsonElement> QueryAsync(int userId, string query, object variables, bool auth, CancellationToken ct) =>
        _circuit.RunAsync(() => QueryCoreAsync(userId, query, variables, auth, ct));

    async Task<JsonElement> QueryCoreAsync(int userId, string query, object variables, bool auth, CancellationToken ct) {
        var client = CreateClient();
        string? bearer = null;
        if (auth) {
            var token = await Tokens.GetAsync(userId, Name, ct);
            if (token is null || token.AccessToken.Length == 0) throw new TrackerException("AniList is not connected");
            bearer = token.AccessToken;
        }
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++) {
            var last = attempt == maxAttempts;
            HttpResponseMessage res;
            try {
                var msg = new HttpRequestMessage(HttpMethod.Post, options.AniListApiUrl) { Content = JsonContent.Create(new { query, variables }) };
                if (bearer is not null) msg.Headers.Authorization = new("Bearer", bearer);
                res = await client.SendAsync(msg, ct);
            } catch (HttpRequestException e) {
                if (!last) { await Delay(BackoffFor(attempt), ct); continue; }
                throw new TrackerUnreachableException($"AniList request failed: {e.Message}", e);
            } catch (TaskCanceledException e) when (!ct.IsCancellationRequested) {
                throw new TrackerUnreachableException("AniList request timed out", e);
            }
            using (res) {
                var status = (int)res.StatusCode;
                if (status == 429) {
                    var wait = res.Headers.RetryAfter?.Delta ?? Secs(10);
                    Logger.LogWarning("AniList rate limited, waiting {Wait}s", wait.TotalSeconds);
                    await Delay(wait > Secs(60) ? Secs(60) : wait, ct);
                    continue;
                }
                if (status >= 500) {
                    if (!last) { Logger.LogWarning("AniList returned {Status}; retrying ({Attempt}/{Max})", status, attempt, maxAttempts); await Delay(BackoffFor(attempt), ct); continue; }
                    throw new TrackerUnreachableException($"AniList returned {status}");
                }
                var body = await res.Content.ReadAsStringAsync(ct);
                using var json = JsonDocument.Parse(body);
                var hasErrors = json.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null;
                if (!res.IsSuccessStatusCode || hasErrors) {
                    var detail = Truncate(hasErrors ? errors.GetRawText() : body);
                    if (status == 404) throw new TrackerEntryNotFoundException($"AniList entry not found (404): {detail}");
                    throw new TrackerException($"AniList API error ({status}): {detail}");
                }
                return json.RootElement.GetProperty("data").Clone();
            }
        }
        throw new TrackerUnreachableException("AniList API rate limit persisted after retry");
    }

    static TimeSpan BackoffFor(int attempt) => Secs(2 * Pow(2, attempt - 1) * (Random.Shared.NextDouble() * 0.3 + 0.85));

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) {
        var data = await QueryAsync(userId, """
            query($id:Int){ Media(id:$id, type:MANGA){
              chapters volumes status title{ romaji english }
              mediaListEntry{ status progress progressVolumes score(format: POINT_100) } } }
            """, new { id = int.Parse(remoteId) }, true, ct);
        var media = data.Obj("Media");
        if (media.ValueKind != JsonValueKind.Object) throw new TrackerEntryNotFoundException($"AniList media {remoteId} not found");
        var entry = media.Obj("mediaListEntry");
        var hasEntry = entry.ValueKind == JsonValueKind.Object;
        var titles = media.Obj("title");
        return new RemoteEntry(
            ProgressChapter: hasEntry ? entry.Int("progress") ?? 0 : 0,
            ProgressVolume: hasEntry ? entry.Int("progressVolumes") ?? 0 : 0,
            Status: hasEntry ? StatusToInternal.GetValueOrDefault(entry.Str("status") ?? "", ScrobbleStatus.Other) : null,
            Repeating: hasEntry && entry.Str("status") == "REPEATING",
            TotalChapters: media.Int("chapters"), TotalVolumes: media.Int("volumes"),
            Title: (titles.Str("english") ?? titles.Str("romaji")) ?? "",
            Score: hasEntry && entry.Dbl("score") is { } d && RatingScale.Round(d / 10.0) is >= 1 and <= 10 and var sc ? sc : null,
            Releasing: media.Str("status") switch { "RELEASING" or "HIATUS" or "NOT_YET_RELEASED" => true, "FINISHED" or "CANCELLED" => false, _ => null });
    }

    public override async Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) {
        var vars = new Dictionary<string, object> { ["mediaId"] = int.Parse(remoteId), ["progress"] = chapter };
        if (volume > 0) vars["progressVolumes"] = volume;
        if (!keepStatus) vars["status"] = InternalToStatus[status];
        await QueryAsync(userId, keepStatus
            ? "mutation($mediaId:Int,$progress:Int,$progressVolumes:Int){ SaveMediaListEntry(mediaId:$mediaId,progress:$progress,progressVolumes:$progressVolumes){ id } }"
            : "mutation($mediaId:Int,$status:MediaListStatus,$progress:Int,$progressVolumes:Int){ SaveMediaListEntry(mediaId:$mediaId,status:$status,progress:$progress,progressVolumes:$progressVolumes){ id } }",
            vars, true, ct);
    }

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        QueryAsync(userId, "mutation($mediaId:Int,$scoreRaw:Int){ SaveMediaListEntry(mediaId:$mediaId,scoreRaw:$scoreRaw){ id } }",
            new { mediaId = int.Parse(remoteId), scoreRaw = TrackerScore.Hundred(score) }, true, ct);

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) {
        var data = await QueryAsync(userId,
            "query($q:String){ Page(perPage:6){ media(search:$q, type:MANGA){ id idMal format title{ romaji english native } synonyms } } }",
            new { q = title }, false, ct);
        List<ScrobbleCandidate> results = [];
        foreach (var m in data.Obj("Page").ArrItems("media")) {
            var titles = m.Obj("title");
            var names = new List<string?> { titles.Str("english"), titles.Str("romaji"), titles.Str("native") };
            names.AddRange(m.ArrItems("synonyms").Select(s => s.GetString()));
            var valid = names.Where(n => !Empty(n)).Cast<string>().ToList();
            if (valid.Count == 0) continue;
            var id = m.GetProperty("id").GetInt32().ToString(Inv);
            results.Add(new ScrobbleCandidate(id, valid[0], valid[1..], EntryUrl(id), Novel: m.Str("format") == "NOVEL"));
        }
        return results;
    }

    async Task<int> ViewerIdAsync(int userId, CancellationToken ct) =>
        (await QueryAsync(userId, "query { Viewer { id } }", new { }, true, ct)).Obj("Viewer").Int("id")
        ?? throw new TrackerException("AniList did not return a viewer id");

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) {
        if (statuses.Count == 0) return [];
        var viewerId = await ViewerIdAsync(userId, ct);
        const string query = """
            query($userId:Int,$chunk:Int,$statuses:[MediaListStatus]){
              MediaListCollection(userId:$userId, type:MANGA, status_in:$statuses, chunk:$chunk, perChunk:500, sort:[MEDIA_ID]){
                hasNextChunk
                lists { entries { status media { id idMal title { romaji english } } } } } }
            """;
        var remoteStatuses = statuses.SelectMany<ScrobbleStatus, string>(s => s == ScrobbleStatus.Reading ? ["CURRENT", "REPEATING"] : InternalToStatus.TryGetValue(s, out var v) ? [v] : []).Distinct().ToArray();
        List<RemoteListEntry> entries = [];
        HashSet<long> seen = [];
        const int maxChunks = 200;
        var truncated = false;
        for (var chunk = 1; chunk <= maxChunks; chunk++) {
            var col = (await QueryAsync(userId, query, new { userId = viewerId, chunk, statuses = remoteStatuses }, true, ct)).Obj("MediaListCollection");
            if (col.ValueKind != JsonValueKind.Object) break;
            foreach (var row in col.ArrItems("lists").SelectMany(l => l.ArrItems("entries"))) {
                var media = row.Obj("media");
                if (media.Int("id") is not { } mediaId || !seen.Add(mediaId)) continue;
                var status = StatusToInternal.GetValueOrDefault(row.Str("status") ?? "", ScrobbleStatus.Other);
                if (!statuses.Contains(status)) continue;
                var titles = media.Obj("title");
                entries.Add(new RemoteListEntry(mediaId.ToString(Inv), status, (titles.Str("english") ?? titles.Str("romaji")) ?? "", AniListId: mediaId, MalId: media.Int("idMal")));
            }
            if (!col.Bool("hasNextChunk")) break;
            truncated = chunk == maxChunks;
        }
        if (truncated) Logger.LogWarning("AniList manga list for user {UserId} stopped at {MaxChunks}-chunk cap ({Count} entries)", userId, maxChunks, entries.Count);
        return entries;
    }

    public async Task<string?> GetMalIdAsync(string anilistId, CancellationToken ct = default) {
        try { return (await QueryAsync(0, "query($id:Int){ Media(id:$id, type:MANGA){ idMal } }", new { id = int.Parse(anilistId) }, false, ct)).Obj("Media").Int("idMal")?.ToString(Inv); }
        catch (TrackerException) { return null; }
    }

    public override string EntryUrl(string remoteId) => $"https://anilist.co/manga/{remoteId}";

    public async Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default) {
        var viewerId = await ViewerIdAsync(userId, ct);
        const string query = """
            query($userId:Int,$page:Int){ Page(page:$page, perPage:25){
              pageInfo { hasNextPage }
              mediaList(userId:$userId, type:ANIME, sort: [MEDIA_ID]){
                score(format: POINT_10) status progress updatedAt
                media { id idMal title { romaji english } format episodes
                  startDate { year month day } endDate { year month day }
                  relations { edges { relationType node { id idMal type format } } } } } } }
            """;
        const int maxPages = 200;
        List<AnimeListEntry> entries = [];
        HashSet<long> seen = [];
        var truncated = false;
        for (var page = 1; page <= maxPages; page++) {
            var pageNode = (await QueryAsync(userId, query, new { userId = viewerId, page }, true, ct)).Obj("Page");
            if (pageNode.ValueKind != JsonValueKind.Object) break;
            foreach (var row in pageNode.ArrItems("mediaList"))
                if (ReadAnimeRow(row) is { } entry && seen.Add(entry.AnimeId)) entries.Add(entry);
            if (!pageNode.Obj("pageInfo").Bool("hasNextPage")) break;
            truncated = page == maxPages;
        }
        if (truncated) Logger.LogWarning("AniList anime list for user {UserId} stopped at {MaxPages}-page cap ({Count} entries)", userId, maxPages, entries.Count);
        return new AnimeListResult(entries, truncated);
    }

    public async Task<AnimeRelatedManga?> RelatedMangaAsync(int userId, long animeId, CancellationToken ct = default) {
        var media = (await QueryAsync(userId,
            "query($id:Int){ Media(id:$id, type:ANIME){ relations { edges { relationType node { id idMal type format } } } } }",
            new { id = (int)animeId }, true, ct)).Obj("Media");
        return media.ValueKind == JsonValueKind.Object && AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media)) is { } p
            ? new AnimeRelatedManga(p.Id, p.IdMal) : null;
    }

    static AnimeListEntry? ReadAnimeRow(JsonElement row) {
        var media = row.Obj("media");
        if (media.Int("id") is not { } animeId) return null;
        var titles = media.Obj("title");
        var pick = AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media));
        return new AnimeListEntry(
            animeId, (titles.Str("english") ?? titles.Str("romaji")) ?? "",
            row.Dbl("score") is { } d && (int)Round(d) is >= 1 and <= 10 and var sc ? sc : null,
            AnimeStatusToInternal.GetValueOrDefault(row.Str("status") ?? "", AnimeWatchStatus.Planning),
            AniListMangaId: pick?.Id, MalMangaId: pick?.IdMal, RelationsResolved: true, MalAnimeId: media.Int("idMal"),
            Format: AnimeListFields.NormalizeFormat(media.Str("format")), StartDate: FuzzyDateOf(media, "startDate"),
            EndDate: FuzzyDateOf(media, "endDate"), Episodes: Positive(media.Int("episodes")),
            Progress: row.Int("progress"), ListUpdatedAtUtc: AnimeListFields.FromUnixSeconds(row.Int("updatedAt")));
    }

    static DateOnly? FuzzyDateOf(JsonElement media, string name) =>
        media.Obj(name) is { ValueKind: JsonValueKind.Object } d
            ? AnimeListFields.DateOf(d.Int("year"), d.Int("month"), d.Int("day")) : null;
}
