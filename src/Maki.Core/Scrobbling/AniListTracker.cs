using Maki.Core.Configuration;
using Maki.Core.Ratings;
using static Maki.Core.Scrobbling.TrackerJson;

namespace Maki.Core.Scrobbling;

// AniList GraphQL tracker (OAuth2 code flow; ~1 year tokens, no refresh token).
public class AniListTracker(
    IHttpClientFactory httpClientFactory,
    IAppSettings settings,
    IScrobbleTokenStore tokens,
    ScrobbleTrackerOptions options,
    ILogger<AniListTracker> logger) : TrackerHttpBase(httpClientFactory, tokens, logger), IAnimeListSource
{
    public override string Name => "anilist";
    public override double ScoreStep => 0.1;
    public override string Label => "AniList";
    public override bool UsesOAuth => true;

    private readonly TrackerCircuit _circuit = new("AniList");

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

    private static readonly Dictionary<string, AnimeWatchStatus> AnimeStatusToInternal = new()
    {
        ["CURRENT"] = AnimeWatchStatus.Watching,
        ["REPEATING"] = AnimeWatchStatus.Watching,
        ["COMPLETED"] = AnimeWatchStatus.Completed,
        ["PAUSED"] = AnimeWatchStatus.OnHold,
        ["DROPPED"] = AnimeWatchStatus.Dropped,
        ["PLANNING"] = AnimeWatchStatus.Planning,
    };

    private Task<string> ClientIdAsync(CancellationToken ct) =>
        TrimmedSettingAsync(settings, SettingKeys.ScrobbleAniListClientId, ct);

    private Task<string> ClientSecretAsync(CancellationToken ct) =>
        TrimmedSettingAsync(settings, SettingKeys.ScrobbleAniListClientSecret, ct);

    public override async Task<bool> ConfiguredAsync(CancellationToken ct = default) =>
        (await ClientIdAsync(ct)).Length > 0 && (await ClientSecretAsync(ct)).Length > 0;

    public override async Task<bool> AuthenticatedAsync(int userId, CancellationToken ct = default)
    {
        var token = await Tokens.GetAsync(userId, Name, ct);
        return token is { AccessToken.Length: > 0 } && (token.ExpiresAt is null || token.ExpiresAt > DateTime.UtcNow);
    }

    public async Task<string> AuthorizeUrlAsync(string redirectUri, string state, CancellationToken ct = default) =>
        $"{options.AniListOAuthUrl}/authorize?client_id={Uri.EscapeDataString(await ClientIdAsync(ct))}" +
        $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&response_type=code&state={Uri.EscapeDataString(state)}";

    public async Task ExchangeCodeAsync(int userId, string code, string redirectUri, CancellationToken ct = default)
    {
        HttpResponseMessage response;
        try
        {
            response = await CreateClient().PostAsJsonAsync($"{options.AniListOAuthUrl}/token", new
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
            throw new TrackerException($"AniList token exchange failed ({(int)response.StatusCode}): {Truncate(body)}");

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var accessToken = root.GetProperty("access_token").GetString()
                          ?? throw new TrackerException("AniList token exchange returned no access token");
        var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetDouble() : 31536000;
        var token = new ScrobbleToken
        {
            UserId = userId,
            Service = Name,
            AccessToken = accessToken,
            RefreshToken = GetString(root, "refresh_token"),
            ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
        };
        await Tokens.SaveAsync(token, ct);

        var viewer = await QueryAsync(userId, "query { Viewer { id name } }", new { }, auth: true, ct);
        token.Username = GetString(GetObject(viewer, "Viewer"), "name");
        await Tokens.SaveAsync(token, ct);
    }

    private Task<JsonElement> QueryAsync(int userId, string query, object variables, bool auth, CancellationToken ct) =>
        _circuit.RunAsync(() => QueryCoreAsync(userId, query, variables, auth, ct));

    private async Task<JsonElement> QueryCoreAsync(
        int userId, string query, object variables, bool auth, CancellationToken ct)
    {
        var client = CreateClient();
        string? bearer = null;
        if (auth)
        {
            var token = await Tokens.GetAsync(userId, Name, ct);
            if (token is null || token.AccessToken.Length == 0)
                throw new TrackerException("AniList is not connected");
            bearer = token.AccessToken;
        }

        // Retried here because TransientRetryHandler only covers GET/HEAD; GraphQL reads and SaveMediaListEntry are idempotent.
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var lastAttempt = attempt == maxAttempts;
            HttpResponseMessage response;
            try
            {
                var message = new HttpRequestMessage(HttpMethod.Post, options.AniListApiUrl)
                {
                    Content = JsonContent.Create(new { query, variables }),
                };
                if (bearer is not null) message.Headers.Authorization = new("Bearer", bearer);
                response = await client.SendAsync(message, ct);
            }
            catch (HttpRequestException e)
            {
                if (!lastAttempt) { await Delay(BackoffFor(attempt), ct); continue; }
                throw new TrackerUnreachableException($"AniList request failed: {e.Message}", e);
            }
            catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TrackerUnreachableException("AniList request timed out", e);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                if (status == 429)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                    Logger.LogWarning("AniList rate limited, waiting {Wait}s", wait.TotalSeconds);
                    await Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct);
                    continue;
                }

                if (status >= 500)
                {
                    if (!lastAttempt)
                    {
                        Logger.LogWarning("AniList returned {Status}; retrying (attempt {Attempt}/{Max})", status, attempt, maxAttempts);
                        await Delay(BackoffFor(attempt), ct);
                        continue;
                    }
                    throw new TrackerUnreachableException($"AniList returned {status}");
                }

                var body = await response.Content.ReadAsStringAsync(ct);
                using var json = JsonDocument.Parse(body);
                var hasErrors = json.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind != JsonValueKind.Null;
                if (!response.IsSuccessStatusCode || hasErrors)
                {
                    var detail = Truncate(hasErrors ? errors.GetRawText() : body);
                    if (status == 404) throw new TrackerEntryNotFoundException($"AniList entry not found (404): {detail}");
                    throw new TrackerException($"AniList API error ({status}): {detail}");
                }

                return json.RootElement.GetProperty("data").Clone();
            }
        }

        throw new TrackerUnreachableException("AniList API rate limit persisted after retry");
    }

    private static TimeSpan BackoffFor(int attempt) =>
        TimeSpan.FromSeconds(2 * Math.Pow(2, attempt - 1) * (Random.Shared.NextDouble() * 0.3 + 0.85));

    public override async Task<RemoteEntry> GetEntryAsync(int userId, string remoteId, CancellationToken ct = default)
    {
        var data = await QueryAsync(
            userId,
            """
            query($id:Int){ Media(id:$id, type:MANGA){
              chapters volumes status title{ romaji english }
              mediaListEntry{ status progress progressVolumes score(format: POINT_100) } } }
            """,
            new { id = int.Parse(remoteId) }, auth: true, ct);
        if (!data.TryGetProperty("Media", out var media) || media.ValueKind == JsonValueKind.Null)
            throw new TrackerEntryNotFoundException($"AniList media {remoteId} not found");

        var entry = GetObject(media, "mediaListEntry");
        var hasEntry = entry.ValueKind == JsonValueKind.Object;
        var titles = GetObject(media, "title");
        return new RemoteEntry(
            ProgressChapter: hasEntry ? GetInt(entry, "progress") ?? 0 : 0,
            ProgressVolume: hasEntry ? GetInt(entry, "progressVolumes") ?? 0 : 0,
            Status: hasEntry ? StatusToInternal.GetValueOrDefault(GetString(entry, "status") ?? "", ScrobbleStatus.Other) : null,
            Repeating: hasEntry && GetString(entry, "status") == "REPEATING",
            TotalChapters: GetInt(media, "chapters"),
            TotalVolumes: GetInt(media, "volumes"),
            Title: (GetString(titles, "english") ?? GetString(titles, "romaji")) ?? "",
            Score: hasEntry ? DecimalScoreOf(entry, "score") : null,
            Releasing: GetString(media, "status") switch
            {
                "RELEASING" or "HIATUS" or "NOT_YET_RELEASED" => true,
                "FINISHED" or "CANCELLED" => false,
                _ => null,
            });
    }

    public override async Task UpdateAsync(
        int userId, string remoteId, int chapter, int volume, ScrobbleStatus status,
        CancellationToken ct = default, bool keepStatus = false)
    {
        var variables = new Dictionary<string, object> { ["mediaId"] = int.Parse(remoteId), ["progress"] = chapter };
        if (volume > 0) variables["progressVolumes"] = volume;
        if (!keepStatus) variables["status"] = InternalToStatus[status];

        await QueryAsync(
            userId,
            keepStatus
                ? "mutation($mediaId:Int,$progress:Int,$progressVolumes:Int){ SaveMediaListEntry(mediaId:$mediaId,progress:$progress,progressVolumes:$progressVolumes){ id } }"
                : "mutation($mediaId:Int,$status:MediaListStatus,$progress:Int,$progressVolumes:Int){ SaveMediaListEntry(mediaId:$mediaId,status:$status,progress:$progress,progressVolumes:$progressVolumes){ id } }",
            variables, auth: true, ct);
    }

    public override Task UpdateRatingAsync(int userId, string remoteId, double score, CancellationToken ct = default) =>
        QueryAsync(
            userId,
            "mutation($mediaId:Int,$scoreRaw:Int){ SaveMediaListEntry(mediaId:$mediaId,scoreRaw:$scoreRaw){ id } }",
            new { mediaId = int.Parse(remoteId), scoreRaw = TrackerScore.Hundred(score) }, auth: true, ct);

    public override async Task<IReadOnlyList<ScrobbleCandidate>> SearchAsync(
        int userId, string title, CancellationToken ct = default)
    {
        var data = await QueryAsync(
            userId,
            "query($q:String){ Page(perPage:6){ media(search:$q, type:MANGA){ id idMal format title{ romaji english native } synonyms } } }",
            new { q = title }, auth: false, ct);
        var results = new List<ScrobbleCandidate>();
        if (!TryArray(GetObject(data, "Page"), "media", out var media)) return results;

        foreach (var m in media.EnumerateArray())
        {
            var titles = GetObject(m, "title");
            var names = new List<string?> { GetString(titles, "english"), GetString(titles, "romaji"), GetString(titles, "native") };
            if (TryArray(m, "synonyms", out var synonyms))
                names.AddRange(synonyms.EnumerateArray().Select(s => s.GetString()));

            var valid = names.Where(n => !string.IsNullOrEmpty(n)).Cast<string>().ToList();
            if (valid.Count == 0) continue;

            var id = m.GetProperty("id").GetInt32().ToString(CultureInfo.InvariantCulture);
            results.Add(new ScrobbleCandidate(id, valid[0], valid[1..], EntryUrl(id), Novel: GetString(m, "format") == "NOVEL"));
        }

        return results;
    }

    private static IEnumerable<string> RemoteStatusesFor(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => ["CURRENT", "REPEATING"],
        ScrobbleStatus.Completed => ["COMPLETED"],
        ScrobbleStatus.PlanToRead => ["PLANNING"],
        ScrobbleStatus.Paused => ["PAUSED"],
        ScrobbleStatus.Dropped => ["DROPPED"],
        _ => [],
    };

    private async Task<int> ViewerIdAsync(int userId, CancellationToken ct)
    {
        var viewer = await QueryAsync(userId, "query { Viewer { id } }", new { }, auth: true, ct);
        return GetInt(GetObject(viewer, "Viewer"), "id")
               ?? throw new TrackerException("AniList did not return a viewer id");
    }

    public override async Task<IReadOnlyList<RemoteListEntry>> ListAsync(
        int userId, IReadOnlyCollection<ScrobbleStatus> statuses, CancellationToken ct = default)
    {
        if (statuses.Count == 0) return [];
        var viewerId = await ViewerIdAsync(userId, ct);

        const string query = """
            query($userId:Int,$chunk:Int,$statuses:[MediaListStatus]){
              MediaListCollection(userId:$userId, type:MANGA, status_in:$statuses, chunk:$chunk, perChunk:500, sort:[MEDIA_ID]){
                hasNextChunk
                lists { entries { status media { id idMal title { romaji english } } } } } }
            """;

        var remoteStatuses = statuses.SelectMany(RemoteStatusesFor).Distinct().ToArray();
        var entries = new List<RemoteListEntry>();
        var seen = new HashSet<long>();
        const int maxChunks = 200;
        var truncated = false;
        for (var chunk = 1; chunk <= maxChunks; chunk++)
        {
            var data = await QueryAsync(userId, query, new { userId = viewerId, chunk, statuses = remoteStatuses }, auth: true, ct);
            var collection = GetObject(data, "MediaListCollection");
            if (collection.ValueKind != JsonValueKind.Object) break;

            if (TryArray(collection, "lists", out var lists))
            {
                foreach (var row in lists.EnumerateArray()
                             .Where(l => TryArray(l, "entries", out _))
                             .SelectMany(l => l.GetProperty("entries").EnumerateArray()))
                {
                    var media = GetObject(row, "media");
                    if (GetInt(media, "id") is not { } mediaId || !seen.Add(mediaId)) continue;

                    var status = StatusToInternal.GetValueOrDefault(GetString(row, "status") ?? "", ScrobbleStatus.Other);
                    if (!statuses.Contains(status)) continue;

                    var titles = GetObject(media, "title");
                    entries.Add(new RemoteListEntry(
                        mediaId.ToString(CultureInfo.InvariantCulture),
                        status,
                        (GetString(titles, "english") ?? GetString(titles, "romaji")) ?? "",
                        AniListId: mediaId,
                        MalId: GetInt(media, "idMal")));
                }
            }

            if (collection.TryGetProperty("hasNextChunk", out var next) && next.ValueKind == JsonValueKind.True)
            {
                truncated = chunk == maxChunks;
                continue;
            }
            break;
        }

        if (truncated)
            Logger.LogWarning("AniList manga list for user {UserId} stopped at the {MaxChunks}-chunk cap ({Count} entries); the rest of the list was not read", userId, maxChunks, entries.Count);

        return entries;
    }

    public async Task<string?> GetMalIdAsync(string anilistId, CancellationToken ct = default)
    {
        try
        {
            var data = await QueryAsync(0, "query($id:Int){ Media(id:$id, type:MANGA){ idMal } }",
                new { id = int.Parse(anilistId) }, auth: false, ct);
            return GetInt(GetObject(data, "Media"), "idMal")?.ToString(CultureInfo.InvariantCulture);
        }
        catch (TrackerException)
        {
            return null;
        }
    }

    public override string EntryUrl(string remoteId) => $"https://anilist.co/manga/{remoteId}";

    private static double? DecimalScoreOf(JsonElement e, string name) =>
        GetDouble(e, name) is { } d && RatingScale.Round(d / 10.0) is >= 1 and <= 10 and var score ? score : null;

    private static int? ScoreOf(JsonElement e, string name) =>
        GetDouble(e, name) is { } d && (int)Math.Round(d) is >= 1 and <= 10 and var score ? score : null;

    // perPage: 25 avoids AniList complexity rejection on relation expansion; sort: [MEDIA_ID] keeps paging stable.
    public async Task<AnimeListResult> ListAnimeAsync(int userId, CancellationToken ct = default)
    {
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
        var entries = new List<AnimeListEntry>();
        var seen = new HashSet<long>();
        var truncated = false;
        for (var page = 1; page <= maxPages; page++)
        {
            var data = await QueryAsync(userId, query, new { userId = viewerId, page }, auth: true, ct);
            var pageNode = GetObject(data, "Page");
            if (pageNode.ValueKind != JsonValueKind.Object) break;

            if (TryArray(pageNode, "mediaList", out var list))
            {
                foreach (var row in list.EnumerateArray())
                {
                    if (ReadAnimeRow(row) is { } entry && seen.Add(entry.AnimeId))
                        entries.Add(entry);
                }
            }

            var more = GetObject(pageNode, "pageInfo").TryGetProperty("hasNextPage", out var next) &&
                       next.ValueKind == JsonValueKind.True;
            if (!more) break;
            truncated = page == maxPages;
        }

        if (truncated)
            Logger.LogWarning("AniList anime list for user {UserId} stopped at the {MaxPages}-page cap ({Count} entries); the rest of the list was not read", userId, maxPages, entries.Count);

        return new AnimeListResult(entries, truncated);
    }

    public async Task<AnimeRelatedManga?> RelatedMangaAsync(int userId, long animeId, CancellationToken ct = default)
    {
        var data = await QueryAsync(
            userId,
            "query($id:Int){ Media(id:$id, type:ANIME){ relations { edges { relationType node { id idMal type format } } } } }",
            new { id = (int)animeId }, auth: true, ct);
        var media = GetObject(data, "Media");
        return media.ValueKind == JsonValueKind.Object &&
               AnimeRelationPicker.Pick(AnimeRelationPicker.ReadRelations(media)) is { } p
            ? new AnimeRelatedManga(p.Id, p.IdMal)
            : null;
    }

    private static AnimeListEntry? ReadAnimeRow(JsonElement row)
    {
        var media = GetObject(row, "media");
        if (GetInt(media, "id") is not { } animeId) return null;

        var titles = GetObject(media, "title");
        var title = (GetString(titles, "english") ?? GetString(titles, "romaji")) ?? "";
        var status = AnimeStatusToInternal.GetValueOrDefault(GetString(row, "status") ?? "", AnimeWatchStatus.Planning);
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
            Episodes: PositiveOrNull(GetInt(media, "episodes")),
            Progress: GetInt(row, "progress"),
            ListUpdatedAtUtc: AnimeListFields.FromUnixSeconds(GetInt(row, "updatedAt")));
    }

    private static DateOnly? FuzzyDateOf(JsonElement media, string name) =>
        GetObject(media, name) is { ValueKind: JsonValueKind.Object } d
            ? AnimeListFields.DateOf(GetInt(d, "year"), GetInt(d, "month"), GetInt(d, "day"))
            : null;
}
