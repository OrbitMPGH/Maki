namespace Maki.Core.Scrobbling;

public class MangaUpdatesTracker(
    IHttpClientFactory httpClientFactory, IUserSettingsStore userSettings, IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options, ILogger<MangaUpdatesTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger), IBatchScrobbleTracker {
    static readonly MediaTypeWithQualityHeaderValue JsonAccept = new("application/json");
    public override string Name => "mangaupdates";
    public override double ScoreStep => 0.1;
    public override string Label => "MangaUpdates";
    public override bool UsesOAuth => false;
    public int MaxBatch => 25;
    const int ReadingList = 0, WishList = 1, CompleteList = 2, UnfinishedList = 3, OnHoldList = 4, PageSize = 100, MaxPages = 1000;
    static readonly int[] FixedLists = [0, 1, 2, 3, 4];
    static readonly Dictionary<ScrobbleStatus, int> InternalToList = new() {
        [ScrobbleStatus.Reading] = ReadingList, [ScrobbleStatus.PlanToRead] = WishList, [ScrobbleStatus.Completed] = CompleteList,
        [ScrobbleStatus.Paused] = OnHoldList, [ScrobbleStatus.Dropped] = UnfinishedList
    };

    internal static readonly TimeSpan WriteSpacing = Secs(5.5);
    static readonly TimeSpan PreconditionRetryDelay = Secs(5), SeriesInfoTtl = Hours(6),
        RatingSnapshotTtl = Mins(15), RatingFailureTtl = Mins(1), AuthFailureTtl = Mins(5);
    readonly ConcurrentDictionary<int, (DateTime CheckedAt, bool Ok)> _authCache = new();
    readonly ConcurrentDictionary<int, SemaphoreSlim> _loginGates = new(), _writeGates = new();
    readonly ConcurrentDictionary<int, DateTime> _loggedInAt = new(), _lastWrite = new(), _ratingFailedAt = new();
    readonly ConcurrentDictionary<(int UserId, long SeriesId), int?> _listIds = new();
    readonly ConcurrentDictionary<long, (DateTime FetchedAt, SeriesInfo Info)> _seriesInfo = new();
    readonly ConcurrentDictionary<int, (DateTime BuiltAt, Dictionary<long, double> Ratings)> _ratings = new();
    readonly ConcurrentDictionary<int, int> _ratingWrites = new();
    record SeriesInfo(string Title, bool? Completed, int? LatestChapter);
    class StatusException(int status, string message) : TrackerException(message) { public int Status { get; } = status; }
    enum Relogin { Always, IfStale, Never }

    public override Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);
    async Task<string> AccountUsernameAsync(int userId, CancellationToken ct) =>
        (await userSettings.GetAsync(userId, SettingKeys.ScrobbleMangaUpdatesUsername, ct))?.Trim() ?? "";
    async Task<string> PasswordAsync(int userId, CancellationToken ct) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleMangaUpdatesPassword, ct) ?? "";

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) {
        if (IsBlocked || (await AccountUsernameAsync(userId, ct)).Length == 0 || (await PasswordAsync(userId, ct)).Length == 0) return false;
        if (IsUsable(await Tokens.GetAsync(userId, Name, ct))) return true;
        if (_authCache.TryGetValue(userId, out var cached) && Now - cached.CheckedAt < AuthFailureTtl) return cached.Ok;
        var ok = false;
        try { await LoginAsync(userId, null, ct); ok = true; }
        catch (TrackerException e) { Logger.LogWarning("MangaUpdates login failed: {Error}", e.Message); }
        _authCache[userId] = (Now, ok);
        return ok;
    }

    public void Forget(int userId) {
        _authCache.TryRemove(userId, out _);
        _loggedInAt.TryRemove(userId, out _);
        _ratings.TryRemove(userId, out _);
        _ratingFailedAt.TryRemove(userId, out _);
        foreach (var key in _listIds.Keys.Where(k => k.UserId == userId).ToList()) _listIds.TryRemove(key, out _);
    }

    bool RecentlyFailed(int userId) =>
        _authCache.TryGetValue(userId, out var c) && !c.Ok && Now - c.CheckedAt < AuthFailureTtl;
    bool IsUsable(ScrobbleToken? token) =>
        token is { AccessToken.Length: > 0 } && (token.ExpiresAt is null || token.ExpiresAt > Now.AddMinutes(5));

    async Task LoginAsync(int userId, string? staleToken, CancellationToken ct) {
        var gate = _loginGates.GetOrAdd(userId, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try {
            var existing = await Tokens.GetAsync(userId, Name, ct);
            if (IsUsable(existing) && (staleToken is null || existing!.AccessToken != staleToken)) return;
            var body = new JsonObject { ["username"] = await AccountUsernameAsync(userId, ct), ["password"] = await PasswordAsync(userId, ct) };
            var res = await RequestAsync(userId, HttpMethod.Put, "/account/login", body, false, ct: ct);
            var sessionToken = res.Obj("context").Str("session_token");
            if (Empty(sessionToken)) throw new TrackerException("MangaUpdates login returned no session token");
            await Tokens.SaveAsync(new ScrobbleToken {
                UserId = userId, Service = Name, AccessToken = sessionToken,
                ExpiresAt = TokenExpiry(sessionToken) ?? Now.AddDays(30), Username = existing?.Username
            }, ct);
            _loggedInAt[userId] = Now;
            _authCache.TryRemove(userId, out _);
            try {
                var profile = await RequestAsync(userId, HttpMethod.Get, "/account/profile", bearer: sessionToken, relogin: Relogin.Never, ct: ct);
                if (await Tokens.GetAsync(userId, Name, ct) is { } token && profile.Str("username") is { Length: > 0 } name) {
                    token.Username = name;
                    await Tokens.SaveAsync(token, ct);
                }
            } catch (TrackerException e) { Logger.LogInformation("MangaUpdates profile lookup failed: {Error}", e.Message); }
        } finally { gate.Release(); }
    }

    internal static DateTime? TokenExpiry(string jwt) {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        try {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.Long("exp") is { } s ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;
        } catch (Exception e) when (e is FormatException or JsonException or ArgumentOutOfRangeException) { return null; }
    }

    async Task<string> BearerAsync(int userId, CancellationToken ct) {
        var token = await Tokens.GetAsync(userId, Name, ct);
        if (IsUsable(token)) return token!.AccessToken;
        if (RecentlyFailed(userId)) throw new TrackerException("MangaUpdates login failed recently; not retrying yet");
        try { await LoginAsync(userId, token?.AccessToken, ct); }
        catch (TrackerException) { _authCache[userId] = (Now, false); throw; }
        return (await Tokens.GetAsync(userId, Name, ct))?.AccessToken ?? throw new TrackerException("MangaUpdates is not connected");
    }

    async Task<JsonElement> RequestAsync(
        int userId, HttpMethod method, string path, JsonNode? jsonBody = null, bool auth = false,
        Relogin relogin = Relogin.Always, string? bearer = null, CancellationToken ct = default) {
        var fixedBearer = bearer;
        ThrowIfBlocked();
        var client = CreateClient();
        bool relogged = false, waitedRateLimit = false, waitedPrecondition = false, retriedTransport = false;
        while (true) {
            bearer = fixedBearer ?? (auth ? await BearerAsync(userId, ct) : null);
            HttpResponseMessage response;
            try {
                var msg = new HttpRequestMessage(method, $"{options.MangaUpdatesApiUrl}{path}");
                msg.Headers.Accept.Add(JsonAccept);
                if (bearer is not null) msg.Headers.Authorization = new("Bearer", bearer);
                if (jsonBody is not null) msg.Content = new StringContent(jsonBody.ToJsonString(), Encoding.UTF8, "application/json");
                response = await client.SendAsync(msg, ct);
            } catch (HttpRequestException e) {
                if (!retriedTransport) { retriedTransport = true; await Delay(Secs(2), ct); continue; }
                throw new TrackerException($"MangaUpdates request failed: {e.Message}", e);
            } catch (TaskCanceledException e) when (!ct.IsCancellationRequested) {
                throw new TrackerException("MangaUpdates request timed out", e);
            }
            using (response) {
                var status = (int)response.StatusCode;
                if (status == 401 && bearer is not null && !relogged && MayRelogin(userId, relogin)) {
                    relogged = true;
                    try { await LoginAsync(userId, bearer, ct); }
                    catch (TrackerException) { await Tokens.DeleteAsync(userId, Name, ct); _authCache[userId] = (Now, false); throw; }
                    continue;
                }
                if (status == 429) {
                    var wait = RetryAfterOf(response) ?? Secs(5);
                    if (waitedRateLimit || wait > MaxInlineWait) throw Block($"MangaUpdates rate-limited {method} {path} (429)", wait);
                    waitedRateLimit = true;
                    await Delay(wait, ct);
                    continue;
                }
                if (status == 412 && method != HttpMethod.Get && !waitedPrecondition) {
                    waitedPrecondition = true;
                    await Delay(PreconditionRetryDelay, ct);
                    continue;
                }
                var body = await response.Content.ReadAsStringAsync(ct);
                if (IsCloudflareChallenge(response, body)) throw Block($"MangaUpdates {method} {path} was Cloudflare-challenged");
                if (status == 404) throw new TrackerEntryNotFoundException($"MangaUpdates {method} {path} not found (404)");
                if (!response.IsSuccessStatusCode) throw new StatusException(status, $"MangaUpdates API {method} {path} failed ({status}): {Truncate(body)}");
                if (body.Length == 0) return default;
                try { return CoreJson.ParseJson(body); }
                catch (JsonException e) { throw new TrackerException($"MangaUpdates {method} {path} returned invalid JSON", e); }
            }
        }
    }

    bool MayRelogin(int userId, Relogin relogin) => !RecentlyFailed(userId) && relogin switch {
        Relogin.Always => true,
        Relogin.IfStale => !_loggedInAt.TryGetValue(userId, out var at) || Now - at > Mins(1),
        _ => false
    };

    async Task<T> ListWriteAsync<T>(int userId, Func<Task<T>> write, CancellationToken ct) {
        var gate = _writeGates.GetOrAdd(userId, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try {
            if (_lastWrite.TryGetValue(userId, out var last) && last + WriteSpacing - Now is var wait && wait > TimeSpan.Zero)
                await Delay(wait, ct);
            try { return await write(); } finally { _lastWrite[userId] = Now; }
        } finally { gate.Release(); }
    }

    static long SeriesIdOf(string remoteId) =>
        MangaUpdatesIds.TryToSeriesId(remoteId, out var id) ? id : throw new TrackerEntryNotFoundException($"'{remoteId}' is not a MangaUpdates series id");

    public override Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) =>
        ReadEntryAsync(userId, remoteId, false, ct);
    public override Task<RemoteEntry> GetEntryWithScoreAsync(int userId, string remoteId, CancellationToken ct = default) =>
        ReadEntryAsync(userId, remoteId, true, ct);

    async Task<RemoteEntry> ReadEntryAsync(int userId, string remoteId, bool withScore, CancellationToken ct) {
        var seriesId = SeriesIdOf(remoteId);
        JsonElement? record = null;
        try { record = await RequestAsync(userId, HttpMethod.Get, $"/lists/series/{seriesId}", auth: true, ct: ct); }
        catch (TrackerEntryNotFoundException) { }
        var info = await SeriesInfoAsync(userId, seriesId, ct);
        var listId = record is { ValueKind: JsonValueKind.Object } r ? ListIdOf(r) : null;
        _listIds[(userId, seriesId)] = listId;
        var total = info.Completed == true && info.LatestChapter is > 0 ? info.LatestChapter : null;
        if (record is not { ValueKind: JsonValueKind.Object } entry || listId is null)
            return new RemoteEntry(Title: info.Title, TotalChapters: total, Releasing: !info.Completed);
        var progress = entry.Obj("status");
        double? score = null;
        if (withScore)
            try { score = await RatingAsync(userId, seriesId, ct); }
            catch (TrackerException e) { Logger.LogWarning("MangaUpdates rating snapshot failed for user {UserId}: {Error}", userId, e.Message); }
        return new RemoteEntry(
            ProgressChapter: FloorInt(progress, "chapter") ?? 0, ProgressVolume: FloorInt(progress, "volume") ?? 0,
            Status: StatusOf(listId.Value), TotalChapters: total, Title: info.Title,
            Score: score is double rating and > 0 ? TrackerScore.Tenths(rating) : null, Releasing: !info.Completed);
    }

    static ScrobbleStatus StatusOf(int listId) => listId switch {
        ReadingList => ScrobbleStatus.Reading,
        WishList => ScrobbleStatus.PlanToRead,
        CompleteList => ScrobbleStatus.Completed,
        OnHoldList => ScrobbleStatus.Paused,
        UnfinishedList => ScrobbleStatus.Dropped,
        _ => ScrobbleStatus.Other
    };

    static int? ListIdOf(JsonElement record) => record.Long("list_id") is { } id
        ? (int)id
        : record.Str("list_type") switch {
            "read" => ReadingList, "wish" => WishList, "complete" => CompleteList, "unfinished" => UnfinishedList, "hold" => OnHoldList, _ => null
        };

    async Task<SeriesInfo> SeriesInfoAsync(int userId, long seriesId, CancellationToken ct) {
        if (_seriesInfo.TryGetValue(seriesId, out var cached) && Now - cached.FetchedAt < SeriesInfoTtl) return cached.Info;
        var s = await RequestAsync(userId, HttpMethod.Get, $"/series/{seriesId}", ct: ct);
        var info = new SeriesInfo(Decode(s.Str("title")), s.BoolOrNull("completed"), FloorInt(s, "latest_chapter"));
        _seriesInfo[seriesId] = (Now, info);
        return info;
    }

    async Task<double?> RatingAsync(int userId, long seriesId, CancellationToken ct) {
        if (!_ratings.TryGetValue(userId, out var snapshot) || Now - snapshot.BuiltAt >= RatingSnapshotTtl) {
            if (_ratingFailedAt.TryGetValue(userId, out var failedAt) && Now - failedAt < RatingFailureTtl) return null;
            var writesBefore = _ratingWrites.GetValueOrDefault(userId);
            Dictionary<long, double> ratings = [];
            HashSet<long> seen = [];
            try {
                foreach (var listId in FixedLists)
                    await ReadListAsync(userId, listId, result => {
                        if (result.Obj("record").Obj("series").Long("id") is not { } id || !seen.Add(id)) return false;
                        if (result.Obj("metadata").Dbl("user_rating") is double rating and > 0) ratings[id] = rating;
                        return true;
                    }, ct);
            } catch (TrackerException) { _ratingFailedAt[userId] = Now; throw; }
            _ratingFailedAt.TryRemove(userId, out _);
            if (_ratingWrites.GetValueOrDefault(userId) != writesBefore) return null;
            snapshot = (Now, ratings);
            _ratings[userId] = snapshot;
        }
        return snapshot.Ratings.TryGetValue(seriesId, out var score) ? score : null;
    }

    async Task<int?> CurrentListAsync(int userId, long seriesId, CancellationToken ct) {
        if (_listIds.TryGetValue((userId, seriesId), out var cached)) return cached;
        try { return ListIdOf(await RequestAsync(userId, HttpMethod.Get, $"/lists/series/{seriesId}", auth: true, ct: ct)); }
        catch (TrackerEntryNotFoundException) { return null; }
    }

    static int TargetList(ScrobbleWrite w, int? current) => w.KeepStatus && current is { } kept ? kept : InternalToList[w.Status];
    static JsonObject ListItem(long seriesId, int listId, int chapter, int volume) {
        var progress = new JsonObject { ["chapter"] = Max(chapter, 0) };
        if (volume > 0) progress["volume"] = volume;
        return new JsonObject { ["series"] = new JsonObject { ["id"] = seriesId }, ["list_id"] = listId, ["status"] = progress };
    }

    public override async Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status, CancellationToken ct = default, bool keepStatus = false) {
        var seriesId = SeriesIdOf(remoteId);
        var currentList = await CurrentListAsync(userId, seriesId, ct);
        var listId = TargetList(new ScrobbleWrite(remoteId, chapter, volume, status, keepStatus), currentList);
        var body = new JsonArray { ListItem(seriesId, listId, chapter, volume) };
        if (currentList is not null)
            try {
                await ListWriteAsync(userId, () => RequestAsync(userId, HttpMethod.Post, "/lists/series/update", body.DeepClone(), true, ct: ct), ct);
                _listIds[(userId, seriesId)] = listId;
                return;
            } catch (TrackerException e) when (e is TrackerEntryNotFoundException or StatusException { Status: 400 }) {
                Logger.LogInformation("MangaUpdates update of {SeriesId} refused, adding instead: {Error}", seriesId, e.Message);
            }
        await ListWriteAsync(userId, () => RequestAsync(userId, HttpMethod.Post, "/lists/series", body, true, ct: ct), ct);
        _listIds[(userId, seriesId)] = listId;
    }

    public async Task<IReadOnlyList<Exception?>> UpdateManyAsync(int userId, IReadOnlyList<ScrobbleWrite> writes, CancellationToken ct = default) {
        var errors = new Exception?[writes.Count];
        var seriesIds = new long[writes.Count];
        var listIds = new int[writes.Count];
        List<int> updates = [], adds = [];
        for (var i = 0; i < writes.Count; i++)
            try {
                seriesIds[i] = SeriesIdOf(writes[i].RemoteId);
                var currentList = await CurrentListAsync(userId, seriesIds[i], ct);
                listIds[i] = TargetList(writes[i], currentList);
                (currentList is null ? adds : updates).Add(i);
            } catch (TrackerException e) { errors[i] = e; }
        await SendBatchAsync("/lists/series/update", updates);
        await SendBatchAsync("/lists/series", adds);
        return errors;
        async Task SendBatchAsync(string path, List<int> indexes) {
            if (indexes.Count == 0) return;
            var body = new JsonArray();
            foreach (var i in indexes) body.Add(ListItem(seriesIds[i], listIds[i], writes[i].Chapter, writes[i].Volume));
            try {
                await ListWriteAsync(userId, () => RequestAsync(userId, HttpMethod.Post, path, body, true, ct: ct), ct);
                foreach (var i in indexes) _listIds[(userId, seriesIds[i])] = listIds[i];
            } catch (TrackerException e) when (e is TrackerEntryNotFoundException or StatusException { Status: 400 }) {
                Logger.LogInformation("MangaUpdates batch write refused, writing one at a time: {Error}", e.Message);
                foreach (var i in indexes)
                    try { await UpdateAsync(userId, writes[i].RemoteId, writes[i].Chapter, writes[i].Volume, writes[i].Status, ct, writes[i].KeepStatus); }
                    catch (TrackerException single) { errors[i] = single; }
            } catch (TrackerException e) { foreach (var i in indexes) errors[i] = e; }
        }
    }

    public override async Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) {
        var seriesId = SeriesIdOf(remoteId);
        if (score <= 0)
            await RequestAsync(userId, HttpMethod.Delete, $"/series/{seriesId}/rating", auth: true, relogin: Relogin.IfStale, ct: ct);
        else
            await RequestAsync(userId, HttpMethod.Put, $"/series/{seriesId}/rating", new JsonObject { ["rating"] = TrackerScore.Tenths(score) }, true, Relogin.IfStale, ct: ct);
        _ratingWrites.AddOrUpdate(userId, 1, (_, n) => n + 1);
        _ratings.TryRemove(userId, out _);
        _ratingFailedAt.TryRemove(userId, out _);
    }

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(int userId, string title, CancellationToken ct = default) {
        var q = title.Length > 80 ? title[..80].Trim() : title.Trim();
        if (q.Length < 3) return [];
        var data = await RequestAsync(userId, HttpMethod.Post, "/series/search", new JsonObject { ["search"] = q, ["page"] = 1, ["perpage"] = 6 }, ct: ct);
        List<ScrobbleCandidate> results = [];
        foreach (var item in data.ArrItems("results")) {
            var record = item.Obj("record");
            if (record.ValueKind != JsonValueKind.Object || SlugOf(record.Long("series_id"), record.Str("url")) is not { } slug) continue;
            var name = Decode(record.Str("title"));
            var hit = Decode(item.Str("hit_title"));
            if (name.Length == 0) (name, hit) = (hit, "");
            if (name.Length == 0) continue;
            results.Add(new ScrobbleCandidate(slug, name, hit.Length > 0 && hit != name ? [hit] : [], EntryUrl(slug)));
        }
        return results;
    }

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) {
        List<RemoteListEntry> entries = [];
        HashSet<long> seen = [];
        foreach (var listId in statuses.Where(InternalToList.ContainsKey).Select(s => InternalToList[s]).Distinct().Order()) {
            var status = StatusOf(listId);
            await ReadListAsync(userId, listId, result => {
                var series = result.Obj("record").Obj("series");
                if (series.Long("id") is not { } id || SlugOf(id, series.Str("url")) is not { } slug || !seen.Add(id)) return false;
                entries.Add(new RemoteListEntry(slug, status, Decode(series.Str("title")), MangaUpdatesId: slug));
                return true;
            }, ct);
        }
        return entries;
    }

    async Task ReadListAsync(int userId, int listId, Func<JsonElement, bool> onResult, CancellationToken ct) {
        long read = 0;
        for (var page = 1; page <= MaxPages; page++) {
            JsonElement data;
            try { data = await RequestAsync(userId, HttpMethod.Post, $"/lists/{listId}/search", new JsonObject { ["page"] = page, ["perpage"] = PageSize }, true, ct: ct); }
            catch (TrackerEntryNotFoundException) { return; }
            if (!data.TryArr("results", out var results) || results.GetArrayLength() == 0) return;
            var took = 0;
            foreach (var r in results.EnumerateArray()) if (r.ValueKind == JsonValueKind.Object && onResult(r)) took++;
            read += results.GetArrayLength();
            if (took == 0 || (data.Long("total_hits") is { } t ? read >= t : results.GetArrayLength() < PageSize)) return;
            if (page == MaxPages) Logger.LogWarning("MangaUpdates list {ListId} for user {UserId} stopped at the {Max}-page cap", listId, userId, MaxPages);
        }
    }

    public override string EntryUrl(string remoteId) => $"https://www.mangaupdates.com/series/{remoteId}";
    static string? SlugOf(long? seriesId, string? url) =>
        seriesId is long id and > 0 ? MangaUpdatesIds.ToSlug(id) : url is not null && MangaUpdatesIds.TryParse(url, out var slug) ? slug : null;
    static string Decode(string? text) => WebUtility.HtmlDecode(text ?? "").Trim();
}
