namespace Maki.Sources.MangaDenizi;

public class MangaDeniziSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-mangadenizi";
    public const string ImageHttpClientName = "source-mangadenizi-img";
    static readonly Uri ApiReferer = new("https://mangadenizi.net/manga");
    const int MaxSearchPages = 3, MaxGrid = 16;

    public override string Name => "mangadenizi";
    public override string DisplayName => "MangaDenizi";
    public override string BaseUrl => "https://mangadenizi.net";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["tr"];
    HttpClient ImageClient => CreateClient(ImageHttpClientName);

    public override string? ResolveSeriesIdFromUrl(Uri url) =>
        url.AbsolutePath.StartsWith("/manga/", OrdinalIgnoreCase) ? PathTail(url, "/manga/", true) : null;

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        List<SourceSeriesResult> results = [];
        for (var page = 1; page <= MaxSearchPages; page++) {
            var res = await FetchJsonAsync($"api/v1/web/manga?page={page}&q={Uri.EscapeDataString(title)}", ct);
            var paginator = Require(Require(res.Root, res, "data"), res, "manga");
            var items = Require(paginator, res, "data");
            if (items.ValueKind != JsonValueKind.Array) throw Unexpected(res);
            foreach (var item in items.EnumerateArray()) {
                if (item.Str("slug") is not { Length: > 0 } slug) continue;
                results.Add(new SourceSeriesResult(slug, item.Str("title") ?? slug, $"{BaseUrl}/manga/{slug}",
                    item.Str("cover_url", "cover_thumb_url"), item.Str("description")));
            }
            var cur = paginator.Int("current_page") ?? page;
            if (cur >= (paginator.Int("last_page") ?? cur)) break;
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var (manga, _) = await GetMangaAsync(sourceSeriesId, ct);
        return new SourceSeriesDetail(sourceSeriesId, manga.Str("title") ?? sourceSeriesId, $"{BaseUrl}/manga/{sourceSeriesId}",
            manga.Str("cover_url", "cover_thumb_url"), manga.Str("description"), manga.Str("status"));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var (manga, res) = await GetMangaAsync(sourceSeriesId, ct);
        var chaptersEl = manga.Arr("chapters") ?? throw Unexpected(res);
        List<SourceChapter> chapters = [];
        foreach (var row in chaptersEl.EnumerateArray()) {
            if (row.ValueKind != JsonValueKind.Object || row.Str("slug") is not { Length: > 0 } slug || row.Prop("number") is not { } numEl)
                continue;
            var raw = numEl.Text();
            var parsed = ChapterNumberParser.Parse(raw);
            chapters.Add(MakeChapter(sourceSeriesId, $"{sourceSeriesId}/{slug}", raw, parsed.Number, parsed.Volume,
                row.NonEmpty("title"), releaseDate: row.Date("published_at"), url: $"{BaseUrl}/read/{sourceSeriesId}/{slug}"));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var sep = chapter.SourceChapterId.LastIndexOf('/');
        if (sep < 0) throw new InvalidOperationException($"Malformed MangaDenizi chapter id '{chapter.SourceChapterId}'");
        var mangaSlug = chapter.SourceChapterId[..sep];
        var chapterSlug = chapter.SourceChapterId[(sep + 1)..];
        var res = await FetchJsonAsync($"api/v1/reader/{mangaSlug}/{chapterSlug}", ct);
        var pagesEl = Require(res.Root, res, "pages");
        if (pagesEl.ValueKind != JsonValueKind.Array) throw Unexpected(res);
        if (pagesEl.GetArrayLength() == 0) throw new ChapterLockedException($"Chapter {chapterSlug} of {mangaSlug} has no pages");
        var headers = SourceHelp.Referer(BaseUrl);
        var cleanHeaders = new Dictionary<string, string>(headers) { ["User-Agent"] = BrowserUserAgent.Value };
        List<PageRequest> pages = [];
        foreach (var pageEl in pagesEl.EnumerateArray()) {
            var imageUrl = pageEl.Str("image_url");
            if (Empty(imageUrl))
                throw new InvalidOperationException($"MangaDenizi page for chapter {chapterSlug} of {mangaSlug} has no usable image_url");
            if (pageEl.Prop("scramble") is null or { ValueKind: JsonValueKind.Null }) {
                PublicAddressGuard.EnsureAllowed(imageUrl);
                pages.Add(new PageRequest(imageUrl, cleanHeaders));
                continue;
            }
            var page = pageEl.Clone();
            pages.Add(new PageRequest(imageUrl, headers, Fetch: async token =>
                await ProcessPageAsync(await FetchImageBytesAsync(imageUrl, token), page, imageUrl, token)));
        }
        return new ChapterPages(pages);
    }

    internal static async Task<byte[]> ProcessPageAsync(byte[] raw, JsonElement page, string url, CancellationToken ct) {
        if (page.Prop("scramble") is not { ValueKind: not JsonValueKind.Null } scrambleEl) return raw;
        var method = scrambleEl.Str("method");
        if (method != "tiled-v1")
            throw new NotSupportedException($"Unknown MangaDenizi scramble method '{method ?? "(none)"}' for page {url}");
        if (!scrambleEl.TryGetProperty("grid", out var gridEl) || !scrambleEl.TryGetProperty("seed", out var seedEl))
            throw new InvalidOperationException($"Unexpected scramble payload for page {url}: {BodyText.Snippet(scrambleEl.GetRawText())}");
        var grid = gridEl.GetInt32();
        var seed = seedEl.GetUInt32();
        if (grid is <= 0 or > MaxGrid)
            throw new InvalidOperationException($"Unexpected scramble grid {grid} for page {url}: must be between 1 and {MaxGrid}");
        return await ImageWorkGate.RunAsync(() => {
            NativeRaster descrambled;
            using (var source = Raster.DecodeNative(raw)) descrambled = MangaDeniziDescrambler.Descramble(source, grid, seed);
            using (descrambled) return Task.FromResult(Raster.EncodeWebp(descrambled, 90, effort: 4));
        }, 2 * ImageWorkGate.Weigh(raw), ct);
    }

    async Task<byte[]> FetchImageBytesAsync(string url, CancellationToken ct) {
        PublicAddressGuard.EnsureAllowed(url);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Referrer = new Uri($"{BaseUrl}/");
        using var res = await ImageClient.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync(ct);
    }

    async Task<(JsonElement Manga, JsonResponse Response)> GetMangaAsync(string id, CancellationToken ct) {
        var res = await FetchJsonAsync($"api/v1/web/manga/{id}", ct);
        return (Require(Require(res.Root, res, "data"), res, "manga"), res);
    }

    async Task<JsonResponse> FetchJsonAsync(string path, CancellationToken ct) {
        using var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Referrer = ApiReferer;
        using var res = await Client.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        try { return new JsonResponse(JsonRead.Parse(body), body, req.RequestUri!); }
        catch (JsonException) { throw new InvalidOperationException($"Unexpected response from {req.RequestUri}: {BodyText.Snippet(body)}"); }
    }

    static JsonElement Require(JsonElement el, JsonResponse res, string name) =>
        el.Prop(name) ?? throw Unexpected(res);
    static InvalidOperationException Unexpected(JsonResponse res) =>
        new($"Unexpected response from {res.Url}: {BodyText.Snippet(res.Body)}");
    readonly record struct JsonResponse(JsonElement Root, string Body, Uri Url);
}
