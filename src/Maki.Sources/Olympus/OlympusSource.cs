namespace Maki.Sources.Olympus;

public class OlympusSource(IHtmlFetcher fetcher, ILogger<OlympusSource>? logger = null, TimeProvider? time = null)
    : FetcherSourceBase(fetcher, "olympus") {
    static readonly TimeSpan ResolveRefreshInterval = Mins(1);
    static readonly JsonDocument ErrorBody = JsonDocument.Parse("""{"error": true}""");
    readonly SourceCatalog _catalog = new(Mins(30));
    volatile IReadOnlyDictionary<string, string> _slugById = new Dictionary<string, string>();
    readonly SemaphoreSlim _resolveRefreshLock = new(1, 1);
    readonly TimeProvider _time = time ?? TimeProvider.System;
    long _catalogFetchedAtTicks;

    public override string Name => "olympus";
    public override string DisplayName => "Olympus Scanlation";
    public override string BaseUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_OLYMPUS_BASEURL")?.TrimEnd('/') ?? "https://olympusxyz.com";
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public override SourceKind Kind => SourceKind.Scanlator;
    public override SourceContent Content => SourceContent.Manhwa | SourceContent.Manhua;
    public override IReadOnlyList<string> SupportedLanguages => ["es"];
    public override IReadOnlyList<string> CoverHosts => ["imagesolymp.xyz"];

    string PanelBaseUrl {
        get {
            var uri = new Uri(BaseUrl);
            return $"{uri.Scheme}://panel.{uri.Host}";
        }
    }

    public override string? ResolveSeriesIdFromUrl(Uri url) => SlugFromUrl(url) is { } slug ? IdForSlug(slug) : null;

    public override async ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default) {
        if (SlugFromUrl(url) is not { } slug) return null;
        try {
            await _catalog.LoadAsync(FetchCatalogAsync, ct);
            if (IdForSlug(slug) is { } id) return id;
            await _resolveRefreshLock.WaitAsync(ct);
            try {
                var fetchedAt = new DateTime(Interlocked.Read(ref _catalogFetchedAtTicks), DateTimeKind.Utc);
                if (_time.GetUtcNow().UtcDateTime - fetchedAt >= ResolveRefreshInterval) await FetchCatalogAsync(ct);
            } finally { _resolveRefreshLock.Release(); }
            return IdForSlug(slug);
        } catch (Exception ex) when (!ct.IsCancellationRequested) {
            logger?.LogWarning(ex, "Olympus catalog fetch failed while resolving {Url}", url);
            return null;
        }
    }

    string? SlugFromUrl(Uri url) =>
        PathTail(url, "/series/", firstSegmentOnly: true) is { } tail && tail.StartsWith("comic-", Ordinal)
            ? tail["comic-".Length..] : null;

    string? IdForSlug(string slug) =>
        _slugById.FirstOrDefault(kv => kv.Value == slug).Key;

    string SeriesUrl(string slug) => $"{BaseUrl}/series/comic-{slug}";

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var results = await _catalog.SearchAsync(title, FetchCatalogAsync, ct);
        var slugById = _slugById;
        return results.Select(r => slugById.TryGetValue(r.SourceSeriesId, out var slug) ? r with { Url = SeriesUrl(slug) } : r).ToList();
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var (json, slug) = await FetchWithSlugRefreshAsync(sourceSeriesId, s => $"{BaseUrl}/api/series/{s}?type=comic", ct);
        var data = json.GetProperty("data");
        return new SourceSeriesDetail(
            sourceSeriesId, data.Str("name") ?? sourceSeriesId, SeriesUrl(slug),
            data.Str("cover"), data.Str("summary"), data.Obj("status")?.Str("name"));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var (first, slug) = await FetchWithSlugRefreshAsync(sourceSeriesId, s => ChaptersUrl(s, 1), ct);
        List<SourceChapter> chapters = [];
        AddChapters(chapters, sourceSeriesId, slug, first);
        var lastPage = first.Obj("meta")?.Int("last_page") ?? 1;
        for (var page = 2; page <= lastPage; page++) {
            var json = await GetJsonOrErrorAsync(ChaptersUrl(slug, page), ct);
            if (IsError(json))
                throw new InvalidOperationException($"Olympus series {sourceSeriesId} chapter page {page} returned an error");
            AddChapters(chapters, sourceSeriesId, slug, json);
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var slug = _slugById.TryGetValue(chapter.SourceSeriesId, out var known) ? known : "x";
        var json = await GetJsonOrErrorAsync($"{BaseUrl}/api/capitulo/comic-{slug}/{chapter.SourceChapterId}", ct);
        if (IsError(json))
            throw new HttpRequestException($"Olympus chapter {chapter.SourceChapterId} returned an error", null, HttpStatusCode.NotFound);
        if (json.Obj("chapter")?.Arr("pages") is not { } pagesEl)
            throw new InvalidOperationException($"Olympus chapter {chapter.SourceChapterId} response has no pages array");
        if (pagesEl.EnumerateArray().Any(p => p.ValueKind != JsonValueKind.String))
            throw new InvalidOperationException($"Olympus chapter {chapter.SourceChapterId} has a page entry that is not a URL string");
        var urls = pagesEl.EnumerateArray().Select(p => p.GetString()).Where(u => !Empty(u)).Select(u => u!).ToList();
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    void AddChapters(List<SourceChapter> chapters, string sourceSeriesId, string slug, JsonElement json) {
        if (json.Arr("data") is not { } rows)
            throw new InvalidOperationException($"Olympus series {sourceSeriesId} chapter list has no data array");
        foreach (var row in rows.EnumerateArray()) {
            var name = row.Str("name");
            var id = row.Prop("id") is { ValueKind: JsonValueKind.Number } idEl ? idEl.GetInt64() : (long?)null;
            if (Empty(name) || id is null) continue;
            var parsed = ChapterNumberParser.Parse(name);
            chapters.Add(MakeChapter(
                sourceSeriesId, id.Value.ToString(Inv), name, parsed.Number,
                releaseDate: row.Date("published_at"), url: $"{BaseUrl}/capitulo/{id}/comic-{slug}"));
        }
    }

    string ChaptersUrl(string slug, int page) =>
        $"{PanelBaseUrl}/api/series/{slug}/chapters?page={page}&direction=desc&type=comic";

    async Task<(JsonElement Json, string Slug)> FetchWithSlugRefreshAsync(string seriesId, Func<string, string> urlFor, CancellationToken ct) {
        var slug = await SlugForIdAsync(seriesId, ct);
        var json = await GetJsonOrErrorAsync(urlFor(slug), ct);
        if (!IsError(json)) return (json, slug);
        slug = await SlugForIdAsync(seriesId, ct, forceRefresh: true);
        json = await GetJsonOrErrorAsync(urlFor(slug), ct);
        return IsError(json)
            ? throw new InvalidOperationException($"Olympus series {seriesId} not found after catalog refresh")
            : (json, slug);
    }

    async Task<string> SlugForIdAsync(string sourceSeriesId, CancellationToken ct, bool forceRefresh = false) {
        if (!forceRefresh && _slugById.TryGetValue(sourceSeriesId, out var cached)) return cached;
        if (forceRefresh) await FetchCatalogAsync(ct);
        else await _catalog.LoadAsync(FetchCatalogAsync, ct);
        return _slugById.TryGetValue(sourceSeriesId, out var slug)
            ? slug
            : throw new InvalidOperationException($"Olympus series id {sourceSeriesId} is not in the catalog");
    }

    async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct) {
        var json = await GetJsonOrErrorAsync($"{BaseUrl}/api/series/list", ct);
        if (IsError(json) || json.Arr("data") is not { } rows)
            throw new InvalidOperationException("Olympus catalog response has no data array");
        List<SourceSeriesResult> results = [];
        Dictionary<string, string> slugById = [];
        foreach (var row in rows.EnumerateArray()) {
            if (row.Str("type") != "comic") continue;
            var id = row.Prop("id") is { ValueKind: JsonValueKind.Number } idEl ? idEl.GetInt64() : (long?)null;
            var slug = row.Str("slug");
            var name = row.Str("name");
            if (id is null || Empty(slug) || Empty(name)) continue;
            var idStr = id.Value.ToString(Inv);
            slugById[idStr] = slug;
            results.Add(new SourceSeriesResult(idStr, name, SeriesUrl(slug), row.Str("cover")));
        }
        _slugById = slugById;
        Interlocked.Exchange(ref _catalogFetchedAtTicks, _time.GetUtcNow().UtcDateTime.Ticks);
        return results;
    }

    static bool IsError(JsonElement json) => json.Bool("error") == true;

    async Task<JsonElement> GetJsonOrErrorAsync(string url, CancellationToken ct) {
        try { return await GetJsonAsync(url, ct); } catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound) { return ErrorBody.RootElement; }
    }
}
