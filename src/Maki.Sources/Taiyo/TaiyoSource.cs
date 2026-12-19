namespace Maki.Sources.Taiyo;

public partial class TaiyoSource(IHttpClientFactory httpClientFactory, TimeProvider? timeProvider = null) : ISource
{
    public const string HttpClientName = "source-taiyo";

    private const string CdnUrl = "https://cdn.taiyo.moe";
    private const string DefaultMeilisearchUrl = "https://meilisearch.taiyo.moe";

    internal const int MaxChapterPages = 200;
    internal const int MaxScannedScripts = 12;
    internal static readonly TimeSpan DiscoveryFailureTtl = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _meilisearchLock = new(1, 1);
    private volatile MeilisearchConfig? _meilisearchConfig;
    private DateTimeOffset _discoveryRetryAt;
    private Exception? _discoveryFailure;

    public string Name => "taiyo";
    public string DisplayName => "Taiyō";
    public string BaseUrl => "https://taiyo.moe";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["pt-br"];
    public IReadOnlyList<string> CoverHosts => [];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/media/", firstSegmentOnly: true) is { } tail && Guid.TryParse(tail, out _) ? tail : null;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var config = await GetMeilisearchConfigAsync(ct);
        var (url, response) = await PostMultiSearchAsync(config, title, ct);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            response.Dispose();
            await InvalidateMeilisearchConfigAsync(config, ct);
            config = await GetMeilisearchConfigAsync(ct);
            (url, response) = await PostMultiSearchAsync(config, title, ct);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Meilisearch search at {url} failed with {(int)response.StatusCode}: {BodyText.Snippet(body)}");
            return ParseSearchResults(url, body);
        }
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var json = await TrpcGetAsync("medias.getById", sourceSeriesId, ct);
        var title = JsonRead.Str(json, "mainTitle");
        var cover = JsonRead.Str(json, "coverId") is { } coverId ? $"{CdnUrl}/medias/{sourceSeriesId}/covers/{coverId}.jpg" : null;
        return new SourceSeriesDetail(
            sourceSeriesId,
            string.IsNullOrWhiteSpace(title) ? sourceSeriesId : title,
            $"{BaseUrl}/media/{sourceSeriesId}",
            cover,
            JsonRead.Str(json, "synopsis"),
            MapStatus(JsonRead.Str(json, "status")));
    }

    private static string? MapStatus(string? raw) => raw switch
    {
        "RELEASING" => "Ongoing",
        "FINISHED" => "Completed",
        "HIATUS" => "Hiatus",
        "CANCELLED" => "Cancelled",
        _ => raw
    };

    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var json = await TrpcGetAsync("medias.getById", sourceSeriesId, ct);
        if (JsonRead.Arr(json, "trackers") is not { } trackers) return null;

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tracker in trackers.EnumerateArray())
        {
            var service = JsonRead.Str(tracker, "tracker") switch
            {
                "ANILIST" => ExternalIdService.AniList,
                "MYANIMELIST" => ExternalIdService.Mal,
                "MANGAUPDATES" => ExternalIdService.MangaUpdates,
                "KITSU" => ExternalIdService.Kitsu,
                "MANGADEX" => ExternalIdService.MangaDex,
                _ => null
            };
            if (service is not null) SourceExternalIds.Set(map, service, JsonRead.Str(tracker, "externalId"));
        }
        return map.Count == 0 ? null : map;
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var chapters = new List<SourceChapter>();
        var page = 1;
        int totalPages;

        do
        {
            var json = await TrpcGetAsync("chapters.getByMediaId", new Dictionary<string, object> { ["mediaId"] = sourceSeriesId, ["page"] = page, ["perPage"] = 50 }, ct);
            totalPages = json.TryGetProperty("totalPages", out var totalEl) && totalEl.ValueKind == JsonValueKind.Number ? totalEl.GetInt32() : page;

            if (JsonRead.Arr(json, "chapters") is { } rows)
                foreach (var row in rows.EnumerateArray())
                    if (ParseChapter(sourceSeriesId, row) is { } ch) chapters.Add(ch);
            page++;
        } while (page <= totalPages && page <= MaxChapterPages);

        return SourceChapterList.Normalize(chapters);
    }

    private SourceChapter? ParseChapter(string sourceSeriesId, JsonElement row)
    {
        var chapterId = JsonRead.Str(row, "id");
        if (string.IsNullOrEmpty(chapterId) || !row.TryGetProperty("number", out var numberEl)) return null;

        var rawNumber = JsonRead.Text(numberEl);
        var parsed = ChapterNumberParser.Parse(rawNumber);
        var volume = row.TryGetProperty("volume", out var volumeEl) && volumeEl.ValueKind == JsonValueKind.Number ? volumeEl.GetInt32() : (int?)null;
        var chapterTitle = JsonRead.Str(row, "title");
        DateTime? releaseDate = JsonRead.Str(row, "createdAt") is { } created
            && DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var dt) ? dt : null;

        return new SourceChapter(
            Name, sourceSeriesId, chapterId, rawNumber, parsed.Number, volume,
            Title: string.IsNullOrWhiteSpace(chapterTitle) ? null : chapterTitle,
            Language: "pt-br", ReleaseDate: releaseDate, Url: $"{BaseUrl}/chapter/{chapterId}/1");
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var json = await TrpcGetAsync("chapters.getById", chapter.SourceChapterId, ct);
        if (JsonRead.Arr(json, "pages") is not { } pagesEl || pagesEl.GetArrayLength() == 0)
            throw new ChapterLockedException($"Chapter {chapter.SourceChapterId} has no pages on {DisplayName}");

        var mediaId = JsonRead.Obj(json, "media") is { } media ? JsonRead.Str(media, "id") ?? chapter.SourceSeriesId : chapter.SourceSeriesId;
        var urls = pagesEl.EnumerateArray()
            .Select(p => (Id: JsonRead.Str(p, "id"), Ext: JsonRead.Str(p, "extension")))
            .Where(p => !string.IsNullOrEmpty(p.Id) && !string.IsNullOrEmpty(p.Ext))
            .Select(p => $"{CdnUrl}/medias/{mediaId}/chapters/{chapter.SourceChapterId}/{p.Id}.{p.Ext}");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    private static IReadOnlyList<SourceSeriesResult> ParseSearchResults(string url, string body)
    {
        using var doc = ParseJson(url, body);
        if (JsonRead.Arr(doc.RootElement, "results") is not { } results || results.GetArrayLength() == 0
            || JsonRead.Arr(results[0], "hits") is not { } hits)
            return [];

        var list = new List<SourceSeriesResult>();
        foreach (var hit in hits.EnumerateArray())
        {
            var id = JsonRead.Str(hit, "id");
            if (string.IsNullOrEmpty(id)) continue;
            var cover = JsonRead.Str(hit, "mainCoverId") is { } cid ? $"{CdnUrl}/medias/{id}/covers/{cid}.jpg" : null;
            list.Add(new SourceSeriesResult(id, PickTitle(hit, id), $"https://taiyo.moe/media/{id}", cover, JsonRead.Str(hit, "synopsis")));
        }
        return list;
    }

    private static string PickTitle(JsonElement hit, string fallbackId)
    {
        if (JsonRead.Arr(hit, "titles") is not { } titlesEl) return fallbackId;
        var titles = titlesEl.EnumerateArray().ToList();
        if (titles.Count == 0) return fallbackId;

        return titles.Where(t => JsonRead.Bool(t, "isMainTitle") == true && JsonRead.Str(t, "language") == "en").Select(t => JsonRead.Str(t, "title")).FirstOrDefault(t => t is not null)
            ?? titles.Where(t => JsonRead.Bool(t, "isMainTitle") == true).Select(t => JsonRead.Str(t, "title")).FirstOrDefault(t => t is not null)
            ?? titles.Where(t => JsonRead.Str(t, "language") == "en").OrderBy(t => JsonRead.Int(t, "priority") ?? int.MaxValue).Select(t => JsonRead.Str(t, "title")).FirstOrDefault(t => t is not null)
            ?? titles.Where(t => JsonRead.Str(t, "language") == "ja_ro").Select(t => JsonRead.Str(t, "title")).FirstOrDefault(t => t is not null)
            ?? JsonRead.Str(titles[0], "title")
            ?? fallbackId;
    }

    private async Task<(string Url, HttpResponseMessage Response)> PostMultiSearchAsync(MeilisearchConfig config, string title, CancellationToken ct)
    {
        var url = $"{config.BaseUrl}/multi-search";
        var body = JsonSerializer.Serialize(new
        {
            queries = new[] { new { indexUid = "medias", q = title, filter = new[] { "deletedAt IS NULL" }, limit = 21, offset = 0 } }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Key);
        return (url, await Client.SendAsync(request, ct));
    }

    private async Task<MeilisearchConfig> GetMeilisearchConfigAsync(CancellationToken ct)
    {
        if (_meilisearchConfig is { } cached) return cached;
        await _meilisearchLock.WaitAsync(ct);
        try
        {
            if (_meilisearchConfig is { } cachedAfterWait) return cachedAfterWait;
            var time = timeProvider ?? TimeProvider.System;
            if (_discoveryFailure is { } failure && time.GetUtcNow() < _discoveryRetryAt)
                throw new InvalidOperationException($"Meilisearch key discovery failed recently, retrying after {_discoveryRetryAt:u}", failure);

            try
            {
                var config = await DiscoverMeilisearchConfigAsync(ct);
                _meilisearchConfig = config;
                _discoveryFailure = null;
                return config;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _discoveryFailure = ex;
                _discoveryRetryAt = time.GetUtcNow() + DiscoveryFailureTtl;
                throw;
            }
        }
        finally { _meilisearchLock.Release(); }
    }

    // Identity check avoids wiping a fresh key already rediscovered by a concurrent caller.
    private async Task InvalidateMeilisearchConfigAsync(MeilisearchConfig used, CancellationToken ct)
    {
        await _meilisearchLock.WaitAsync(ct);
        try { if (ReferenceEquals(_meilisearchConfig, used)) _meilisearchConfig = null; }
        finally { _meilisearchLock.Release(); }
    }

    private async Task<MeilisearchConfig> DiscoverMeilisearchConfigAsync(CancellationToken ct)
    {
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync($"{BaseUrl}/", ct), ct);
        var scripts = doc.QuerySelectorAll("script[src]").Select(s => s.GetAttribute("src")).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
        var candidates = scripts.Where(s => s.Contains("/app/layout-", StringComparison.Ordinal))
            .Concat(scripts.Where(s => s.Contains("/_next/static/chunks/", StringComparison.Ordinal)))
            .Distinct()
            .Take(MaxScannedScripts);

        foreach (var src in candidates)
        {
            var scriptUrl = src.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? src : $"{BaseUrl}{src}";
            string js;
            try { js = await Client.GetStringAsync(scriptUrl, ct); }
            catch (HttpRequestException) { continue; }

            var keyMatch = MeilisearchKeyPattern().Match(js);
            if (!keyMatch.Success) continue;

            var urlMatch = MeilisearchUrlPattern().Match(js);
            var searchUrl = urlMatch.Success && IsTaiyoUrl(urlMatch.Groups[1].Value) ? urlMatch.Groups[1].Value : DefaultMeilisearchUrl;
            return new MeilisearchConfig(keyMatch.Groups[1].Value, searchUrl);
        }

        throw new InvalidOperationException($"Could not find the Meilisearch public key in {BaseUrl}'s bundle");
    }

    private static bool IsTaiyoUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host == "taiyo.moe" || uri.Host.EndsWith(".taiyo.moe", StringComparison.Ordinal));

    private async Task<JsonElement> TrpcGetAsync(string procedure, object arg, CancellationToken ct)
    {
        var inputJson = JsonSerializer.Serialize(new Dictionary<string, object> { ["0"] = new { json = arg } });
        var url = $"{BaseUrl}/api/trpc/{procedure}?batch=1&input={Uri.EscapeDataString(inputJson)}";
        var body = await Client.GetStringAsync(url, ct);

        using var doc = ParseJson(url, body);
        var batch = doc.RootElement;
        if (batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() == 0)
            throw new InvalidOperationException($"Unexpected tRPC response shape from {url}: {BodyText.Snippet(body)}");

        var entry = batch[0];
        if (entry.TryGetProperty("error", out var error))
        {
            var code = JsonRead.Obj(error, "data") is { } d ? JsonRead.Str(d, "code") ?? "unknown" : "unknown";
            throw new InvalidOperationException($"tRPC {procedure} at {url} returned error {code}");
        }

        if (JsonRead.Obj(entry, "result") is not { } result
            || JsonRead.Obj(result, "data") is not { } data2
            || !data2.TryGetProperty("json", out var json))
            throw new InvalidOperationException($"Unexpected tRPC response shape from {url}: {BodyText.Snippet(body)}");

        return json.Clone();
    }

    private static JsonDocument ParseJson(string url, string body)
    {
        try { return JsonDocument.Parse(body); }
        catch (JsonException) { throw new InvalidOperationException($"Unexpected response from {url}: {BodyText.Snippet(body)}"); }
    }

    [GeneratedRegex("NEXT_PUBLIC_MEILISEARCH_PUBLIC_KEY:\\s*\"([^\"]+)\"")]
    private static partial Regex MeilisearchKeyPattern();

    [GeneratedRegex("NEXT_PUBLIC_MEILISEARCH_URL:\\s*\"([^\"]+)\"")]
    private static partial Regex MeilisearchUrlPattern();

    private sealed record MeilisearchConfig(string Key, string BaseUrl);
}
