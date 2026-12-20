namespace Maki.Core.Scrobbling;

public class KitsuTracker(
    IHttpClientFactory httpClientFactory, IAppSettings settings, IUserSettingsStore userSettings, IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options, ILogger<KitsuTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger) {
    static readonly MediaTypeHeaderValue JsonApiContentType = new("application/vnd.api+json");
    static readonly MediaTypeWithQualityHeaderValue JsonApiAcceptType = new("application/vnd.api+json");
    public override string Name => "kitsu";
    public override double ScoreStep => 0.5;
    public override string Label => "Kitsu";
    public override bool UsesOAuth => false;
    static readonly Dictionary<string, ScrobbleStatus> StatusToInternal = new() {
        ["current"] = ScrobbleStatus.Reading, ["completed"] = ScrobbleStatus.Completed, ["planned"] = ScrobbleStatus.PlanToRead,
        ["on_hold"] = ScrobbleStatus.Paused, ["dropped"] = ScrobbleStatus.Dropped
    };
    static readonly Dictionary<ScrobbleStatus, string> InternalToStatus = new() {
        [ScrobbleStatus.Reading] = "current", [ScrobbleStatus.Completed] = "completed", [ScrobbleStatus.PlanToRead] = "planned",
        [ScrobbleStatus.Paused] = "on_hold", [ScrobbleStatus.Dropped] = "dropped"
    };
    readonly ConcurrentDictionary<int, string> _cachedUserId = new();
    readonly ConcurrentDictionary<int, (DateTime CheckedAt, bool Ok)> _authCache = new();
    readonly ConcurrentDictionary<(int UserId, string MangaId), string> _entryIds = new();

    Task<string> ClientIdAsync(CancellationToken ct) => TrimmedSettingAsync(settings, SettingKeys.ScrobbleKitsuClientId, ct);
    Task<string> ClientSecretAsync(CancellationToken ct) => TrimmedSettingAsync(settings, SettingKeys.ScrobbleKitsuClientSecret, ct);
    async Task<string> EmailAsync(int userId, CancellationToken ct) =>
        (await userSettings.GetAsync(userId, SettingKeys.ScrobbleKitsuEmail, ct))?.Trim() ?? "";
    async Task<string> PasswordAsync(int userId, CancellationToken ct) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleKitsuPassword, ct) ?? "";
    public override async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;

    public void Forget(int userId) {
        _cachedUserId.TryRemove(userId, out _);
        _authCache.TryRemove(userId, out _);
        foreach (var key in _entryIds.Keys.Where(k => k.UserId == userId).ToList()) _entryIds.TryRemove(key, out _);
    }

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) {
        if (IsBlocked || !await ConfiguredAsync(ct) || (await EmailAsync(userId, ct)).Length == 0 || (await PasswordAsync(userId, ct)).Length == 0)
            return false;
        var token = await Tokens.GetAsync(userId, Name, ct);
        if (token is { AccessToken.Length: > 0 } && (token.ExpiresAt is null || token.ExpiresAt > Now.AddMinutes(5))) return true;
        if (token?.RefreshToken is not null)
            try { await RefreshAsync(userId, token.RefreshToken, ct); return true; }
            catch (TrackerException e) { Logger.LogInformation("Kitsu token refresh failed, will re-login: {Error}", e.Message); }
        if (_authCache.TryGetValue(userId, out var cached) && Now - cached.CheckedAt < Mins(5)) return cached.Ok;
        var ok = false;
        try { await LoginAsync(userId, ct); ok = true; }
        catch (TrackerException e) { Logger.LogWarning("Kitsu login failed: {Error}", e.Message); }
        _authCache[userId] = (Now, ok);
        return ok;
    }

    async Task LoginAsync(int userId, CancellationToken ct) {
        using var body = await PostOAuthFormAsync($"{options.KitsuOAuthUrl}/token", new() {
            ["grant_type"] = "password", ["username"] = await EmailAsync(userId, ct), ["password"] = await PasswordAsync(userId, ct),
            ["client_id"] = await ClientIdAsync(ct), ["client_secret"] = await ClientSecretAsync(ct)
        }, "login", true, ct);
        await StoreOAuthTokenAsync(userId, body, 2591940, ct);
        _cachedUserId.TryRemove(userId, out _);
        await FetchProfileAsync(userId, ct);
    }

    async Task RefreshAsync(int userId, string refreshToken, CancellationToken ct) {
        using var body = await PostOAuthFormAsync($"{options.KitsuOAuthUrl}/token", new() {
            ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken,
            ["client_id"] = await ClientIdAsync(ct), ["client_secret"] = await ClientSecretAsync(ct)
        }, "token refresh", true, ct);
        await StoreOAuthTokenAsync(userId, body, 2591940, ct);
    }

    async Task<string> FetchProfileAsync(int userId, CancellationToken ct) {
        var data = await RequestAsync(userId, HttpMethod.Get, "/users?filter[self]=true&fields[users]=name", true, ct: ct);
        var user = data.FirstItem("data") ?? throw new TrackerException("Kitsu profile lookup returned no user");
        var id = user.Str("id") ?? throw new TrackerException("Kitsu profile has no id");
        _cachedUserId[userId] = id;
        if (await Tokens.GetAsync(userId, Name, ct) is { } token) {
            token.Username = user.Obj("attributes").Str("name");
            await Tokens.SaveAsync(token, ct);
        }
        return id;
    }

    async Task<string> RemoteUserIdAsync(int userId, CancellationToken ct) =>
        _cachedUserId.TryGetValue(userId, out var id) ? id : await FetchProfileAsync(userId, ct);

    async Task<JsonElement> RequestAsync(int userId, HttpMethod method, string path, bool auth = false, JsonObject? jsonBody = null, CancellationToken ct = default) {
        ThrowIfBlocked();
        var client = CreateClient();
        for (var attempt = 0; attempt < 2; attempt++) {
            var bearer = auth ? (await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("Kitsu is not connected")).AccessToken : null;
            HttpResponseMessage res;
            try {
                var msg = new HttpRequestMessage(method, $"{options.KitsuApiUrl}{path}");
                msg.Headers.Accept.Add(JsonApiAcceptType);
                if (bearer is not null) msg.Headers.Authorization = new("Bearer", bearer);
                if (jsonBody is not null) {
                    msg.Content = new StringContent(jsonBody.ToJsonString());
                    msg.Content.Headers.ContentType = JsonApiContentType;
                }
                res = await client.SendAsync(msg, ct);
            } catch (HttpRequestException e) {
                if (attempt == 0) { await Delay(Secs(2), ct); continue; }
                throw new TrackerException($"Kitsu request failed: {e.Message}", e);
            } catch (TaskCanceledException e) when (!ct.IsCancellationRequested) {
                throw new TrackerException("Kitsu request timed out", e);
            }
            using (res) {
                var status = (int)res.StatusCode;
                if (status == 401 && auth && attempt == 0) {
                    var token = await Tokens.GetAsync(userId, Name, ct);
                    if (token?.RefreshToken is not null) await RefreshAsync(userId, token.RefreshToken, ct);
                    else await LoginAsync(userId, ct);
                    continue;
                }
                if (status == 429) {
                    var wait = RetryAfterOf(res) ?? Secs(5);
                    if (attempt > 0 || wait > MaxInlineWait) throw Block($"Kitsu rate-limited {method} {path} (429)", wait);
                    await Delay(wait, ct);
                    continue;
                }
                var body = await res.Content.ReadAsStringAsync(ct);
                if (IsCloudflareChallenge(res, body)) throw Block($"Kitsu {method} {path} was Cloudflare-challenged");
                if (status == 404) throw new TrackerEntryNotFoundException($"Kitsu {method} {path} not found (404)");
                if (!res.IsSuccessStatusCode) throw new TrackerException($"Kitsu API {method} {path} failed ({status}): {Truncate(body)}");
                return body.Length == 0 ? default : CoreJson.ParseJson(body);
            }
        }
        throw new TrackerException($"Kitsu API {method} {path} failed after retry");
    }

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) {
        var remoteUserId = await RemoteUserIdAsync(userId, ct);
        var lib = await RequestAsync(userId, HttpMethod.Get,
            $"/library-entries?filter[userId]={remoteUserId}&filter[kind]=manga&filter[mangaId]={remoteId}" +
            "&fields[libraryEntries]=status,progress,ratingTwenty&include=media&fields[manga]=canonicalTitle,chapterCount,volumeCount", true, ct: ct);
        var entry = lib.FirstItem("data");
        var entryAttrs = entry is { } e ? e.Obj("attributes") : default;
        if (entry?.Str("id") is { } entryId) _entryIds[(userId, remoteId)] = entryId;
        else _entryIds.TryRemove((userId, remoteId), out _);
        var attrs = lib.FirstItem("included") is { } media ? media.Obj("attributes") : default;
        if (attrs.ValueKind != JsonValueKind.Object)
            attrs = (await RequestAsync(userId, HttpMethod.Get, $"/manga/{remoteId}?fields[manga]=canonicalTitle,chapterCount,volumeCount", ct: ct)).Obj("data").Obj("attributes");
        return new RemoteEntry(
            ProgressChapter: entry is not null ? entryAttrs.Int("progress") ?? 0 : 0, ProgressVolume: 0,
            Status: entry is not null ? StatusToInternal.GetValueOrDefault(entryAttrs.Str("status") ?? "", ScrobbleStatus.Other) : null,
            TotalChapters: Positive(attrs.Int("chapterCount")), TotalVolumes: Positive(attrs.Int("volumeCount")),
            Title: attrs.Str("canonicalTitle") ?? "",
            Score: entry is not null && entryAttrs.Int("ratingTwenty") is > 0 and { } rt ? Clamp(rt / 2.0, 1, 10) : null);
    }

    public override Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) =>
        UpsertLibraryEntryAsync(userId, remoteId, new JsonObject { ["status"] = InternalToStatus[status], ["progress"] = chapter }, ct);

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        UpsertLibraryEntryAsync(userId, remoteId, new JsonObject { ["ratingTwenty"] = TrackerScore.KitsuTwenty(score) }, ct);

    async Task UpsertLibraryEntryAsync(int userId, string mangaId, JsonObject attributes, CancellationToken ct) {
        var remoteUserId = await RemoteUserIdAsync(userId, ct);
        var key = (userId, mangaId);
        if (!_entryIds.TryGetValue(key, out var existingId))
            existingId = (await RequestAsync(userId, HttpMethod.Get,
                $"/library-entries?filter[userId]={remoteUserId}&filter[kind]=manga&filter[mangaId]={mangaId}&fields[libraryEntries]=id", true, ct: ct)).FirstItem("data")?.Str("id");
        if (existingId is not null) {
            var body = new JsonObject { ["data"] = new JsonObject { ["id"] = existingId, ["type"] = "libraryEntries", ["attributes"] = attributes.DeepClone() } };
            try {
                await RequestAsync(userId, HttpMethod.Patch, $"/library-entries/{existingId}", true, body, ct);
                _entryIds[key] = existingId;
                return;
            } catch (TrackerEntryNotFoundException) { _entryIds.TryRemove(key, out _); }
        }
        var createBody = new JsonObject {
            ["data"] = new JsonObject {
                ["type"] = "libraryEntries", ["attributes"] = attributes,
                ["relationships"] = new JsonObject {
                    ["user"] = new JsonObject { ["data"] = new JsonObject { ["id"] = remoteUserId, ["type"] = "users" } },
                    ["media"] = new JsonObject { ["data"] = new JsonObject { ["id"] = mangaId, ["type"] = "manga" } }
                }
            }
        };
        if ((await RequestAsync(userId, HttpMethod.Post, "/library-entries", true, createBody, ct)).Obj("data").Str("id") is { } createdId)
            _entryIds[key] = createdId;
    }

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) {
        var q = title.Length > 80 ? title[..80].Trim() : title.Trim();
        if (q.Length < 3) return [];
        var data = await RequestAsync(userId, HttpMethod.Get, $"/manga?filter[text]={Uri.EscapeDataString(q)}&page[limit]=6&fields[manga]=canonicalTitle,titles,slug", ct: ct);
        List<ScrobbleCandidate> results = [];
        foreach (var item in data.ArrItems("data")) {
            var attrs = item.Obj("attributes");
            if (attrs.ValueKind != JsonValueKind.Object) continue;
            var names = new List<string?> { attrs.Str("canonicalTitle") };
            var titles = attrs.Obj("titles");
            if (titles.ValueKind == JsonValueKind.Object)
                names.AddRange(titles.EnumerateObject().Select(t => t.Value.ValueKind == JsonValueKind.String ? t.Value.GetString() : null));
            var id = item.Str("id") ?? "";
            var distinct = names.Where(n => !Empty(n)).Cast<string>().Distinct().ToList();
            if (distinct.Count > 0) results.Add(new ScrobbleCandidate(id, distinct[0], distinct[1..], $"https://kitsu.app/manga/{attrs.Str("slug") ?? id}"));
        }
        return results;
    }

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) {
        if (statuses.Count == 0) return [];
        var remoteUserId = await RemoteUserIdAsync(userId, ct);
        var statusFilter = string.Join(",", statuses.Where(InternalToStatus.ContainsKey).Select(s => InternalToStatus[s]).Distinct());
        const int pageSize = 500, maxOffset = 100_000;
        List<RemoteListEntry> entries = [];
        HashSet<long> seen = [];
        var truncated = false;
        for (var offset = 0; offset < maxOffset; offset += pageSize) {
            var data = await RequestAsync(userId, HttpMethod.Get,
                $"/library-entries?filter[userId]={remoteUserId}&filter[kind]=manga&filter[status]={statusFilter}" +
                "&include=manga,manga.mappings&fields[libraryEntries]=status,manga" +
                $"&fields[manga]=canonicalTitle,mappings&fields[mappings]=externalSite,externalId&page[limit]={pageSize}&page[offset]={offset}", true, ct: ct);
            if (!data.TryArr("data", out var rows) || rows.GetArrayLength() == 0) break;
            var included = new Dictionary<(string Type, string Id), JsonElement>();
            foreach (var item in data.ArrItems("included"))
                if (item.Str("type") is { } type && item.Str("id") is { } id) included[(type, id)] = item;
            foreach (var row in rows.EnumerateArray()) {
                var status = StatusToInternal.GetValueOrDefault(row.Obj("attributes").Str("status") ?? "", ScrobbleStatus.Other);
                var mangaId = RelationshipIds(row, "manga").FirstOrDefault();
                if (mangaId is null || !long.TryParse(mangaId, out var kitsuId) || !statuses.Contains(status) || !seen.Add(kitsuId)) continue;
                long? malId = null, aniListId = null;
                var title = "";
                if (included.TryGetValue(("manga", mangaId), out var manga)) {
                    title = manga.Obj("attributes").Str("canonicalTitle") ?? "";
                    foreach (var mid in RelationshipIds(manga, "mappings")) {
                        if (!included.TryGetValue(("mappings", mid), out var m)) continue;
                        var mapAttrs = m.Obj("attributes");
                        if (!long.TryParse(mapAttrs.Str("externalId"), out var extId)) continue;
                        switch (mapAttrs.Str("externalSite")) {
                            case "myanimelist/manga": malId ??= extId; break;
                            case "anilist/manga": aniListId ??= extId; break;
                        }
                    }
                }
                entries.Add(new RemoteListEntry(mangaId, status, title, AniListId: aniListId, MalId: malId, KitsuId: kitsuId));
            }
            var hasNext = data.Obj("links").Str("next") is not null;
            truncated = hasNext && offset + pageSize >= maxOffset;
            if (!hasNext) break;
        }
        if (truncated) Logger.LogWarning("Kitsu list for user {UserId} stopped at {Max}-entry cap ({Count} entries)", userId, maxOffset, entries.Count);
        return entries;
    }

    static IEnumerable<string> RelationshipIds(JsonElement resource, string relationship) =>
        resource.Obj("relationships").Obj(relationship).Prop("data") switch {
            { ValueKind: JsonValueKind.Object } d when d.Str("id") is { } id => [id],
            { ValueKind: JsonValueKind.Array } d => d.EnumerateArray().Select(x => x.Str("id")).OfType<string>().ToList(),
            _ => []
        };

    public override string EntryUrl(string remoteId) => $"https://kitsu.app/manga/{remoteId}";
}
