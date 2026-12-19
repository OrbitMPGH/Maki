using Maki.Core.Configuration;
using static Maki.Core.Scrobbling.TrackerJson;

namespace Maki.Core.Scrobbling;

// MyAnimeList API v2 tracker (OAuth2 PKCE-plain; auto-refreshes ~31-day tokens).
public class MalTracker(
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options,
    ILogger<MalTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger), IAnimeListSource
{
    public override string Name => "mal";
    public override string Label => "MyAnimeList";
    public override bool UsesOAuth => true;
    protected override string ErrorLabel => "MAL";

    private readonly TrackerCircuit _circuit = new("MAL");

    // MAL refresh tokens are single use; serialize per (user, service) and re-read under lock.
    private static readonly ConcurrentDictionary<(int UserId, string Service), SemaphoreSlim> RefreshLocks = new();

    private static readonly Dictionary<string, ScrobbleStatus> StatusToInternal = new()
    {
        ["reading"] = ScrobbleStatus.Reading,
        ["completed"] = ScrobbleStatus.Completed,
        ["plan_to_read"] = ScrobbleStatus.PlanToRead,
        ["on_hold"] = ScrobbleStatus.Paused,
        ["dropped"] = ScrobbleStatus.Dropped,
    };

    private static readonly Dictionary<ScrobbleStatus, string> InternalToStatus = new()
    {
        [ScrobbleStatus.Reading] = "reading",
        [ScrobbleStatus.Completed] = "completed",
        [ScrobbleStatus.PlanToRead] = "plan_to_read",
        [ScrobbleStatus.Paused] = "on_hold",
        [ScrobbleStatus.Dropped] = "dropped",
    };

    private static readonly Dictionary<string, AnimeWatchStatus> AnimeStatusToInternal = new()
    {
        ["watching"] = AnimeWatchStatus.Watching,
        ["completed"] = AnimeWatchStatus.Completed,
        ["on_hold"] = AnimeWatchStatus.OnHold,
        ["dropped"] = AnimeWatchStatus.Dropped,
        ["plan_to_watch"] = AnimeWatchStatus.Planning,
    };

    private Task<string> ClientIdAsync(CancellationToken ct) =>
        TrimmedSettingAsync(settings, SettingKeys.ScrobbleMalClientId, ct);

    private Task<string> ClientSecretAsync(CancellationToken ct) =>
        TrimmedSettingAsync(settings, SettingKeys.ScrobbleMalClientSecret, ct);

    public override async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default) =>
        await Tokens.GetAsync(userId, Name, ct) is not null;

    public async Task<string> AuthorizeUrlAsync(
        string redirectUri, string state, string codeVerifier, CancellationToken ct = default) =>
        $"{options.MalOAuthUrl}/authorize?response_type=code&client_id={Uri.EscapeDataString(await ClientIdAsync(ct))}" +
        $"&code_challenge={Uri.EscapeDataString(codeVerifier)}&code_challenge_method=plain" +
        $"&state={Uri.EscapeDataString(state)}&redirect_uri={Uri.EscapeDataString(redirectUri)}";

    public async Task ExchangeCodeAsync(
        int userId, string code, string codeVerifier, string redirectUri, CancellationToken ct = default)
    {
        using var body = await PostOAuthFormAsync($"{options.MalOAuthUrl}/token", new()
        {
            ["client_id"] = await ClientIdAsync(ct),
            ["client_secret"] = await ClientSecretAsync(ct),
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = codeVerifier,
            ["redirect_uri"] = redirectUri,
        }, "token exchange", checkCloudflare: false, ct);
        await StoreOAuthTokenAsync(userId, body, 2678400, ct);

        var me = await RequestAsync(userId, HttpMethod.Get, "/users/@me", null, ct);
        if (await Tokens.GetAsync(userId, Name, ct) is { } token)
        {
            token.Username = GetString(me, "name");
            await Tokens.SaveAsync(token, ct);
        }
    }

    private async Task RefreshAsync(int userId, string seenAccessToken, CancellationToken ct)
    {
        var gate = RefreshLocks.GetOrAdd((userId, Name), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var token = await Tokens.GetAsync(userId, Name, ct);
            if (token?.RefreshToken is null) throw new TrackerException("MAL is not connected");
            if (token.AccessToken != seenAccessToken) return;

            var sent = token.RefreshToken;
            HttpResponseMessage response;
            try
            {
                response = await CreateClient().PostAsync($"{options.MalOAuthUrl}/token", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = await ClientIdAsync(ct),
                    ["client_secret"] = await ClientSecretAsync(ct),
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = sent,
                }), ct);
            }
            catch (HttpRequestException e)
            {
                throw new TrackerException($"MAL token refresh request failed: {e.Message}", e);
            }

            using var _ = response;
            if (!response.IsSuccessStatusCode)
            {
                if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized))
                    throw new TrackerException($"MAL token refresh failed ({(int)response.StatusCode})");

                // Drop only the rejected token so a concurrent reconnect is preserved.
                if ((await Tokens.GetAsync(userId, Name, ct))?.RefreshToken == sent)
                    await Tokens.DeleteAsync(userId, Name, ct);
                throw new TrackerException($"MAL token refresh failed ({(int)response.StatusCode}), reconnect the account");
            }

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            await StoreOAuthTokenAsync(userId, body, 2678400, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private Task<JsonElement> RequestAsync(int userId, HttpMethod method, string path, HttpContent? content, CancellationToken ct) =>
        _circuit.RunAsync(() => RequestCoreAsync(userId, method, path, content, ct));

    private async Task<JsonElement> RequestCoreAsync(
        int userId, HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        var token = await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("MAL is not connected");
        if (token.ExpiresAt is { } expires && expires < DateTime.UtcNow.AddHours(1))
        {
            await RefreshAsync(userId, token.AccessToken, ct);
            token = await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("MAL is not connected");
        }

        var client = CreateClient();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            HttpResponseMessage response;
            try
            {
                var message = new HttpRequestMessage(method, $"{options.MalApiUrl}{path}") { Content = content };
                message.Headers.Authorization = new("Bearer", token.AccessToken);
                response = await client.SendAsync(message, ct);
            }
            catch (HttpRequestException e)
            {
                if (attempt == 0) { await Delay(TimeSpan.FromSeconds(2), ct); continue; }
                throw new TrackerUnreachableException($"MAL request failed: {e.Message}", e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TrackerUnreachableException("MAL request timed out", e);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 401 && attempt == 0)
                {
                    await RefreshAsync(userId, token.AccessToken, ct);
                    token = await Tokens.GetAsync(userId, Name, ct) ?? throw new TrackerException("MAL is not connected");
                    continue;
                }

                if (status == 429)
                {
                    var retryAfter = RetryAfterOf(response, positiveOnly: false) ?? TimeSpan.FromSeconds(5);
                    if (retryAfter > TimeSpan.FromSeconds(30))
                        throw new TrackerUnreachableException($"MAL API {method} {path} rate limited: Retry-After {retryAfter.TotalSeconds:F0}s exceeds the 30s cap");
                    await Delay(retryAfter < TimeSpan.Zero ? TimeSpan.Zero : retryAfter, ct);
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                if (status == 404) throw new TrackerEntryNotFoundException($"MAL {method} {path} not found (404)");
                if (!response.IsSuccessStatusCode)
                {
                    var failed = $"MAL API {method} {path} failed ({status}): {Truncate(body)}";
                    throw status >= 500 ? new TrackerUnreachableException(failed) : new TrackerException(failed);
                }

                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
        }

        throw new TrackerUnreachableException($"MAL API {method} {path} failed after retry");
    }

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default)
    {
        var data = await RequestAsync(userId, HttpMethod.Get,
            $"/manga/{remoteId}?fields=title,status,num_chapters,num_volumes,my_list_status{{status,num_chapters_read,num_volumes_read,score}}", null, ct);
        var ls = GetObject(data, "my_list_status");
        var hasStatus = ls.ValueKind == JsonValueKind.Object;
        return new RemoteEntry(
            ProgressChapter: hasStatus ? GetInt(ls, "num_chapters_read") ?? 0 : 0,
            ProgressVolume: hasStatus ? GetInt(ls, "num_volumes_read") ?? 0 : 0,
            Status: hasStatus ? StatusToInternal.GetValueOrDefault(GetString(ls, "status") ?? "", ScrobbleStatus.Other) : null,
            TotalChapters: PositiveOrNull(GetInt(data, "num_chapters")),
            TotalVolumes: PositiveOrNull(GetInt(data, "num_volumes")),
            Title: GetString(data, "title") ?? "",
            Score: hasStatus ? PositiveOrNull(GetInt(ls, "score")) : null,
            Releasing: GetString(data, "status") switch
            {
                "currently_publishing" or "on_hiatus" or "not_yet_published" => true,
                "finished" or "discontinued" => false,
                _ => null,
            });
    }

    public override Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false)
    {
        var form = new Dictionary<string, string>
        {
            ["status"] = InternalToStatus[status],
            ["num_chapters_read"] = chapter.ToString(),
        };
        if (volume > 0) form["num_volumes_read"] = volume.ToString();
        return RequestAsync(userId, HttpMethod.Put, $"/manga/{remoteId}/my_list_status", new FormUrlEncodedContent(form), ct);
    }

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        RequestAsync(userId, HttpMethod.Put, $"/manga/{remoteId}/my_list_status",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["score"] = TrackerScore.Whole(score).ToString() }), ct);

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default)
    {
        var q = title.Length > 64 ? title[..64].Trim() : title.Trim();
        if (q.Length < 3) return [];

        var data = await RequestAsync(userId, HttpMethod.Get,
            $"/manga?q={Uri.EscapeDataString(q)}&limit=6&fields=alternative_titles,media_type", null, ct);
        var results = new List<ScrobbleCandidate>();
        if (!TryArray(data, "data", out var items)) return results;

        foreach (var item in items.EnumerateArray())
        {
            var node = GetObject(item, "node");
            if (node.ValueKind != JsonValueKind.Object) continue;

            var names = new List<string?>();
            var alt = GetObject(node, "alternative_titles");
            if (alt.ValueKind == JsonValueKind.Object)
            {
                names.AddRange([GetString(alt, "en"), GetString(alt, "ja")]);
                if (TryArray(alt, "synonyms", out var synonyms))
                    names.AddRange(synonyms.EnumerateArray().Select(s => s.GetString()));
            }

            var id = node.GetProperty("id").GetInt32().ToString(CultureInfo.InvariantCulture);
            results.Add(new ScrobbleCandidate(
                id, GetString(node, "title") ?? "",
                names.Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToList(),
                EntryUrl(id),
                Novel: GetString(node, "media_type") is "novel" or "light_novel"));
        }

        return results;
    }

    private static IEnumerable<string> RemoteStatusesFor(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => ["reading"],
        ScrobbleStatus.Completed => ["completed"],
        ScrobbleStatus.PlanToRead => ["plan_to_read"],
        ScrobbleStatus.Paused => ["on_hold"],
        ScrobbleStatus.Dropped => ["dropped"],
        _ => [],
    };

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
    {
        const int pageSize = 1000, maxOffset = 50_000;
        var entries = new List<RemoteListEntry>();
        var seen = new HashSet<long>();
        foreach (var remoteStatus in statuses.SelectMany(RemoteStatusesFor).Distinct())
        {
            var truncated = false;
            for (var offset = 0; offset < maxOffset; offset += pageSize)
            {
                var data = await RequestAsync(userId, HttpMethod.Get,
                    $"/users/@me/mangalist?status={remoteStatus}&fields=list_status&nsfw=true&limit={pageSize}&offset={offset}", null, ct);
                if (TryArray(data, "data", out var rows))
                {
                    foreach (var row in rows.EnumerateArray())
                    {
                        var node = GetObject(row, "node");
                        if (GetInt(node, "id") is not { } mangaId || !seen.Add(mangaId)) continue;

                        var listStatus = GetString(GetObject(row, "list_status"), "status");
                        var status = StatusToInternal.GetValueOrDefault(listStatus ?? remoteStatus, ScrobbleStatus.Other);
                        if (!statuses.Contains(status)) continue;

                        entries.Add(new RemoteListEntry(
                            mangaId.ToString(CultureInfo.InvariantCulture), status, GetString(node, "title") ?? "", MalId: mangaId));
                    }
                }

                var hasNext = GetString(GetObject(data, "paging"), "next") is not null;
                truncated = hasNext && offset + pageSize >= maxOffset;
                if (!hasNext) break;
            }

            if (truncated)
                Logger.LogWarning("MAL {Status} list for user {UserId} stopped at the {Max}-entry cap ({Count} entries); the rest of the list was not read", remoteStatus, userId, maxOffset, entries.Count);
        }

        return entries;
    }

    public override string EntryUrl(string remoteId) => $"https://myanimelist.net/manga/{remoteId}";

    public async Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default)
    {
        const int pageSize = 1000, maxOffset = 20_000;
        var entries = new List<AnimeListEntry>();
        var seen = new HashSet<long>();
        var truncated = false;
        for (var offset = 0; offset < maxOffset; offset += pageSize)
        {
            var data = await RequestAsync(userId, HttpMethod.Get,
                $"/users/@me/animelist?fields=list_status,media_type,num_episodes,start_date,end_date&nsfw=true&limit={pageSize}&offset={offset}", null, ct);
            if (!TryArray(data, "data", out var rows)) break;

            var count = 0;
            foreach (var row in rows.EnumerateArray())
            {
                count++;
                var node = GetObject(row, "node");
                if (GetInt(node, "id") is not { } animeId || !seen.Add(animeId)) continue;

                var ls = GetObject(row, "list_status");
                var hasStatus = ls.ValueKind == JsonValueKind.Object;
                entries.Add(new AnimeListEntry(
                    animeId,
                    GetString(node, "title") ?? "",
                    hasStatus ? PositiveOrNull(GetInt(ls, "score")) : null,
                    hasStatus
                        ? AnimeStatusToInternal.GetValueOrDefault(GetString(ls, "status") ?? "", AnimeWatchStatus.Planning)
                        : AnimeWatchStatus.Planning,
                    MalAnimeId: animeId,
                    Format: AnimeListFields.NormalizeFormat(GetString(node, "media_type")),
                    StartDate: AnimeListFields.ParseFullDate(GetString(node, "start_date")),
                    EndDate: AnimeListFields.ParseFullDate(GetString(node, "end_date")),
                    Episodes: PositiveOrNull(GetInt(node, "num_episodes")),
                    Progress: hasStatus ? GetInt(ls, "num_episodes_watched") : null,
                    ListUpdatedAtUtc: hasStatus ? AnimeListFields.ParseTimestamp(GetString(ls, "updated_at")) : null));
            }

            truncated = count >= pageSize && offset + pageSize >= maxOffset;
            if (count < pageSize) break;
        }

        if (truncated)
            Logger.LogWarning("MAL anime list for user {UserId} stopped at the {Max}-entry cap ({Count} entries); the rest of the list was not read", userId, maxOffset, entries.Count);

        return new AnimeListResult(entries, truncated);
    }

    // MAL v2 exposes no anime-to-manga relations; resolve via AniList's public GraphQL using idMal.
    public async Task<AnimeRelatedManga?> RelatedMangaAsync(int userId, long animeId, CancellationToken ct = default)
    {
        const string query = "query($idMal:Int){ Media(idMal:$idMal, type:ANIME){ relations { edges { relationType node { id idMal type format } } } } }";
        var data = await QueryAniListAsync(query, new { idMal = (int)animeId }, ct);
        return data is { } d && GetObject(d, "Media") is { ValueKind: JsonValueKind.Object } media &&
               AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media)) is { } p
            ? new AnimeRelatedManga(p.Id, p.IdMal)
            : null;
    }

    private async Task<JsonElement?> QueryAniListAsync(string query, object variables, CancellationToken ct)
    {
        var client = CreateClient();
        var waited429 = false;
        while (true)
        {
            HttpResponseMessage response;
            try
            {
                response = await client.PostAsJsonAsync(options.AniListApiUrl, new { query, variables }, ct);
            }
            catch (HttpRequestException e)
            {
                throw new HttpRequestException($"AniList relation lookup failed: {e.Message}", e);
            }

            using var _ = response;
            if ((int)response.StatusCode == 429)
            {
                if (!waited429)
                {
                    waited429 = true;
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                    await Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct);
                    continue;
                }
                throw new HttpRequestException($"AniList relation lookup failed ({(int)response.StatusCode}): rate limited again");
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            var hasErrors = HasErrors(body);
            // 404 + GraphQL errors means no Media has this idMal (a confirmed miss, not a transport error).
            if (response.StatusCode == HttpStatusCode.NotFound && hasErrors) return null;
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"AniList relation lookup failed ({(int)response.StatusCode}): {Truncate(body)}");
            if (hasErrors)
                throw new HttpRequestException($"AniList relation lookup returned errors: {Truncate(body)}");

            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("data", out var payload) ? payload.Clone() : null;
        }
    }

    private static bool HasErrors(string body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.TryGetProperty("errors", out var e) && e.ValueKind != JsonValueKind.Null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
