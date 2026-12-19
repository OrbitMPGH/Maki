using System.Text.Json.Nodes;
using Maki.Core.Configuration;
using static Maki.Core.Scrobbling.TrackerJson;

namespace Maki.Core.Scrobbling;

// MangaUpdates REST tracker (bearer session token; base36 slugs converted to numeric series_id at HTTP boundary).
public class MangaUpdatesTracker(
    IHttpClientFactory httpClientFactory,
    IUserSettingsStore userSettings,
    IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options,
    ILogger<MangaUpdatesTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger), IBatchScrobbleTracker
{
    private static readonly MediaTypeWithQualityHeaderValue JsonAccept = new("application/json");

    public override string Name => "mangaupdates";
    public override double ScoreStep => 0.1;
    public override string Label => "MangaUpdates";
    public override bool UsesOAuth => false;
    public int MaxBatch => 25;

    private const int ReadingList = 0, WishList = 1, CompleteList = 2, UnfinishedList = 3, OnHoldList = 4;
    private static readonly int[] FixedLists = [0, 1, 2, 3, 4];

    private static readonly Dictionary<ScrobbleStatus, int> InternalToList = new()
    {
        [ScrobbleStatus.Reading] = ReadingList,
        [ScrobbleStatus.PlanToRead] = WishList,
        [ScrobbleStatus.Completed] = CompleteList,
        [ScrobbleStatus.Paused] = OnHoldList,
        [ScrobbleStatus.Dropped] = UnfinishedList,
    };

    // MangaUpdates rejects list writes within 5s of the previous one with 412; space per user.
    internal static readonly TimeSpan WriteSpacing = TimeSpan.FromSeconds(5.5);

    private static readonly TimeSpan PreconditionRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SeriesInfoTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan RatingSnapshotTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RatingFailureTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan AuthFailureTtl = TimeSpan.FromMinutes(5);
    private const int PageSize = 100, MaxPages = 1000;

    private readonly ConcurrentDictionary<int, (DateTime CheckedAt, bool Ok)> _authCache = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _loginGates = new();
    private readonly ConcurrentDictionary<int, DateTime> _loggedInAt = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _writeGates = new();
    private readonly ConcurrentDictionary<int, DateTime> _lastWrite = new();
    private readonly ConcurrentDictionary<(int UserId, long SeriesId), int?> _listIds = new();
    private readonly ConcurrentDictionary<long, (DateTime FetchedAt, SeriesInfo Info)> _seriesInfo = new();
    private readonly ConcurrentDictionary<int, (DateTime BuiltAt, Dictionary<long, double> Ratings)> _ratings = new();
    private readonly ConcurrentDictionary<int, int> _ratingWrites = new();
    private readonly ConcurrentDictionary<int, DateTime> _ratingFailedAt = new();

    private sealed record SeriesInfo(string Title, bool? Completed, int? LatestChapter);

    private sealed class StatusException(int status, string message) : TrackerException(message)
    {
        public int Status { get; } = status;
    }

    private enum Relogin { Always, IfStale, Never }

    public override Task<bool> ConfiguredAsync(CancellationToken ct = default) => Task.FromResult(true);

    private async Task<string> AccountUsernameAsync(int userId, CancellationToken ct) =>
        (await userSettings.GetAsync(userId, SettingKeys.ScrobbleMangaUpdatesUsername, ct))?.Trim() ?? "";

    private async Task<string> PasswordAsync(int userId, CancellationToken ct) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleMangaUpdatesPassword, ct) ?? "";

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default)
    {
        if (IsBlocked) return false;
        if ((await AccountUsernameAsync(userId, ct)).Length == 0 || (await PasswordAsync(userId, ct)).Length == 0)
            return false;
        if (IsUsable(await Tokens.GetAsync(userId, Name, ct))) return true;
        if (_authCache.TryGetValue(userId, out var cached) && Now - cached.CheckedAt < AuthFailureTtl)
            return cached.Ok;

        var ok = false;
        try { await LoginAsync(userId, staleToken: null, ct); ok = true; }
        catch (TrackerException e) { Logger.LogWarning("MangaUpdates login failed: {Error}", e.Message); }

        _authCache[userId] = (Now, ok);
        return ok;
    }

    public void Forget(int userId)
    {
        _authCache.TryRemove(userId, out _);
        _loggedInAt.TryRemove(userId, out _);
        _ratings.TryRemove(userId, out _);
        _ratingFailedAt.TryRemove(userId, out _);
        foreach (var key in _listIds.Keys.Where(k => k.UserId == userId).ToList())
            _listIds.TryRemove(key, out _);
    }

    private bool RecentlyFailed(int userId) =>
        _authCache.TryGetValue(userId, out var cached) && !cached.Ok && Now - cached.CheckedAt < AuthFailureTtl;

    private bool IsUsable(ScrobbleToken? token) =>
        token is { AccessToken.Length: > 0 } && (token.ExpiresAt is null || token.ExpiresAt > Now.AddMinutes(5));

    private async Task LoginAsync(int userId, string? staleToken, CancellationToken ct)
    {
        var gate = _loginGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = await Tokens.GetAsync(userId, Name, ct);
            if (IsUsable(existing) && (staleToken is null || existing!.AccessToken != staleToken)) return;

            var body = new JsonObject
            {
                ["username"] = await AccountUsernameAsync(userId, ct),
                ["password"] = await PasswordAsync(userId, ct),
            };
            var response = await RequestAsync(userId, HttpMethod.Put, "/account/login", body, auth: false, ct: ct);
            var sessionToken = GetString(GetObject(response, "context"), "session_token");
            if (string.IsNullOrEmpty(sessionToken))
                throw new TrackerException("MangaUpdates login returned no session token");

            await Tokens.SaveAsync(new ScrobbleToken
            {
                UserId = userId,
                Service = Name,
                AccessToken = sessionToken,
                ExpiresAt = TokenExpiry(sessionToken) ?? Now.AddDays(30),
                Username = existing?.Username,
            }, ct);
            _loggedInAt[userId] = Now;
            _authCache.TryRemove(userId, out _);
            await FetchProfileAsync(userId, sessionToken, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task FetchProfileAsync(int userId, string sessionToken, CancellationToken ct)
    {
        try
        {
            // Pass token directly to avoid re-entering _loginGates via BearerAsync.
            var profile = await RequestAsync(userId, HttpMethod.Get, "/account/profile",
                bearer: sessionToken, relogin: Relogin.Never, ct: ct);
            if (await Tokens.GetAsync(userId, Name, ct) is { } token && GetString(profile, "username") is { Length: > 0 } name)
            {
                token.Username = name;
                await Tokens.SaveAsync(token, ct);
            }
        }
        catch (TrackerException e)
        {
            Logger.LogInformation("MangaUpdates profile lookup failed: {Error}", e.Message);
        }
    }

    internal static DateTime? TokenExpiry(string jwt)
    {
        var parts = jwt.Split('.');
        if (parts.Length < 2) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            return doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime
                : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private async Task<string> BearerAsync(int userId, CancellationToken ct)
    {
        var token = await Tokens.GetAsync(userId, Name, ct);
        if (IsUsable(token)) return token!.AccessToken;
        if (RecentlyFailed(userId)) throw new TrackerException("MangaUpdates login failed recently; not retrying yet");

        try { await LoginAsync(userId, token?.AccessToken, ct); }
        catch (TrackerException) { _authCache[userId] = (Now, false); throw; }

        return (await Tokens.GetAsync(userId, Name, ct))?.AccessToken
               ?? throw new TrackerException("MangaUpdates is not connected");
    }

    private async Task<JsonElement> RequestAsync(
        int userId, HttpMethod method, string path, JsonNode? jsonBody = null, bool auth = false,
        Relogin relogin = Relogin.Always, string? bearer = null, CancellationToken ct = default)
    {
        var fixedBearer = bearer;
        ThrowIfBlocked();
        var client = CreateClient();
        bool relogged = false, waitedRateLimit = false, waitedPrecondition = false, retriedTransport = false;
        while (true)
        {
            bearer = fixedBearer ?? (auth ? await BearerAsync(userId, ct) : null);

            HttpResponseMessage response;
            try
            {
                var message = new HttpRequestMessage(method, $"{options.MangaUpdatesApiUrl}{path}");
                message.Headers.Accept.Add(JsonAccept);
                if (bearer is not null) message.Headers.Authorization = new("Bearer", bearer);
                if (jsonBody is not null)
                    message.Content = new StringContent(jsonBody.ToJsonString(), Encoding.UTF8, "application/json");
                response = await client.SendAsync(message, ct);
            }
            catch (HttpRequestException e)
            {
                if (!retriedTransport) { retriedTransport = true; await Delay(TimeSpan.FromSeconds(2), ct); continue; }
                throw new TrackerException($"MangaUpdates request failed: {e.Message}", e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TrackerException("MangaUpdates request timed out", e);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 401 && bearer is not null && !relogged && MayRelogin(userId, relogin))
                {
                    relogged = true;
                    try { await LoginAsync(userId, bearer, ct); }
                    catch (TrackerException)
                    {
                        await Tokens.DeleteAsync(userId, Name, ct);
                        _authCache[userId] = (Now, false);
                        throw;
                    }
                    continue;
                }

                if (status == 429)
                {
                    var wait = RetryAfterOf(response) ?? TimeSpan.FromSeconds(5);
                    if (waitedRateLimit || wait > MaxInlineWait)
                        throw Block($"MangaUpdates rate-limited {method} {path} (429)", wait);
                    waitedRateLimit = true;
                    await Delay(wait, ct);
                    continue;
                }

                if (status == 412 && method != HttpMethod.Get && !waitedPrecondition)
                {
                    waitedPrecondition = true;
                    await Delay(PreconditionRetryDelay, ct);
                    continue;
                }

                var responseBody = await response.Content.ReadAsStringAsync(ct);
                if (IsCloudflareChallenge(response, responseBody))
                    throw Block($"MangaUpdates {method} {path} was Cloudflare-challenged");
                if (status == 404)
                    throw new TrackerEntryNotFoundException($"MangaUpdates {method} {path} not found (404)");
                if (!response.IsSuccessStatusCode)
                    throw new StatusException(status, $"MangaUpdates API {method} {path} failed ({status}): {Truncate(responseBody)}");
                if (responseBody.Length == 0) return default;

                try
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    return doc.RootElement.Clone();
                }
                catch (JsonException e)
                {
                    throw new TrackerException($"MangaUpdates {method} {path} returned invalid JSON", e);
                }
            }
        }
    }

    private bool MayRelogin(int userId, Relogin relogin) => !RecentlyFailed(userId) && relogin switch
    {
        Relogin.Always => true,
        Relogin.IfStale => !_loggedInAt.TryGetValue(userId, out var at) || Now - at > TimeSpan.FromMinutes(1),
        _ => false,
    };

    private async Task<T> ListWriteAsync<T>(int userId, Func<Task<T>> write, CancellationToken ct)
    {
        var gate = _writeGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_lastWrite.TryGetValue(userId, out var last) && last + WriteSpacing - Now is var wait && wait > TimeSpan.Zero)
                await Delay(wait, ct);
            try { return await write(); }
            finally { _lastWrite[userId] = Now; }
        }
        finally
        {
            gate.Release();
        }
    }

    private static long SeriesIdOf(string remoteId) =>
        MangaUpdatesIds.TryToSeriesId(remoteId, out var id)
            ? id
            : throw new TrackerEntryNotFoundException($"'{remoteId}' is not a MangaUpdates series id");

    public override Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default) =>
        ReadEntryAsync(userId, remoteId, withScore: false, ct);

    public override Task<RemoteEntry> GetEntryWithScoreAsync(int userId, string remoteId, CancellationToken ct = default) =>
        ReadEntryAsync(userId, remoteId, withScore: true, ct);

    private async Task<RemoteEntry> ReadEntryAsync(int userId, string remoteId, bool withScore, CancellationToken ct)
    {
        var seriesId = SeriesIdOf(remoteId);
        JsonElement? record = null;
        try { record = await RequestAsync(userId, HttpMethod.Get, $"/lists/series/{seriesId}", auth: true, ct: ct); }
        catch (TrackerEntryNotFoundException) { }

        var info = await SeriesInfoAsync(userId, seriesId, ct);
        var listId = record is { ValueKind: JsonValueKind.Object } r ? ListIdOf(r) : null;
        _listIds[(userId, seriesId)] = listId;
        if (record is not { ValueKind: JsonValueKind.Object } entry || listId is null)
            return new RemoteEntry(Title: info.Title, TotalChapters: TotalChapters(info), Releasing: !info.Completed);

        var progress = GetObject(entry, "status");
        double? score = null;
        if (withScore)
        {
            try { score = await RatingAsync(userId, seriesId, ct); }
            catch (TrackerException e) { Logger.LogWarning("MangaUpdates rating snapshot failed for user {UserId}: {Error}", userId, e.Message); }
        }

        return new RemoteEntry(
            ProgressChapter: GetFloor(progress, "chapter") ?? 0,
            ProgressVolume: GetFloor(progress, "volume") ?? 0,
            Status: StatusOf(listId.Value),
            TotalChapters: TotalChapters(info),
            Title: info.Title,
            Score: score is double rating and > 0 ? TrackerScore.Tenths(rating) : null,
            Releasing: !info.Completed);
    }

    // Only report latest_chapter as a total once completed; otherwise ongoing series look finished.
    private static int? TotalChapters(SeriesInfo info) =>
        info.Completed == true && info.LatestChapter is > 0 ? info.LatestChapter : null;

    private static ScrobbleStatus StatusOf(int listId) => listId switch
    {
        ReadingList => ScrobbleStatus.Reading,
        WishList => ScrobbleStatus.PlanToRead,
        CompleteList => ScrobbleStatus.Completed,
        OnHoldList => ScrobbleStatus.Paused,
        UnfinishedList => ScrobbleStatus.Dropped,
        _ => ScrobbleStatus.Other,
    };

    private static int? ListIdOf(JsonElement record) =>
        GetLong(record, "list_id") is { } id
            ? (int)id
            : GetString(record, "list_type") switch
            {
                "read" => ReadingList,
                "wish" => WishList,
                "complete" => CompleteList,
                "unfinished" => UnfinishedList,
                "hold" => OnHoldList,
                _ => null,
            };

    private async Task<SeriesInfo> SeriesInfoAsync(int userId, long seriesId, CancellationToken ct)
    {
        if (_seriesInfo.TryGetValue(seriesId, out var cached) && Now - cached.FetchedAt < SeriesInfoTtl)
            return cached.Info;

        var series = await RequestAsync(userId, HttpMethod.Get, $"/series/{seriesId}", ct: ct);
        var info = new SeriesInfo(
            Decode(GetString(series, "title")),
            series.ValueKind == JsonValueKind.Object && series.TryGetProperty("completed", out var c) &&
            c.ValueKind is JsonValueKind.True or JsonValueKind.False ? c.GetBoolean() : null,
            GetFloor(series, "latest_chapter"));
        _seriesInfo[seriesId] = (Now, info);
        return info;
    }

    private async Task<double?> RatingAsync(int userId, long seriesId, CancellationToken ct)
    {
        if (!_ratings.TryGetValue(userId, out var snapshot) || Now - snapshot.BuiltAt >= RatingSnapshotTtl)
        {
            if (_ratingFailedAt.TryGetValue(userId, out var failedAt) && Now - failedAt < RatingFailureTtl)
                return null;

            var writesBefore = _ratingWrites.GetValueOrDefault(userId);
            var ratings = new Dictionary<long, double>();
            var seen = new HashSet<long>();
            try
            {
                foreach (var listId in FixedLists)
                {
                    await ReadListAsync(userId, listId, result =>
                    {
                        if (GetLong(GetObject(GetObject(result, "record"), "series"), "id") is not { } id || !seen.Add(id))
                            return false;
                        if (GetDouble(GetObject(result, "metadata"), "user_rating") is double rating and > 0)
                            ratings[id] = rating;
                        return true;
                    }, ct);
                }
            }
            catch (TrackerException)
            {
                _ratingFailedAt[userId] = Now;
                throw;
            }

            _ratingFailedAt.TryRemove(userId, out _);
            if (_ratingWrites.GetValueOrDefault(userId) != writesBefore) return null;
            snapshot = (Now, ratings);
            _ratings[userId] = snapshot;
        }

        return snapshot.Ratings.TryGetValue(seriesId, out var score) ? score : null;
    }

    private async Task<int?> CurrentListAsync(int userId, long seriesId, CancellationToken ct)
    {
        if (_listIds.TryGetValue((userId, seriesId), out var cached)) return cached;
        try { return ListIdOf(await RequestAsync(userId, HttpMethod.Get, $"/lists/series/{seriesId}", auth: true, ct: ct)); }
        catch (TrackerEntryNotFoundException) { return null; }
    }

    private static int TargetList(ScrobbleWrite write, int? currentList) =>
        write.KeepStatus && currentList is { } kept ? kept : InternalToList[write.Status];

    private static JsonObject ListItem(long seriesId, int listId, int chapter, int volume)
    {
        var progress = new JsonObject { ["chapter"] = Math.Max(chapter, 0) };
        if (volume > 0) progress["volume"] = volume;
        return new JsonObject
        {
            ["series"] = new JsonObject { ["id"] = seriesId },
            ["list_id"] = listId,
            ["status"] = progress,
        };
    }

    public override async Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false)
    {
        var seriesId = SeriesIdOf(remoteId);
        var key = (userId, seriesId);
        var currentList = await CurrentListAsync(userId, seriesId, ct);
        var listId = TargetList(new ScrobbleWrite(remoteId, chapter, volume, status, keepStatus), currentList);
        var body = new JsonArray { ListItem(seriesId, listId, chapter, volume) };

        if (currentList is not null)
        {
            try
            {
                await ListWriteAsync(userId, () =>
                    RequestAsync(userId, HttpMethod.Post, "/lists/series/update", body.DeepClone(), auth: true, ct: ct), ct);
                _listIds[key] = listId;
                return;
            }
            catch (TrackerException e) when (e is TrackerEntryNotFoundException or StatusException { Status: 400 })
            {
                Logger.LogInformation("MangaUpdates update of {SeriesId} refused, adding instead: {Error}", seriesId, e.Message);
            }
        }

        await ListWriteAsync(userId, () =>
            RequestAsync(userId, HttpMethod.Post, "/lists/series", body, auth: true, ct: ct), ct);
        _listIds[key] = listId;
    }

    public async Task<IReadOnlyList<Exception?>> UpdateManyAsync(
        int userId, IReadOnlyList<ScrobbleWrite> writes, CancellationToken ct = default)
    {
        var errors = new Exception?[writes.Count];
        var seriesIds = new long[writes.Count];
        var listIds = new int[writes.Count];
        var updates = new List<int>();
        var adds = new List<int>();
        for (var i = 0; i < writes.Count; i++)
        {
            try
            {
                seriesIds[i] = SeriesIdOf(writes[i].RemoteId);
                var currentList = await CurrentListAsync(userId, seriesIds[i], ct);
                listIds[i] = TargetList(writes[i], currentList);
                (currentList is null ? adds : updates).Add(i);
            }
            catch (TrackerException e) { errors[i] = e; }
        }

        await SendBatchAsync("/lists/series/update", updates);
        await SendBatchAsync("/lists/series", adds);
        return errors;

        async Task SendBatchAsync(string path, List<int> indexes)
        {
            if (indexes.Count == 0) return;
            var body = new JsonArray();
            foreach (var i in indexes)
                body.Add(ListItem(seriesIds[i], listIds[i], writes[i].Chapter, writes[i].Volume));

            try
            {
                await ListWriteAsync(userId, () =>
                    RequestAsync(userId, HttpMethod.Post, path, body, auth: true, ct: ct), ct);
                foreach (var i in indexes) _listIds[(userId, seriesIds[i])] = listIds[i];
            }
            catch (TrackerException e) when (e is TrackerEntryNotFoundException or StatusException { Status: 400 })
            {
                Logger.LogInformation("MangaUpdates batch write refused, writing one at a time: {Error}", e.Message);
                foreach (var i in indexes)
                {
                    try
                    {
                        await UpdateAsync(userId, writes[i].RemoteId, writes[i].Chapter, writes[i].Volume,
                            writes[i].Status, ct, writes[i].KeepStatus);
                    }
                    catch (TrackerException single) { errors[i] = single; }
                }
            }
            catch (TrackerException e)
            {
                foreach (var i in indexes) errors[i] = e;
            }
        }
    }

    public override async Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default)
    {
        var seriesId = SeriesIdOf(remoteId);
        if (score <= 0)
            await RequestAsync(userId, HttpMethod.Delete, $"/series/{seriesId}/rating", auth: true, relogin: Relogin.IfStale, ct: ct);
        else
            await RequestAsync(userId, HttpMethod.Put, $"/series/{seriesId}/rating",
                new JsonObject { ["rating"] = TrackerScore.Tenths(score) }, auth: true, relogin: Relogin.IfStale, ct: ct);

        _ratingWrites.AddOrUpdate(userId, 1, (_, n) => n + 1);
        _ratings.TryRemove(userId, out _);
        _ratingFailedAt.TryRemove(userId, out _);
    }

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default)
    {
        var q = title.Length > 80 ? title[..80].Trim() : title.Trim();
        if (q.Length < 3) return [];

        var data = await RequestAsync(userId, HttpMethod.Post, "/series/search",
            new JsonObject { ["search"] = q, ["page"] = 1, ["perpage"] = 6 }, ct: ct);
        var results = new List<ScrobbleCandidate>();
        if (!TryArray(data, "results", out var items)) return results;

        foreach (var item in items.EnumerateArray())
        {
            var record = GetObject(item, "record");
            if (record.ValueKind != JsonValueKind.Object || SlugOf(GetLong(record, "series_id"), GetString(record, "url")) is not { } slug)
                continue;

            var name = Decode(GetString(record, "title"));
            var hit = Decode(GetString(item, "hit_title"));
            if (name.Length == 0) (name, hit) = (hit, "");
            if (name.Length == 0) continue;

            IReadOnlyList<string> alts = hit.Length > 0 && hit != name ? [hit] : [];
            results.Add(new ScrobbleCandidate(slug, name, alts, EntryUrl(slug)));
        }

        return results;
    }

    private static IEnumerable<int> ListsFor(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => [ReadingList],
        ScrobbleStatus.PlanToRead => [WishList],
        ScrobbleStatus.Completed => [CompleteList],
        ScrobbleStatus.Paused => [OnHoldList],
        ScrobbleStatus.Dropped => [UnfinishedList],
        _ => [],
    };

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
    {
        var entries = new List<RemoteListEntry>();
        var seen = new HashSet<long>();
        foreach (var listId in statuses.SelectMany(ListsFor).Distinct().Order())
        {
            var status = StatusOf(listId);
            await ReadListAsync(userId, listId, result =>
            {
                var series = GetObject(GetObject(result, "record"), "series");
                if (GetLong(series, "id") is not { } id || SlugOf(id, GetString(series, "url")) is not { } slug || !seen.Add(id))
                    return false;
                entries.Add(new RemoteListEntry(slug, status, Decode(GetString(series, "title")), MangaUpdatesId: slug));
                return true;
            }, ct);
        }

        return entries;
    }

    private async Task ReadListAsync(int userId, int listId, Func<JsonElement, bool> onResult, CancellationToken ct)
    {
        long read = 0;
        for (var page = 1; page <= MaxPages; page++)
        {
            JsonElement data;
            try
            {
                data = await RequestAsync(userId, HttpMethod.Post, $"/lists/{listId}/search",
                    new JsonObject { ["page"] = page, ["perpage"] = PageSize }, auth: true, ct: ct);
            }
            catch (TrackerEntryNotFoundException) { return; }

            if (!TryArray(data, "results", out var results) || results.GetArrayLength() == 0) return;

            var took = 0;
            foreach (var result in results.EnumerateArray())
                if (result.ValueKind == JsonValueKind.Object && onResult(result)) took++;

            read += results.GetArrayLength();
            var total = GetLong(data, "total_hits");
            if (took == 0 || (total is { } t ? read >= t : results.GetArrayLength() < PageSize)) return;

            if (page == MaxPages)
                Logger.LogWarning("MangaUpdates list {ListId} for user {UserId} stopped at the {Max}-page cap; the rest was not read", listId, userId, MaxPages);
        }
    }

    public override string EntryUrl(string remoteId) => $"https://www.mangaupdates.com/series/{remoteId}";

    private static string? SlugOf(long? seriesId, string? url) =>
        seriesId is long id and > 0
            ? MangaUpdatesIds.ToSlug(id)
            : url is not null && MangaUpdatesIds.TryParse(url, out var slug) ? slug : null;

    private static string Decode(string? text) => WebUtility.HtmlDecode(text ?? "").Trim();
}
