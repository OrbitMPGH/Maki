using System.Text.Json.Nodes;
using Maki.Core.Configuration;
using static Maki.Core.Scrobbling.TrackerJson;

namespace Maki.Core.Scrobbling;

// Kitsu JSON:API tracker (OAuth2 password grant; lazy login on AuthenticatedAsync).
public class KitsuTracker(
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    IUserSettingsStore userSettings,
    IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options,
    ILogger<KitsuTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger)
{
    private static readonly MediaTypeHeaderValue JsonApiContentType = new("application/vnd.api+json");
    private static readonly MediaTypeWithQualityHeaderValue JsonApiAcceptType = new("application/vnd.api+json");

    public override string Name => "kitsu";
    public override double ScoreStep => 0.5;
    public override string Label => "Kitsu";
    public override bool UsesOAuth => false;

    private static readonly Dictionary<string, ScrobbleStatus> StatusToInternal = new()
    {
        ["current"] = ScrobbleStatus.Reading,
        ["completed"] = ScrobbleStatus.Completed,
        ["planned"] = ScrobbleStatus.PlanToRead,
        ["on_hold"] = ScrobbleStatus.Paused,
        ["dropped"] = ScrobbleStatus.Dropped,
    };

    private static readonly Dictionary<ScrobbleStatus, string> InternalToStatus = new()
    {
        [ScrobbleStatus.Reading] = "current",
        [ScrobbleStatus.Completed] = "completed",
        [ScrobbleStatus.PlanToRead] = "planned",
        [ScrobbleStatus.Paused] = "on_hold",
        [ScrobbleStatus.Dropped] = "dropped",
    };

    private readonly ConcurrentDictionary<int, string> _cachedUserId = new();
    private readonly ConcurrentDictionary<int, (DateTime CheckedAt, bool Ok)> _authCache = new();
    private readonly ConcurrentDictionary<(int UserId, string MangaId), string> _entryIds = new();

    private Task<string> ClientIdAsync(CancellationToken ct) =>
        TrimmedSettingAsync(settings, SettingKeys.ScrobbleKitsuClientId, ct);

    private Task<string> ClientSecretAsync(CancellationToken ct) =>
        TrimmedSettingAsync(settings, SettingKeys.ScrobbleKitsuClientSecret, ct);

    private async Task<string> EmailAsync(int userId, CancellationToken ct) =>
        (await userSettings.GetAsync(userId, SettingKeys.ScrobbleKitsuEmail, ct))?.Trim() ?? "";

    private async Task<string> PasswordAsync(int userId, CancellationToken ct) =>
        await userSettings.GetAsync(userId, SettingKeys.ScrobbleKitsuPassword, ct) ?? "";

    public override async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;

    public void Forget(int userId)
    {
        _cachedUserId.TryRemove(userId, out _);
        _authCache.TryRemove(userId, out _);
        foreach (var key in _entryIds.Keys.Where(k => k.UserId == userId).ToList())
            _entryIds.TryRemove(key, out _);
    }

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default)
    {
        if (IsBlocked) return false;
        if (!await ConfiguredAsync(ct) ||
            (await EmailAsync(userId, ct)).Length == 0 || (await PasswordAsync(userId, ct)).Length == 0)
            return false;

        var token = await Tokens.GetAsync(userId, Name, ct);
        if (token is { AccessToken.Length: > 0 } && (token.ExpiresAt is null || token.ExpiresAt > Now.AddMinutes(5)))
            return true;

        if (token?.RefreshToken is not null)
        {
            try { await RefreshAsync(userId, token.RefreshToken, ct); return true; }
            catch (TrackerException e) { Logger.LogInformation("Kitsu token refresh failed, will re-login: {Error}", e.Message); }
        }

        if (_authCache.TryGetValue(userId, out var cached) && Now - cached.CheckedAt < TimeSpan.FromMinutes(5))
            return cached.Ok;

        var ok = false;
        try { await LoginAsync(userId, ct); ok = true; }
        catch (TrackerException e) { Logger.LogWarning("Kitsu login failed: {Error}", e.Message); }

        _authCache[userId] = (Now, ok);
        return ok;
    }

    private async Task LoginAsync(int userId, CancellationToken ct)
    {
        using var body = await PostOAuthFormAsync($"{options.KitsuOAuthUrl}/token", new()
        {
            ["grant_type"] = "password",
            ["username"] = await EmailAsync(userId, ct),
            ["password"] = await PasswordAsync(userId, ct),
            ["client_id"] = await ClientIdAsync(ct),
            ["client_secret"] = await ClientSecretAsync(ct),
        }, "login", checkCloudflare: true, ct);
        await StoreOAuthTokenAsync(userId, body, 2591940, ct);
        _cachedUserId.TryRemove(userId, out _);
        await FetchProfileAsync(userId, ct);
    }

    private async Task RefreshAsync(int userId, string refreshToken, CancellationToken ct)
    {
        using var body = await PostOAuthFormAsync($"{options.KitsuOAuthUrl}/token", new()
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = await ClientIdAsync(ct),
            ["client_secret"] = await ClientSecretAsync(ct),
        }, "token refresh", checkCloudflare: true, ct);
        await StoreOAuthTokenAsync(userId, body, 2591940, ct);
    }

    private async Task<string> FetchProfileAsync(int userId, CancellationToken ct)
    {
        var data = await RequestAsync(userId, HttpMethod.Get, "/users?filter[self]=true&fields[users]=name", auth: true, ct: ct);
        var user = FirstElement(data, "data") ?? throw new TrackerException("Kitsu profile lookup returned no user");
        var id = user.GetProperty("id").GetString() ?? throw new TrackerException("Kitsu profile has no id");
        var name = GetString(GetObject(user, "attributes"), "name");

        _cachedUserId[userId] = id;
        if (await Tokens.GetAsync(userId, Name, ct) is { } token)
        {
            token.Username = name;
            await Tokens.SaveAsync(token, ct);
        }

        return id;
    }

    private async Task<string> RemoteUserIdAsync(int userId, CancellationToken ct) =>
        _cachedUserId.TryGetValue(userId, out var id) ? id : await FetchProfileAsync(userId, ct);

    private async Task<JsonElement> RequestAsync(
        int userId, HttpMethod method, string path, bool auth = false, JsonObject? jsonBody = null,
        CancellationToken ct = default)
    {
        ThrowIfBlocked();
        var client = CreateClient();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            string? bearer = null;
            if (auth)
                bearer = (await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("Kitsu is not connected")).AccessToken;

            HttpResponseMessage response;
            try
            {
                var message = new HttpRequestMessage(method, $"{options.KitsuApiUrl}{path}");
                message.Headers.Accept.Add(JsonApiAcceptType);
                if (bearer is not null) message.Headers.Authorization = new("Bearer", bearer);
                if (jsonBody is not null)
                {
                    message.Content = new StringContent(jsonBody.ToJsonString());
                    message.Content.Headers.ContentType = JsonApiContentType;
                }
                response = await client.SendAsync(message, ct);
            }
            catch (HttpRequestException e)
            {
                if (attempt == 0) { await Delay(TimeSpan.FromSeconds(2), ct); continue; }
                throw new TrackerException($"Kitsu request failed: {e.Message}", e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TrackerException("Kitsu request timed out", e);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 401 && auth && attempt == 0)
                {
                    var token = await Tokens.GetAsync(userId, Name, ct);
                    if (token?.RefreshToken is not null) await RefreshAsync(userId, token.RefreshToken, ct);
                    else await LoginAsync(userId, ct);
                    continue;
                }

                if (status == 429)
                {
                    var wait = RetryAfterOf(response) ?? TimeSpan.FromSeconds(5);
                    if (attempt > 0 || wait > MaxInlineWait)
                        throw Block($"Kitsu rate-limited {method} {path} (429)", wait);
                    await Delay(wait, ct);
                    continue;
                }

                var responseBody = await response.Content.ReadAsStringAsync(ct);
                if (IsCloudflareChallenge(response, responseBody))
                    throw Block($"Kitsu {method} {path} was Cloudflare-challenged");
                if (status == 404)
                    throw new TrackerEntryNotFoundException($"Kitsu {method} {path} not found (404)");
                if (!response.IsSuccessStatusCode)
                    throw new TrackerException($"Kitsu API {method} {path} failed ({status}): {Truncate(responseBody)}");
                if (responseBody.Length == 0) return default;

                using var doc = JsonDocument.Parse(responseBody);
                return doc.RootElement.Clone();
            }
        }

        throw new TrackerException($"Kitsu API {method} {path} failed after retry");
    }

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default)
    {
        var remoteUserId = await RemoteUserIdAsync(userId, ct);
        var lib = await RequestAsync(userId, HttpMethod.Get,
            $"/library-entries?filter[userId]={remoteUserId}&filter[kind]=manga&filter[mangaId]={remoteId}" +
            "&fields[libraryEntries]=status,progress,ratingTwenty&include=media&fields[manga]=canonicalTitle,chapterCount,volumeCount",
            auth: true, ct: ct);

        var entry = FirstElement(lib, "data");
        var hasEntry = entry is not null;
        var entryAttrs = entry is { } e ? GetObject(e, "attributes") : default;

        if (entry is { } withId && GetString(withId, "id") is { } entryId) _entryIds[(userId, remoteId)] = entryId;
        else _entryIds.TryRemove((userId, remoteId), out _);

        var attrs = FirstElement(lib, "included") is { } media ? GetObject(media, "attributes") : default;
        if (attrs.ValueKind != JsonValueKind.Object)
        {
            var manga = await RequestAsync(userId, HttpMethod.Get,
                $"/manga/{remoteId}?fields[manga]=canonicalTitle,chapterCount,volumeCount", ct: ct);
            attrs = GetObject(GetObject(manga, "data"), "attributes");
        }

        return new RemoteEntry(
            ProgressChapter: hasEntry ? GetInt(entryAttrs, "progress") ?? 0 : 0,
            ProgressVolume: 0,
            Status: hasEntry ? StatusToInternal.GetValueOrDefault(GetString(entryAttrs, "status") ?? "", ScrobbleStatus.Other) : null,
            TotalChapters: PositiveOrNull(GetInt(attrs, "chapterCount")),
            TotalVolumes: PositiveOrNull(GetInt(attrs, "volumeCount")),
            Title: GetString(attrs, "canonicalTitle") ?? "",
            Score: hasEntry && GetInt(entryAttrs, "ratingTwenty") is > 0 and { } rt ? Math.Clamp(rt / 2.0, 1, 10) : null);
    }

    public override Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false) =>
        UpsertLibraryEntryAsync(userId, remoteId, new JsonObject { ["status"] = InternalToStatus[status], ["progress"] = chapter }, ct);

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        UpsertLibraryEntryAsync(userId, remoteId, new JsonObject { ["ratingTwenty"] = TrackerScore.KitsuTwenty(score) }, ct);

    private async Task UpsertLibraryEntryAsync(int userId, string mangaId, JsonObject attributes, CancellationToken ct)
    {
        var remoteUserId = await RemoteUserIdAsync(userId, ct);
        var key = (userId, mangaId);
        if (!_entryIds.TryGetValue(key, out var existingId))
        {
            var data = await RequestAsync(userId, HttpMethod.Get,
                $"/library-entries?filter[userId]={remoteUserId}&filter[kind]=manga&filter[mangaId]={mangaId}&fields[libraryEntries]=id",
                auth: true, ct: ct);
            existingId = FirstElement(data, "data") is { } entry ? GetString(entry, "id") : null;
        }

        if (existingId is not null)
        {
            var body = new JsonObject
            {
                ["data"] = new JsonObject { ["id"] = existingId, ["type"] = "libraryEntries", ["attributes"] = attributes.DeepClone() },
            };
            try
            {
                await RequestAsync(userId, HttpMethod.Patch, $"/library-entries/{existingId}", auth: true, jsonBody: body, ct: ct);
                _entryIds[key] = existingId;
                return;
            }
            catch (TrackerEntryNotFoundException)
            {
                // Entry deleted on Kitsu since cached; fall through to create instead of dropping series mapping.
                _entryIds.TryRemove(key, out _);
            }
        }

        var createBody = new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["type"] = "libraryEntries",
                ["attributes"] = attributes,
                ["relationships"] = new JsonObject
                {
                    ["user"] = new JsonObject { ["data"] = new JsonObject { ["id"] = remoteUserId, ["type"] = "users" } },
                    ["media"] = new JsonObject { ["data"] = new JsonObject { ["id"] = mangaId, ["type"] = "manga" } },
                },
            },
        };
        var created = await RequestAsync(userId, HttpMethod.Post, "/library-entries", auth: true, jsonBody: createBody, ct: ct);
        if (GetString(GetObject(created, "data"), "id") is { } createdId)
            _entryIds[key] = createdId;
    }

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default)
    {
        var q = title.Length > 80 ? title[..80].Trim() : title.Trim();
        if (q.Length < 3) return [];

        var data = await RequestAsync(userId, HttpMethod.Get,
            $"/manga?filter[text]={Uri.EscapeDataString(q)}&page[limit]=6&fields[manga]=canonicalTitle,titles,slug", ct: ct);
        var results = new List<ScrobbleCandidate>();
        if (!TryArray(data, "data", out var items)) return results;

        foreach (var item in items.EnumerateArray())
        {
            var attrs = GetObject(item, "attributes");
            if (attrs.ValueKind != JsonValueKind.Object) continue;

            var names = new List<string?> { GetString(attrs, "canonicalTitle") };
            var titles = GetObject(attrs, "titles");
            if (titles.ValueKind == JsonValueKind.Object)
                names.AddRange(titles.EnumerateObject().Select(t => t.Value.ValueKind == JsonValueKind.String ? t.Value.GetString() : null));

            var id = item.GetProperty("id").GetString() ?? "";
            var distinct = names.Where(n => !string.IsNullOrEmpty(n)).Cast<string>().Distinct().ToList();
            if (distinct.Count == 0) continue;

            results.Add(new ScrobbleCandidate(id, distinct[0], distinct[1..], $"https://kitsu.app/manga/{GetString(attrs, "slug") ?? id}"));
        }

        return results;
    }

    private static IEnumerable<string> RemoteStatusesFor(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => ["current"],
        ScrobbleStatus.Completed => ["completed"],
        ScrobbleStatus.PlanToRead => ["planned"],
        ScrobbleStatus.Paused => ["on_hold"],
        ScrobbleStatus.Dropped => ["dropped"],
        _ => [],
    };

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
    {
        if (statuses.Count == 0) return [];

        var remoteUserId = await RemoteUserIdAsync(userId, ct);
        var statusFilter = string.Join(",", statuses.SelectMany(RemoteStatusesFor).Distinct());
        const int pageSize = 500, maxOffset = 100_000;
        var entries = new List<RemoteListEntry>();
        var seen = new HashSet<long>();
        var truncated = false;
        for (var offset = 0; offset < maxOffset; offset += pageSize)
        {
            var data = await RequestAsync(userId, HttpMethod.Get,
                $"/library-entries?filter[userId]={remoteUserId}&filter[kind]=manga&filter[status]={statusFilter}" +
                "&include=manga,manga.mappings&fields[libraryEntries]=status,manga" +
                $"&fields[manga]=canonicalTitle,mappings&fields[mappings]=externalSite,externalId&page[limit]={pageSize}&page[offset]={offset}",
                auth: true, ct: ct);
            if (!TryArray(data, "data", out var rows) || rows.GetArrayLength() == 0) break;

            var included = new Dictionary<(string Type, string Id), JsonElement>();
            if (TryArray(data, "included", out var inc))
            {
                foreach (var item in inc.EnumerateArray())
                    if (GetString(item, "type") is { } type && GetString(item, "id") is { } id)
                        included[(type, id)] = item;
            }

            foreach (var row in rows.EnumerateArray())
            {
                var status = StatusToInternal.GetValueOrDefault(GetString(GetObject(row, "attributes"), "status") ?? "", ScrobbleStatus.Other);
                var mangaId = RelationshipIds(row, "manga").FirstOrDefault();
                if (mangaId is null || !long.TryParse(mangaId, out var kitsuId) || !statuses.Contains(status) || !seen.Add(kitsuId))
                    continue;

                long? malId = null, aniListId = null;
                var title = "";
                if (included.TryGetValue(("manga", mangaId), out var manga))
                {
                    title = GetString(GetObject(manga, "attributes"), "canonicalTitle") ?? "";
                    foreach (var mappingId in RelationshipIds(manga, "mappings"))
                    {
                        if (!included.TryGetValue(("mappings", mappingId), out var mapping)) continue;
                        var mapAttrs = GetObject(mapping, "attributes");
                        if (!long.TryParse(GetString(mapAttrs, "externalId"), out var externalId)) continue;
                        switch (GetString(mapAttrs, "externalSite"))
                        {
                            case "myanimelist/manga": malId ??= externalId; break;
                            case "anilist/manga": aniListId ??= externalId; break;
                        }
                    }
                }

                entries.Add(new RemoteListEntry(mangaId, status, title, AniListId: aniListId, MalId: malId, KitsuId: kitsuId));
            }

            var hasNext = GetString(GetObject(data, "links"), "next") is not null;
            truncated = hasNext && offset + pageSize >= maxOffset;
            if (!hasNext) break;
        }

        if (truncated)
            Logger.LogWarning("Kitsu list for user {UserId} stopped at the {Max}-entry cap ({Count} entries); the rest of the list was not read", userId, maxOffset, entries.Count);

        return entries;
    }

    private static IEnumerable<string> RelationshipIds(JsonElement resource, string relationship)
    {
        var rel = GetObject(GetObject(resource, "relationships"), relationship);
        if (rel.ValueKind != JsonValueKind.Object || !rel.TryGetProperty("data", out var data)) return [];
        return data.ValueKind switch
        {
            JsonValueKind.Object => GetString(data, "id") is { } id ? [id] : [],
            JsonValueKind.Array => data.EnumerateArray().Select(d => GetString(d, "id")).OfType<string>().ToList(),
            _ => [],
        };
    }

    public override string EntryUrl(string remoteId) => $"https://kitsu.app/manga/{remoteId}";
}
