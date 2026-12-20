namespace Maki.Core.Scrobbling;

public class MalTracker(
    IHttpClientFactory httpClientFactory, IAppSettings settings, IScrobbleTokenStore tokens, ScrobbleTrackerOptions options,
    ILogger<MalTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger), IAnimeListSource {
    public override string Name => "mal";
    public override string Label => "MyAnimeList";
    public override bool UsesOAuth => true;
    protected override string ErrorLabel => "MAL";
    readonly TrackerCircuit _circuit = new("MAL");
    static readonly ConcurrentDictionary<(int UserId, string Service), SemaphoreSlim> RefreshLocks = new();
    static readonly Dictionary<string, ScrobbleStatus> StatusToInternal = new() {
        ["reading"] = ScrobbleStatus.Reading, ["completed"] = ScrobbleStatus.Completed,
        ["plan_to_read"] = ScrobbleStatus.PlanToRead, ["on_hold"] = ScrobbleStatus.Paused, ["dropped"] = ScrobbleStatus.Dropped
    };
    static readonly Dictionary<ScrobbleStatus, string> InternalToStatus = new() {
        [ScrobbleStatus.Reading] = "reading", [ScrobbleStatus.Completed] = "completed",
        [ScrobbleStatus.PlanToRead] = "plan_to_read", [ScrobbleStatus.Paused] = "on_hold", [ScrobbleStatus.Dropped] = "dropped"
    };
    static readonly Dictionary<string, AnimeWatchStatus> AnimeStatusToInternal = new() {
        ["watching"] = AnimeWatchStatus.Watching, ["completed"] = AnimeWatchStatus.Completed,
        ["on_hold"] = AnimeWatchStatus.OnHold, ["dropped"] = AnimeWatchStatus.Dropped, ["plan_to_watch"] = AnimeWatchStatus.Planning
    };

    Task<string> ClientIdAsync(CancellationToken ct) => TrimmedSettingAsync(settings, SettingKeys.ScrobbleMalClientId, ct);
    Task<string> ClientSecretAsync(CancellationToken ct) => TrimmedSettingAsync(settings, SettingKeys.ScrobbleMalClientSecret, ct);
    public override async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;
    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) =>
        await Tokens.GetAsync(userId, Name, ct) is not null;

    public async Task<string> AuthorizeUrlAsync(string redirectUri, string state, string codeVerifier, CancellationToken ct = default) =>
        $"{options.MalOAuthUrl}/authorize?response_type=code&client_id={Uri.EscapeDataString(await ClientIdAsync(ct))}" +
        $"&code_challenge={Uri.EscapeDataString(codeVerifier)}&code_challenge_method=plain" +
        $"&state={Uri.EscapeDataString(state)}&redirect_uri={Uri.EscapeDataString(redirectUri)}";

    public async Task ExchangeCodeAsync(int userId, string code, string codeVerifier, string redirectUri, CancellationToken ct = default) {
        using var body = await PostOAuthFormAsync($"{options.MalOAuthUrl}/token", new() {
            ["client_id"] = await ClientIdAsync(ct), ["client_secret"] = await ClientSecretAsync(ct),
            ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = codeVerifier, ["redirect_uri"] = redirectUri
        }, "token exchange", false, ct);
        await StoreOAuthTokenAsync(userId, body, 2678400, ct);
        var me = await RequestAsync(userId, HttpMethod.Get, "/users/@me", null, ct);
        if (await Tokens.GetAsync(userId, Name, ct) is { } token) {
            token.Username = me.Str("name");
            await Tokens.SaveAsync(token, ct);
        }
    }

    async Task RefreshAsync(int userId, string seenAccessToken, CancellationToken ct) {
        var gate = RefreshLocks.GetOrAdd((userId, Name), _ => new(1, 1));
        await gate.WaitAsync(ct);
        try {
            var token = await Tokens.GetAsync(userId, Name, ct);
            if (token?.RefreshToken is null) throw new TrackerException("MAL is not connected");
            if (token.AccessToken != seenAccessToken) return;
            var sent = token.RefreshToken;
            HttpResponseMessage res;
            try {
                res = await CreateClient().PostAsync($"{options.MalOAuthUrl}/token", new FormUrlEncodedContent(new Dictionary<string, string> {
                    ["client_id"] = await ClientIdAsync(ct), ["client_secret"] = await ClientSecretAsync(ct),
                    ["grant_type"] = "refresh_token", ["refresh_token"] = sent
                }), ct);
            } catch (HttpRequestException e) { throw new TrackerException($"MAL token refresh request failed: {e.Message}", e); }
            using var _ = res;
            if (!res.IsSuccessStatusCode) {
                if (res.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
                    throw new TrackerException($"MAL token refresh failed ({(int)res.StatusCode})");
                if ((await Tokens.GetAsync(userId, Name, ct))?.RefreshToken == sent) await Tokens.DeleteAsync(userId, Name, ct);
                throw new TrackerException($"MAL token refresh failed ({(int)res.StatusCode}), reconnect the account");
            }
            using var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            await StoreOAuthTokenAsync(userId, body, 2678400, ct);
        } finally { gate.Release(); }
    }

    Task<JsonElement> RequestAsync(int userId, HttpMethod method, string path, HttpContent? content, CancellationToken ct) =>
        _circuit.RunAsync(() => RequestCoreAsync(userId, method, path, content, ct));

    async Task<JsonElement> RequestCoreAsync(int userId, HttpMethod method, string path, HttpContent? content, CancellationToken ct) {
        var token = await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("MAL is not connected");
        if (token.ExpiresAt is { } expires && expires < UtcNow.AddHours(1)) {
            await RefreshAsync(userId, token.AccessToken, ct);
            token = await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("MAL is not connected");
        }
        var client = CreateClient();
        for (var attempt = 0; attempt < 2; attempt++) {
            HttpResponseMessage res;
            try {
                var msg = new HttpRequestMessage(method, $"{options.MalApiUrl}{path}") { Content = content };
                msg.Headers.Authorization = new("Bearer", token.AccessToken);
                res = await client.SendAsync(msg, ct);
            } catch (HttpRequestException e) {
                if (attempt == 0) { await Delay(Secs(2), ct); continue; }
                throw new TrackerUnreachableException($"MAL request failed: {e.Message}", e);
            } catch (TaskCanceledException e) when (!ct.IsCancellationRequested) {
                throw new TrackerUnreachableException("MAL request timed out", e);
            }
            using (res) {
                var status = (int)res.StatusCode;
                if (status == 401 && attempt == 0) {
                    await RefreshAsync(userId, token.AccessToken, ct);
                    token = await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("MAL is not connected");
                    continue;
                }
                if (status == 429) {
                    var retryAfter = RetryAfterOf(res, false) ?? Secs(5);
                    if (retryAfter > Secs(30))
                        throw new TrackerUnreachableException($"MAL API {method} {path} rate limited: Retry-After {retryAfter.TotalSeconds:F0}s exceeds the 30s cap");
                    await Delay(retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter, ct);
                    continue;
                }
                var body = await res.Content.ReadAsStringAsync(ct);
                if (status == 404) throw new TrackerEntryNotFoundException($"MAL {method} {path} not found (404)");
                if (!res.IsSuccessStatusCode) {
                    var failed = $"MAL API {method} {path} failed ({status}): {Truncate(body)}";
                    throw status >= 500 ? new TrackerUnreachableException(failed) : new TrackerException(failed);
                }
                return CoreJson.ParseJson(body);
            }
        }
        throw new TrackerUnreachableException($"MAL API {method} {path} failed after retry");
    }

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) {
        var data = await RequestAsync(userId, HttpMethod.Get,
            $"/manga/{remoteId}?fields=title,status,num_chapters,num_volumes,my_list_status{{status,num_chapters_read,num_volumes_read,score}}", null, ct);
        var ls = data.Obj("my_list_status");
        var has = ls.ValueKind == JsonValueKind.Object;
        return new RemoteEntry(
            ProgressChapter: has ? ls.Int("num_chapters_read") ?? 0 : 0, ProgressVolume: has ? ls.Int("num_volumes_read") ?? 0 : 0,
            Status: has ? StatusToInternal.GetValueOrDefault(ls.Str("status") ?? "", ScrobbleStatus.Other) : null,
            TotalChapters: Positive(data.Int("num_chapters")), TotalVolumes: Positive(data.Int("num_volumes")),
            Title: data.Str("title") ?? "", Score: has ? Positive(ls.Int("score")) : null,
            Releasing: data.Str("status") switch { "currently_publishing" or "on_hiatus" or "not_yet_published" => true, "finished" or "discontinued" => false, _ => null });
    }

    public override Task UpdateAsync(int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) {
        var form = new Dictionary<string, string> { ["status"] = InternalToStatus[status], ["num_chapters_read"] = chapter.ToString() };
        if (volume > 0) form["num_volumes_read"] = volume.ToString();
        return RequestAsync(userId, HttpMethod.Put, $"/manga/{remoteId}/my_list_status", new FormUrlEncodedContent(form), ct);
    }

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        RequestAsync(userId, HttpMethod.Put, $"/manga/{remoteId}/my_list_status",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["score"] = TrackerScore.Whole(score).ToString() }), ct);

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) {
        var q = title.Length > 64 ? title[..64].Trim() : title.Trim();
        if (q.Length < 3) return [];
        var data = await RequestAsync(userId, HttpMethod.Get, $"/manga?q={Uri.EscapeDataString(q)}&limit=6&fields=alternative_titles,media_type", null, ct);
        List<ScrobbleCandidate> results = [];
        foreach (var item in data.ArrItems("data")) {
            var node = item.Obj("node");
            if (node.ValueKind != JsonValueKind.Object) continue;
            List<string?> names = [];
            var alt = node.Obj("alternative_titles");
            if (alt.ValueKind == JsonValueKind.Object) {
                names.AddRange([alt.Str("en"), alt.Str("ja")]);
                names.AddRange(alt.ArrItems("synonyms").Select(s => s.GetString()));
            }
            var id = node.GetProperty("id").GetInt32().ToString(Inv);
            results.Add(new ScrobbleCandidate(id, node.Str("title") ?? "", names.Where(n => !Empty(n)).Cast<string>().ToList(),
                EntryUrl(id), Novel: node.Str("media_type") is "novel" or "light_novel"));
        }
        return results;
    }

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) {
        const int pageSize = 1000, maxOffset = 50_000;
        List<RemoteListEntry> entries = [];
        HashSet<long> seen = [];
        foreach (var remoteStatus in statuses.Where(InternalToStatus.ContainsKey).Select(s => InternalToStatus[s]).Distinct()) {
            var truncated = false;
            for (var offset = 0; offset < maxOffset; offset += pageSize) {
                var data = await RequestAsync(userId, HttpMethod.Get,
                    $"/users/@me/mangalist?status={remoteStatus}&fields=list_status&nsfw=true&limit={pageSize}&offset={offset}", null, ct);
                foreach (var row in data.ArrItems("data")) {
                    var node = row.Obj("node");
                    if (node.Int("id") is not { } mangaId || !seen.Add(mangaId)) continue;
                    var status = StatusToInternal.GetValueOrDefault(row.Obj("list_status").Str("status") ?? remoteStatus, ScrobbleStatus.Other);
                    if (statuses.Contains(status)) entries.Add(new RemoteListEntry(mangaId.ToString(Inv), status, node.Str("title") ?? "", MalId: mangaId));
                }
                var hasNext = data.Obj("paging").Str("next") is not null;
                truncated = hasNext && offset + pageSize >= maxOffset;
                if (!hasNext) break;
            }
            if (truncated) Logger.LogWarning("MAL {Status} list for user {UserId} stopped at {Max}-entry cap ({Count} entries)", remoteStatus, userId, maxOffset, entries.Count);
        }
        return entries;
    }

    public override string EntryUrl(string remoteId) => $"https://myanimelist.net/manga/{remoteId}";

    public async Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default) {
        const int pageSize = 1000, maxOffset = 20_000;
        List<AnimeListEntry> entries = [];
        HashSet<long> seen = [];
        var truncated = false;
        for (var offset = 0; offset < maxOffset; offset += pageSize) {
            var data = await RequestAsync(userId, HttpMethod.Get,
                $"/users/@me/animelist?fields=list_status,media_type,num_episodes,start_date,end_date&nsfw=true&limit={pageSize}&offset={offset}", null, ct);
            if (!data.TryArr("data", out var rows)) break;
            var count = 0;
            foreach (var row in rows.EnumerateArray()) {
                count++;
                var node = row.Obj("node");
                if (node.Int("id") is not { } animeId || !seen.Add(animeId)) continue;
                var ls = row.Obj("list_status");
                var has = ls.ValueKind == JsonValueKind.Object;
                entries.Add(new AnimeListEntry(
                    animeId, node.Str("title") ?? "", has ? Positive(ls.Int("score")) : null,
                    has ? AnimeStatusToInternal.GetValueOrDefault(ls.Str("status") ?? "", AnimeWatchStatus.Planning) : AnimeWatchStatus.Planning,
                    MalAnimeId: animeId, Format: AnimeListFields.NormalizeFormat(node.Str("media_type")),
                    StartDate: AnimeListFields.ParseFullDate(node.Str("start_date")), EndDate: AnimeListFields.ParseFullDate(node.Str("end_date")),
                    Episodes: Positive(node.Int("num_episodes")), Progress: has ? ls.Int("num_episodes_watched") : null,
                    ListUpdatedAtUtc: has ? AnimeListFields.ParseTimestamp(ls.Str("updated_at")) : null));
            }
            truncated = count >= pageSize && offset + pageSize >= maxOffset;
            if (count < pageSize) break;
        }
        if (truncated) Logger.LogWarning("MAL anime list for user {UserId} stopped at {Max}-entry cap ({Count} entries)", userId, maxOffset, entries.Count);
        return new AnimeListResult(entries, truncated);
    }

    public async Task<AnimeRelatedManga?> RelatedMangaAsync(int userId, long animeId, CancellationToken ct = default) {
        var data = await QueryAniListAsync(
            "query($idMal:Int){ Media(idMal:$idMal, type:ANIME){ relations { edges { relationType node { id idMal type format } } } } }",
            new { idMal = (int)animeId }, ct);
        return data is { } d && d.Obj("Media") is { ValueKind: JsonValueKind.Object } media &&
               AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media)) is { } p
            ? new AnimeRelatedManga(p.Id, p.IdMal) : null;
    }

    async Task<JsonElement?> QueryAniListAsync(string query, object variables, CancellationToken ct) {
        var client = CreateClient();
        var waited429 = false;
        while (true) {
            HttpResponseMessage res;
            try { res = await client.PostAsJsonAsync(options.AniListApiUrl, new { query, variables }, ct); }
            catch (HttpRequestException e) { throw new HttpRequestException($"AniList relation lookup failed: {e.Message}", e); }
            using var _ = res;
            if ((int)res.StatusCode == 429) {
                if (!waited429) {
                    waited429 = true;
                    var wait = res.Headers.RetryAfter?.Delta ?? Secs(10);
                    await Delay(wait > Secs(60) ? Secs(60) : wait, ct);
                    continue;
                }
                throw new HttpRequestException($"AniList relation lookup failed ({(int)res.StatusCode}): rate limited again");
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            var hasErrors = HasErrors(body);
            if (res.StatusCode == HttpStatusCode.NotFound && hasErrors) return null;
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"AniList relation lookup failed ({(int)res.StatusCode}): {Truncate(body)}");
            if (hasErrors) throw new HttpRequestException($"AniList relation lookup returned errors: {Truncate(body)}");
            return CoreJson.ParseJson(body).Prop("data");
        }
    }

    static bool HasErrors(string body) {
        try { return CoreJson.ParseJson(body).Prop("errors") is { ValueKind: not JsonValueKind.Null }; }
        catch (JsonException) { return false; }
    }
}
