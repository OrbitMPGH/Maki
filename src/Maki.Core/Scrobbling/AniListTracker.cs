using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Ratings;
using Microsoft.Extensions.Logging;

namespace Maki.Core.Scrobbling;

/// <summary>
/// AniList tracker (GraphQL API, OAuth2 authorization-code flow). Tokens are valid
/// for ~1 year; AniList does not issue refresh tokens for the code flow, so the
/// user reconnects when it expires.
/// </summary>
public class AniListTracker(
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options,
    ILogger<AniListTracker> logger) : IScrobbleTracker, IAnimeListSource
{
    public const string HttpClientName = "scrobble";

    public string Name => "anilist";
    public double ScoreStep => 0.1;
    public string Label => "AniList";
    public bool UsesOAuth => true;
    public bool RenewsSignIn => false;

    private static readonly Dictionary<string, ScrobbleStatus> StatusToInternal = new()
    {
        ["CURRENT"] = ScrobbleStatus.Reading,
        ["REPEATING"] = ScrobbleStatus.Reading,
        ["COMPLETED"] = ScrobbleStatus.Completed,
        ["PLANNING"] = ScrobbleStatus.PlanToRead,
        ["PAUSED"] = ScrobbleStatus.Paused,
        ["DROPPED"] = ScrobbleStatus.Dropped,
    };

    private static readonly Dictionary<ScrobbleStatus, string> InternalToStatus = new()
    {
        [ScrobbleStatus.Reading] = "CURRENT",
        [ScrobbleStatus.Completed] = "COMPLETED",
        [ScrobbleStatus.PlanToRead] = "PLANNING",
        [ScrobbleStatus.Paused] = "PAUSED",
        [ScrobbleStatus.Dropped] = "DROPPED",
    };

    public async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;

    // Trim on read so a stray space/newline in a pasted credential can't silently break auth.
    private async Task<string> ClientIdAsync(CancellationToken ct) =>
        (await settings.GetAsync(SettingKeys.ScrobbleAniListClientId, ct))?.Trim() ?? "";

    private async Task<string> ClientSecretAsync(CancellationToken ct) =>
        (await settings.GetAsync(SettingKeys.ScrobbleAniListClientSecret, ct))?.Trim() ?? "";

    public async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default)
    {
        var token = await tokens.GetAsync(userId, Name, ct);
        return token is not null && token.AccessToken.Length > 0 &&
               (token.ExpiresAt is null || token.ExpiresAt > DateTime.UtcNow);
    }

    public async Task<string?> UsernameAsync(int userId, CancellationToken ct = default) =>
        (await tokens.GetAsync(userId, Name, ct))?.Username;

    // ---- OAuth ----

    public async Task<string> AuthorizeUrlAsync(string redirectUri, string state, CancellationToken ct = default)
    {
        var clientId = await ClientIdAsync(ct);
        return $"{options.AniListOAuthUrl}/authorize?client_id={Uri.EscapeDataString(clientId)}" +
               $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code" +
               $"&state={Uri.EscapeDataString(state)}";
    }

    public async Task ExchangeCodeAsync(
        int userId, string code, string redirectUri, CancellationToken ct = default)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        HttpResponseMessage response;
        try
        {
            response = await client.PostAsJsonAsync($"{options.AniListOAuthUrl}/token", new
            {
                grant_type = "authorization_code",
                client_id = await ClientIdAsync(ct),
                client_secret = await ClientSecretAsync(ct),
                redirect_uri = redirectUri,
                code,
            }, ct);
        }
        catch (HttpRequestException e)
        {
            throw new TrackerException($"AniList token request failed: {e.Message}", e);
        }

        using var _ = response;
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new TrackerException($"AniList token exchange failed ({(int)response.StatusCode}): {Truncate(body)}");
        }

        using var json = JsonDocument.Parse(body);
        var accessToken = json.RootElement.GetProperty("access_token").GetString()
                          ?? throw new TrackerException("AniList token exchange returned no access token");
        var expiresIn = json.RootElement.TryGetProperty("expires_in", out var exp) ? exp.GetDouble() : 31536000;
        var token = new ScrobbleToken
        {
            UserId = userId,
            Service = Name,
            AccessToken = accessToken,
            RefreshToken = json.RootElement.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
        };
        // Asked with the new token before it is stored, so a profile lookup that fails leaves what was connected.
        var viewer = await QueryAsync(userId, "query { Viewer { id name } }", new { }, auth: true, ct, accessToken);
        token.Username = viewer.GetProperty("Viewer").TryGetProperty("name", out var name) ? name.GetString() : null;
        await tokens.SaveAsync(token, ct);
    }

    // ---- API ----

    private readonly TrackerCircuit _circuit = new("AniList");

    /// <param name="newToken">A token not stored yet, to use in place of the stored one.</param>
    private Task<JsonElement> QueryAsync(
        int userId, string query, object variables, bool auth, CancellationToken ct, string? newToken = null) =>
        _circuit.RunAsync(() => QueryCoreAsync(userId, query, variables, auth, newToken, ct));

    private async Task<JsonElement> QueryCoreAsync(
        int userId, string query, object variables, bool auth, string? newToken, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        var request = () =>
        {
            var message = new HttpRequestMessage(HttpMethod.Post, options.AniListApiUrl)
            {
                Content = JsonContent.Create(new { query, variables }),
            };
            return message;
        };

        var bearer = newToken;
        if (auth && bearer is null)
        {
            var token = await tokens.GetAsync(userId, Name, ct);
            if (token is null || token.AccessToken.Length == 0)
            {
                throw new TrackerException("AniList is not connected");
            }

            bearer = token.AccessToken;
        }

        // Retried here rather than by TransientRetryHandler, which only covers GET/HEAD: AniList is
        // GraphQL-over-POST, and replaying a POST blind is normally unsafe. It's safe in this one
        // case because every call is either a read or SaveMediaListEntry, which sets progress to an
        // absolute value — running it twice lands on the same state.
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var lastAttempt = attempt == maxAttempts;
            HttpResponseMessage response;
            try
            {
                var message = request();
                if (bearer is not null)
                {
                    message.Headers.Authorization = new("Bearer", bearer);
                }

                response = await client.SendAsync(message, ct);
            }
            catch (HttpRequestException e)
            {
                if (!lastAttempt)
                {
                    await Task.Delay(BackoffFor(attempt), ct);
                    continue;
                }

                throw new TrackerUnreachableException($"AniList request failed: {e.Message}", e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TrackerUnreachableException("AniList request timed out", e);
            }

            try
            {
                if ((int)response.StatusCode == 429)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                    logger.LogWarning("AniList rate limited, waiting {Wait}s", wait.TotalSeconds);
                    await Task.Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct);
                    continue;
                }

                // A 5xx is AniList having a moment, not a bad request, so worth another go.
                if ((int)response.StatusCode >= 500 && !lastAttempt)
                {
                    logger.LogWarning(
                        "AniList returned {Status}; retrying (attempt {Attempt}/{Max})",
                        (int)response.StatusCode, attempt, maxAttempts);
                    await Task.Delay(BackoffFor(attempt), ct);
                    continue;
                }

                if ((int)response.StatusCode >= 500)
                {
                    throw new TrackerUnreachableException($"AniList returned {(int)response.StatusCode}");
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                using var json = ParseOrNull(body);
                // An outage or a Cloudflare challenge answers with a page, or with a 403 that says the API is
                // off. Neither is about this request, so it counts as not reached and the tracker backs off.
                if (json is null || (int)response.StatusCode == 403)
                {
                    throw new TrackerUnreachableException($"AniList returned {(int)response.StatusCode}: {Truncate(body)}");
                }

                if (bearer is not null && IsRefusedToken((int)response.StatusCode, json.RootElement))
                {
                    if (newToken is null)
                    {
                        await DropTokenAsync(userId, bearer, ct);
                    }

                    throw new TrackerSignInRefusedException(
                        $"AniList refused the sign-in ({(int)response.StatusCode}), reconnect the account");
                }

                if (!response.IsSuccessStatusCode ||
                    (json.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null))
                {
                    var detail = Truncate(json.RootElement.TryGetProperty("errors", out var e2) ? e2.GetRawText() : body);
                    // AniList answers 404 "Not Found." when a Media id no longer resolves (deleted or
                    // merged entry). That's not transient. Surface it as actionable so the caller drops
                    // the stale mapping and re-matches, instead of erroring on the dead id every sync.
                    if ((int)response.StatusCode == 404)
                    {
                        throw new TrackerEntryNotFoundException($"AniList entry not found (404): {detail}");
                    }

                    throw new TrackerException($"AniList API error ({(int)response.StatusCode}): {detail}");
                }

                return json.RootElement.GetProperty("data").Clone();
            }
            finally
            {
                response.Dispose();
            }
        }

        throw new TrackerUnreachableException("AniList API rate limit persisted after retry");
    }

    private static JsonDocument? ParseOrNull(string body)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>AniList answers a revoked token with a 400 "Invalid token", and a 401 for other sign-in trouble.</summary>
    private static bool IsRefusedToken(int status, JsonElement root) =>
        status == 401 ||
        (status == 400 && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors) &&
         errors.GetRawText().Contains("invalid token", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Empties the stored token, unless another was stored since. The row stays, so the reader is asked to sign
    /// in again instead of looking as if they never had.
    /// </summary>
    private async Task DropTokenAsync(int userId, string refused, CancellationToken ct)
    {
        if (await tokens.GetAsync(userId, Name, ct) is { } stored && stored.AccessToken == refused)
        {
            await tokens.SaveAsync(
                new ScrobbleToken { UserId = userId, Service = Name, AccessToken = "", Username = stored.Username }, ct);
        }
    }

    /// <summary>Exponential backoff with jitter, so a fleet of scrobbles doesn't retry in lockstep.</summary>
    private static TimeSpan BackoffFor(int attempt) =>
        TimeSpan.FromSeconds(2 * Math.Pow(2, attempt - 1) * (Random.Shared.NextDouble() * 0.3 + 0.85));

    private static int MediaId(string remoteId) =>
        int.TryParse(remoteId, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : throw new TrackerEntryNotFoundException($"'{remoteId}' is not an AniList media id");

    public async Task<RemoteEntry> GetEntryAsync(
        int userId, string remoteId, CancellationToken ct = default)
    {
        var data = await QueryAsync(
            userId,
            """
            query($id:Int){ Media(id:$id, type:MANGA){
              chapters volumes status title{ romaji english }
              mediaListEntry{ status progress progressVolumes score(format: POINT_100) } } }
            """,
            new { id = MediaId(remoteId) }, auth: true, ct);
        if (data.TryGetProperty("Media", out var media) is false || media.ValueKind == JsonValueKind.Null)
        {
            throw new TrackerEntryNotFoundException($"AniList media {remoteId} not found");
        }

        var hasEntry = media.TryGetProperty("mediaListEntry", out var entry) && entry.ValueKind == JsonValueKind.Object;
        var titles = media.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        return new RemoteEntry(
            ProgressChapter: hasEntry ? GetInt(entry, "progress") ?? 0 : 0,
            ProgressVolume: hasEntry ? GetInt(entry, "progressVolumes") ?? 0 : 0,
            Status: hasEntry
                ? StatusToInternal.GetValueOrDefault(GetString(entry, "status") ?? "", ScrobbleStatus.Other)
                : null,
            Repeating: hasEntry && GetString(entry, "status") == "REPEATING",
            TotalChapters: GetInt(media, "chapters"),
            TotalVolumes: GetInt(media, "volumes"),
            Title: (titles.ValueKind == JsonValueKind.Object
                       ? GetString(titles, "english") ?? GetString(titles, "romaji")
                       : null) ?? "",
            // score(format: POINT_100) is 0-100; 0 means unrated.
            Score: hasEntry ? DecimalScoreOf(entry, "score") : null,
            Releasing: GetString(media, "status") switch
            {
                "RELEASING" or "HIATUS" or "NOT_YET_RELEASED" => true,
                "FINISHED" or "CANCELLED" => false,
                _ => null
            });
    }

    public async Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false)
    {
        var variables = new Dictionary<string, object> { ["mediaId"] = MediaId(remoteId), ["progress"] = chapter };
        if (volume > 0)
        {
            variables["progressVolumes"] = volume;
        }

        if (!keepStatus)
        {
            variables["status"] = InternalToStatus[status];
        }

        await QueryAsync(
            userId,
            keepStatus
                ? """
                  mutation($mediaId:Int,$progress:Int,$progressVolumes:Int){
                    SaveMediaListEntry(mediaId:$mediaId,progress:$progress,
                                       progressVolumes:$progressVolumes){ id } }
                  """
                : """
                  mutation($mediaId:Int,$status:MediaListStatus,$progress:Int,$progressVolumes:Int){
                    SaveMediaListEntry(mediaId:$mediaId,status:$status,progress:$progress,
                                       progressVolumes:$progressVolumes){ id } }
                  """,
            variables, auth: true, ct);
    }

    public async Task UpdateRatingAsync(
        int userId, string remoteId, double score, CancellationToken ct = default)
    {
        // scoreRaw is always on AniList's 100-point scale regardless of the user's display format.
        // Creates the list entry if one doesn't exist yet.
        var raw = TrackerScore.Hundred(score);
        await QueryAsync(
            userId,
            "mutation($mediaId:Int,$scoreRaw:Int){ SaveMediaListEntry(mediaId:$mediaId,scoreRaw:$scoreRaw){ id } }",
            new { mediaId = MediaId(remoteId), scoreRaw = raw }, auth: true, ct);
    }

    public async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default)
    {
        var data = await QueryAsync(
            userId,
            """
            query($q:String){ Page(perPage:6){
              media(search:$q, type:MANGA){
                id idMal format title{ romaji english native } synonyms } } }
            """,
            new { q = title }, auth: false, ct);
        var results = new List<ScrobbleCandidate>();
        if (data.TryGetProperty("Page", out var page) && page.TryGetProperty("media", out var media) &&
            media.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in media.EnumerateArray())
            {
                var titles = m.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
                var names = new List<string?>();
                if (titles.ValueKind == JsonValueKind.Object)
                {
                    names.AddRange([GetString(titles, "english"), GetString(titles, "romaji"), GetString(titles, "native")]);
                }

                if (m.TryGetProperty("synonyms", out var synonyms) && synonyms.ValueKind == JsonValueKind.Array)
                {
                    names.AddRange(synonyms.EnumerateArray().Select(s => s.GetString()));
                }

                var valid = names.Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToList();
                if (valid.Count == 0)
                {
                    continue;
                }

                var id = m.GetProperty("id").GetInt32().ToString(CultureInfo.InvariantCulture);
                results.Add(new ScrobbleCandidate(id, valid[0], valid.Skip(1).ToList(), $"https://anilist.co/manga/{id}",
                    Novel: GetString(m, "format") == "NOVEL"));
            }
        }

        return results;
    }

    /// <summary>AniList list statuses that map onto each internal status, for <c>status_in</c>.</summary>
    private static IEnumerable<string> RemoteStatusesFor(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => ["CURRENT", "REPEATING"],
        ScrobbleStatus.Completed => ["COMPLETED"],
        ScrobbleStatus.PlanToRead => ["PLANNING"],
        ScrobbleStatus.Paused => ["PAUSED"],
        ScrobbleStatus.Dropped => ["DROPPED"],
        _ => [],
    };

    public async Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default) =>
        (await ReadListAsync(userId, statuses, ct)).Entries;

    public async Task<RemoteList> ReadListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
    {
        if (statuses.Count == 0)
        {
            return new RemoteList([]);
        }

        var viewer = await QueryAsync(userId, "query { Viewer { id } }", new { }, auth: true, ct);
        if (!viewer.TryGetProperty("Viewer", out var v) || GetInt(v, "id") is not { } viewerId)
        {
            throw new TrackerException("AniList did not return a viewer id");
        }

        const string query = """
            query($userId:Int,$chunk:Int,$statuses:[MediaListStatus]){
              MediaListCollection(userId:$userId, type:MANGA, status_in:$statuses, chunk:$chunk,
                                  perChunk:500, sort:[MEDIA_ID]){
                hasNextChunk
                lists { entries { status score(format: POINT_100) progress updatedAt
                  startedAt { year month day } completedAt { year month day }
                  media { id idMal chapters title { romaji english } } } } } }
            """;

        var remoteStatuses = statuses.SelectMany(RemoteStatusesFor).Distinct().ToArray();
        var entries = new List<RemoteListEntry>();
        var seen = new HashSet<long>();
        const int maxChunks = 200;
        var truncated = false;
        for (var chunk = 1; chunk <= maxChunks; chunk++)
        {
            var data = await QueryAsync(
                userId, query, new { userId = viewerId, chunk, statuses = remoteStatuses }, auth: true, ct);
            if (!data.TryGetProperty("MediaListCollection", out var collection) ||
                collection.ValueKind != JsonValueKind.Object)
            {
                truncated = true;
                break;
            }

            if (!collection.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array)
            {
                truncated = true;
                break;
            }

            foreach (var row in lists.EnumerateArray()
                         .Where(l => l.TryGetProperty("entries", out var e) && e.ValueKind == JsonValueKind.Array)
                         .SelectMany(l => l.GetProperty("entries").EnumerateArray()))
            {
                if (!row.TryGetProperty("media", out var media) || media.ValueKind != JsonValueKind.Object ||
                    GetInt(media, "id") is not { } mediaId || !seen.Add(mediaId))
                {
                    continue;
                }

                var status = StatusToInternal.GetValueOrDefault(GetString(row, "status") ?? "", ScrobbleStatus.Other);
                if (!statuses.Contains(status))
                {
                    continue;
                }

                var titles = media.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
                entries.Add(new RemoteListEntry(
                    mediaId.ToString(CultureInfo.InvariantCulture),
                    status,
                    (titles.ValueKind == JsonValueKind.Object
                        ? GetString(titles, "english") ?? GetString(titles, "romaji")
                        : null) ?? "",
                    AniListId: mediaId,
                    MalId: GetInt(media, "idMal"),
                    Score: DecimalScoreOf(row, "score"),
                    Chapters: GetInt(row, "progress"),
                    TotalChapters: GetInt(media, "chapters") is { } chapters and > 0 ? chapters : null,
                    StartedOn: FuzzyDateOf(row, "startedAt"),
                    FinishedOn: FuzzyDateOf(row, "completedAt"),
                    EditedAtUtc: AnimeListFields.FromUnixSeconds(GetInt(row, "updatedAt"))));
            }

            if (collection.TryGetProperty("hasNextChunk", out var next) && next.ValueKind == JsonValueKind.True)
            {
                truncated = chunk == maxChunks;
                continue;
            }

            break;
        }

        if (truncated)
        {
            logger.LogWarning(
                "AniList manga list for user {UserId} stopped early or at the {MaxChunks}-chunk cap ({Count} entries); " +
                "the rest of the list was not read",
                userId, maxChunks, entries.Count);
        }

        return new RemoteList(entries, truncated);
    }

    /// <summary>AniList knows the MAL id for most entries — free cross-mapping.</summary>
    public async Task<string?> GetMalIdAsync(string anilistId, CancellationToken ct = default)
    {
        if (!int.TryParse(anilistId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return null;
        }

        try
        {
            // Unauthenticated, so it needs no user: any token would do and none is required.
            var data = await QueryAsync(userId: 0, "query($id:Int){ Media(id:$id, type:MANGA){ idMal } }",
                new { id }, auth: false, ct);
            return data.TryGetProperty("Media", out var media) && media.ValueKind == JsonValueKind.Object
                ? GetInt(media, "idMal")?.ToString(CultureInfo.InvariantCulture)
                : null;
        }
        catch (TrackerException)
        {
            return null;
        }
    }

    public string EntryUrl(string remoteId) => $"https://anilist.co/manga/{remoteId}";

    private static int? GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number ? p.GetInt32() : null;

    /// <summary>A POINT_100 score as 1-10 with one decimal; null when absent or 0 (unrated).</summary>
    private static double? DecimalScoreOf(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var score = RatingScale.Round(p.GetDouble() / 10.0);
        return score is >= 1 and <= 10 ? score : null;
    }

    /// <summary>Rounds a POINT_10 score (a Float) to 1–10; null when absent or 0 (unrated).</summary>
    private static int? ScoreOf(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var p) || p.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        var score = (int)Math.Round(p.GetDouble());
        return score is >= 1 and <= 10 ? score : null;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    // ---- anime list ----

    private static readonly Dictionary<string, AnimeWatchStatus> AnimeStatusToInternal = new()
    {
        ["CURRENT"] = AnimeWatchStatus.Watching,
        ["REPEATING"] = AnimeWatchStatus.Watching,
        ["COMPLETED"] = AnimeWatchStatus.Completed,
        ["PAUSED"] = AnimeWatchStatus.OnHold,
        ["DROPPED"] = AnimeWatchStatus.Dropped,
        ["PLANNING"] = AnimeWatchStatus.Planning,
    };

    /// <summary>
    /// The viewer's whole anime list, relations included, so nothing needs a second call per entry.
    /// <para>
    /// perPage is 25 rather than AniList's 50 because the relation sub-selection multiplies the
    /// query's complexity budget: 50 rows each expanding their relations is rejected outright on a
    /// large list, and a rejection costs the whole page rather than one row. The format, episode
    /// and date fields are scalars on the media node and do not move that budget.
    /// </para>
    /// </summary>
    public async Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default)
    {
        var viewer = await QueryAsync(userId, "query { Viewer { id } }", new { }, auth: true, ct);
        if (!viewer.TryGetProperty("Viewer", out var v) || GetInt(v, "id") is not { } viewerId)
        {
            throw new TrackerException("AniList did not return a viewer id");
        }

        // sort: [MEDIA_ID] because the default ordering is not stable across requests: without it a
        // list edited mid-walk shifts rows between pages, and an entry can be skipped or fetched
        // twice. Paging over a fixed key makes a page boundary mean the same thing on every call.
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
        var entries = new List<AnimeListEntry>();
        var seen = new HashSet<long>();
        var truncated = false;
        for (var page = 1; page <= maxPages; page++)
        {
            var data = await QueryAsync(userId, query, new { userId = viewerId, page }, auth: true, ct);
            if (!data.TryGetProperty("Page", out var pageNode) || pageNode.ValueKind != JsonValueKind.Object)
            {
                break;
            }

            if (pageNode.TryGetProperty("mediaList", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in list.EnumerateArray())
                {
                    var entry = ReadAnimeRow(row);
                    if (entry is not null && seen.Add(entry.AnimeId))
                    {
                        entries.Add(entry);
                    }
                }
            }

            var more = pageNode.TryGetProperty("pageInfo", out var info) &&
                       info.TryGetProperty("hasNextPage", out var next) &&
                       next.ValueKind == JsonValueKind.True;
            if (!more)
            {
                break;
            }

            truncated = page == maxPages;
        }

        if (truncated)
        {
            logger.LogWarning(
                "AniList anime list for user {UserId} stopped at the {MaxPages}-page cap ({Count} entries); " +
                "the rest of the list was not read",
                userId, maxPages, entries.Count);
        }

        return new AnimeListResult(entries, truncated);
    }

    /// <summary>
    /// Never called in practice: <see cref="ListAnimeAsync"/> already carries the relations, and the
    /// sync skips this whenever an entry says so. Implemented anyway so a caller holding the
    /// interface does not have to know which provider it has.
    /// </summary>
    public async Task<AnimeRelatedManga?> RelatedMangaAsync(
        int userId, long animeId, CancellationToken ct = default)
    {
        var data = await QueryAsync(
            userId,
            """
            query($id:Int){ Media(id:$id, type:ANIME){
              relations { edges { relationType node { id idMal type format } } } } }
            """,
            new { id = (int)animeId }, auth: true, ct);
        if (!data.TryGetProperty("Media", out var media) || media.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var pick = AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media));
        return pick is { } p ? new AnimeRelatedManga(p.Id, p.IdMal) : null;
    }

    private static AnimeListEntry? ReadAnimeRow(JsonElement row)
    {
        if (!row.TryGetProperty("media", out var media) || media.ValueKind != JsonValueKind.Object ||
            GetInt(media, "id") is not { } animeId)
        {
            return null;
        }

        var titles = media.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
        var title = (titles.ValueKind == JsonValueKind.Object
            ? GetString(titles, "english") ?? GetString(titles, "romaji")
            : null) ?? string.Empty;
        var status = AnimeStatusToInternal.GetValueOrDefault(
            GetString(row, "status") ?? string.Empty, AnimeWatchStatus.Planning);
        var pick = AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media));
        return new AnimeListEntry(
            animeId, title, ScoreOf(row, "score"), status,
            AniListMangaId: pick?.Id,
            MalMangaId: pick?.IdMal,
            RelationsResolved: true,
            MalAnimeId: GetInt(media, "idMal"),
            Format: AnimeListFields.NormalizeFormat(GetString(media, "format")),
            StartDate: FuzzyDateOf(media, "startDate"),
            EndDate: FuzzyDateOf(media, "endDate"),
            Episodes: GetInt(media, "episodes") is { } episodes and > 0 ? episodes : null,
            Progress: GetInt(row, "progress"),
            ListUpdatedAtUtc: AnimeListFields.FromUnixSeconds(GetInt(row, "updatedAt")));
    }

    private static DateOnly? FuzzyDateOf(JsonElement media, string name) =>
        media.TryGetProperty(name, out var d) && d.ValueKind == JsonValueKind.Object
            ? AnimeListFields.DateOf(GetInt(d, "year"), GetInt(d, "month"), GetInt(d, "day"))
            : null;

    private static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}
