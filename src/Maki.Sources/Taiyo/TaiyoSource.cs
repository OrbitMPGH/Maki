namespace Maki.Sources.Taiyo;

public partial class TaiyoSource(IHttpClientFactory httpClientFactory, TimeProvider? timeProvider = null)
    : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-taiyo";
    const string CdnUrl = "https://cdn.taiyo.moe";
    const string DefaultMeilisearchUrl = "https://meilisearch.taiyo.moe";
    internal const int MaxChapterPages = 200;
    internal const int MaxScannedScripts = 12;
    internal static readonly TimeSpan DiscoveryFailureTtl = Mins(5);
    readonly SemaphoreSlim _meilisearchLock = new(1, 1);
    volatile MeilisearchConfig? _meilisearchConfig;
    DateTimeOffset _discoveryRetryAt;
    Exception? _discoveryFailure;

    public override string Name => "taiyo";
    public override string DisplayName => "Taiyō";
    public override string BaseUrl => "https://taiyo.moe";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["pt-br"];

    public override string? ResolveSeriesIdFromUrl(Uri url) =>
        PathTail(url, "/media/", firstSegmentOnly: true) is { } tail && Guid.TryParse(tail, out _) ? tail : null;

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var config = await GetMeilisearchConfigAsync(ct);
        var (url, response) = await PostMultiSearchAsync(config, title, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) {
            response.Dispose();
            await InvalidateMeilisearchConfigAsync(config, ct);
            config = await GetMeilisearchConfigAsync(ct);
            (url, response) = await PostMultiSearchAsync(config, title, ct);
        }
        using (response) {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"Meilisearch search at {url} failed with {(int)response.StatusCode}: {BodyText.Snippet(body)}");
            return ParseSearchResults(url, body);
        }
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var json = await TrpcGetAsync("medias.getById", sourceSeriesId, ct);
        var cover = json.Str("coverId") is { } coverId ? $"{CdnUrl}/medias/{sourceSeriesId}/covers/{coverId}.jpg" : null;
        return new SourceSeriesDetail(
            sourceSeriesId, json.NonEmpty("mainTitle") ?? sourceSeriesId, $"{BaseUrl}/media/{sourceSeriesId}",
            cover, json.Str("synopsis"), SourceHelp.MapStatus(json.Str("status"), passthrough: true));
    }

    public override async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default) {
        var json = await TrpcGetAsync("medias.getById", sourceSeriesId, ct);
        if (json.Arr("trackers") is not { } trackers) return null;
        var map = new Dictionary<string, string>(OrdIgnoreCase);
        foreach (var tracker in trackers.EnumerateArray()) {
            var service = tracker.Str("tracker") switch {
                "ANILIST" => ExternalIdService.AniList,
                "MYANIMELIST" => ExternalIdService.Mal,
                "MANGAUPDATES" => ExternalIdService.MangaUpdates,
                "KITSU" => ExternalIdService.Kitsu,
                "MANGADEX" => ExternalIdService.MangaDex,
                _ => null
            };
            if (service is not null) SourceExternalIds.Set(map, service, tracker.Str("externalId"));
        }
        return map.Count == 0 ? null : map;
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        List<SourceChapter> chapters = [];
        var page = 1;
        int totalPages;
        do {
            var json = await TrpcGetAsync("chapters.getByMediaId", new Dictionary<string, object> { ["mediaId"] = sourceSeriesId, ["page"] = page, ["perPage"] = 50 }, ct);
            totalPages = json.Int("totalPages") ?? page;
            foreach (var row in json.Items("chapters"))
                if (ParseChapter(sourceSeriesId, row) is { } ch) chapters.Add(ch);
            page++;
        } while (page <= totalPages && page <= MaxChapterPages);
        return Normalize(chapters);
    }

    SourceChapter? ParseChapter(string sourceSeriesId, JsonElement row) {
        var chapterId = row.Str("id");
        if (Empty(chapterId) || row.Prop("number") is not { } numberEl) return null;
        var rawNumber = numberEl.Text();
        var parsed = ChapterNumberParser.Parse(rawNumber);
        return MakeChapter(
            sourceSeriesId, chapterId, rawNumber, parsed.Number, row.Int("volume"),
            title: row.NonEmpty("title"), releaseDate: row.Date("createdAt"), url: $"{BaseUrl}/chapter/{chapterId}/1");
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var json = await TrpcGetAsync("chapters.getById", chapter.SourceChapterId, ct);
        var pagesEl = json.Arr("pages");
        if (pagesEl is null || pagesEl.Value.GetArrayLength() == 0)
            throw new ChapterLockedException($"Chapter {chapter.SourceChapterId} has no pages on {DisplayName}");
        var mediaId = json.Obj("media")?.Str("id") ?? chapter.SourceSeriesId;
        var urls = pagesEl.Value.EnumerateArray()
            .Select(p => (Id: p.Str("id"), Ext: p.Str("extension")))
            .Where(p => !Empty(p.Id) && !Empty(p.Ext))
            .Select(p => $"{CdnUrl}/medias/{mediaId}/chapters/{chapter.SourceChapterId}/{p.Id}.{p.Ext}");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    static IReadOnlyList<SourceSeriesResult> ParseSearchResults(string url, string body) {
        using var doc = ParseJson(url, body);
        if (doc.RootElement.Arr("results") is not { } results || results.GetArrayLength() == 0) return [];
        List<SourceSeriesResult> list = [];
        foreach (var hit in results[0].Items("hits")) {
            var id = hit.Str("id");
            if (Empty(id)) continue;
            var cover = hit.Str("mainCoverId") is { } cid ? $"{CdnUrl}/medias/{id}/covers/{cid}.jpg" : null;
            list.Add(new SourceSeriesResult(id, PickTitle(hit, id), $"https://taiyo.moe/media/{id}", cover, hit.Str("synopsis")));
        }
        return list;
    }

    static string PickTitle(JsonElement hit, string fallbackId) {
        var titles = hit.Items("titles").ToList();
        if (titles.Count == 0) return fallbackId;
        return titles.Where(t => t.Bool("isMainTitle") == true && t.Str("language") == "en").Select(t => t.Str("title")).FirstOrDefault(t => t is not null)
            ?? titles.Where(t => t.Bool("isMainTitle") == true).Select(t => t.Str("title")).FirstOrDefault(t => t is not null)
            ?? titles.Where(t => t.Str("language") == "en").OrderBy(t => t.Int("priority") ?? int.MaxValue).Select(t => t.Str("title")).FirstOrDefault(t => t is not null)
            ?? titles.Where(t => t.Str("language") == "ja_ro").Select(t => t.Str("title")).FirstOrDefault(t => t is not null)
            ?? titles[0].Str("title") ?? fallbackId;
    }

    async Task<(string Url, HttpResponseMessage Response)> PostMultiSearchAsync(MeilisearchConfig config, string title, CancellationToken ct) {
        var url = $"{config.BaseUrl}/multi-search";
        var body = JsonSerializer.Serialize(new {
            queries = new[] { new { indexUid = "medias", q = title, filter = new[] { "deletedAt IS NULL" }, limit = 21, offset = 0 } }
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Key);
        return (url, await Client.SendAsync(request, ct));
    }

    async Task<MeilisearchConfig> GetMeilisearchConfigAsync(CancellationToken ct) {
        if (_meilisearchConfig is { } cached) return cached;
        await _meilisearchLock.WaitAsync(ct);
        try {
            if (_meilisearchConfig is { } cachedAfterWait) return cachedAfterWait;
            var time = timeProvider ?? TimeProvider.System;
            if (_discoveryFailure is { } failure && time.GetUtcNow() < _discoveryRetryAt)
                throw new InvalidOperationException($"Meilisearch key discovery failed recently, retrying after {_discoveryRetryAt:u}", failure);
            try {
                var config = await DiscoverMeilisearchConfigAsync(ct);
                _meilisearchConfig = config;
                _discoveryFailure = null;
                return config;
            } catch (Exception ex) when (ex is not OperationCanceledException) {
                _discoveryFailure = ex;
                _discoveryRetryAt = time.GetUtcNow() + DiscoveryFailureTtl;
                throw;
            }
        } finally { _meilisearchLock.Release(); }
    }

    async Task InvalidateMeilisearchConfigAsync(MeilisearchConfig used, CancellationToken ct) {
        await _meilisearchLock.WaitAsync(ct);
        try { if (ReferenceEquals(_meilisearchConfig, used)) _meilisearchConfig = null; } finally { _meilisearchLock.Release(); }
    }

    async Task<MeilisearchConfig> DiscoverMeilisearchConfigAsync(CancellationToken ct) {
        var doc = await GetHtmlAsync($"{BaseUrl}/", ct);
        var scripts = doc.QuerySelectorAll("script[src]").Select(s => s.Src()).OfType<string>().ToList();
        var candidates = scripts.Where(s => s.Contains("/app/layout-", Ordinal))
            .Concat(scripts.Where(s => s.Contains("/_next/static/chunks/", Ordinal)))
            .Distinct().Take(MaxScannedScripts);
        foreach (var src in candidates) {
            var scriptUrl = src.StartsWith("http", OrdinalIgnoreCase) ? src : $"{BaseUrl}{src}";
            string js;
            try { js = await Client.GetStringAsync(scriptUrl, ct); } catch (HttpRequestException) { continue; }
            var keyMatch = MeilisearchKeyPattern().Match(js);
            if (!keyMatch.Success) continue;
            var urlMatch = MeilisearchUrlPattern().Match(js);
            var searchUrl = urlMatch.Success && IsTaiyoUrl(urlMatch.Groups[1].Value) ? urlMatch.Groups[1].Value : DefaultMeilisearchUrl;
            return new MeilisearchConfig(keyMatch.Groups[1].Value, searchUrl);
        }
        throw new InvalidOperationException($"Could not find the Meilisearch public key in {BaseUrl}'s bundle");
    }

    static bool IsTaiyoUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && (uri.Host == "taiyo.moe" || uri.Host.EndsWith(".taiyo.moe", Ordinal));

    async Task<JsonElement> TrpcGetAsync(string procedure, object arg, CancellationToken ct) {
        var inputJson = JsonSerializer.Serialize(new Dictionary<string, object> { ["0"] = new { json = arg } });
        var url = $"{BaseUrl}/api/trpc/{procedure}?batch=1&input={Uri.EscapeDataString(inputJson)}";
        var body = await Client.GetStringAsync(url, ct);
        using var doc = ParseJson(url, body);
        var batch = doc.RootElement;
        if (batch.ValueKind != JsonValueKind.Array || batch.GetArrayLength() == 0)
            throw new InvalidOperationException($"Unexpected tRPC response shape from {url}: {BodyText.Snippet(body)}");
        var entry = batch[0];
        if (entry.Prop("error") is { } error)
            throw new InvalidOperationException($"tRPC {procedure} at {url} returned error {error.Obj("data")?.Str("code") ?? "unknown"}");
        if (entry.Obj("result")?.Obj("data")?.Prop("json") is not { } json)
            throw new InvalidOperationException($"Unexpected tRPC response shape from {url}: {BodyText.Snippet(body)}");
        return json.Clone();
    }

    static JsonDocument ParseJson(string url, string body) {
        try { return JsonDocument.Parse(body); } catch (JsonException) { throw new InvalidOperationException($"Unexpected response from {url}: {BodyText.Snippet(body)}"); }
    }

    [GeneratedRegex("NEXT_PUBLIC_MEILISEARCH_PUBLIC_KEY:\\s*\"([^\"]+)\"")]
    private static partial Regex MeilisearchKeyPattern();
    [GeneratedRegex("NEXT_PUBLIC_MEILISEARCH_URL:\\s*\"([^\"]+)\"")]
    private static partial Regex MeilisearchUrlPattern();
    record MeilisearchConfig(string Key, string BaseUrl);
}
