namespace Maki.Sources.GigaViewer;

public abstract class GigaViewerSource(IHttpClientFactory httpClientFactory, GigaViewerSite site) : ISource {
    public static string ImageClientNameFor(GigaViewerSite site) => $"source-{site.Name}-img";
    static readonly HtmlParser Parser = new();
    public string Name => site.Name;
    public string DisplayName => site.DisplayName;
    public string BaseUrl => site.BaseUrl;
    public SourceCapabilities Capabilities => SourceCapabilities.FreeWindowListing;
    public SourceKind Kind => SourceKind.Official;
    public IReadOnlyList<string> SupportedLanguages => ["ja"];
    public IReadOnlyList<string> CoverHosts => ["gigaviewer.com"];
    public string HttpClientName => $"source-{site.Name}";
    HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    HttpClient ImageClient => httpClientFactory.CreateClient(ImageClientNameFor(site));
    public string? ResolveSeriesIdFromUrl(Uri url) {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/episode/", firstSegmentOnly: true);
        return tail is { Length: > 0 } && tail.All(char.IsAsciiDigit) ? tail : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        if (Blank(title)) return [];
        var html = await Client.GetStringAsync($"search?q={Uri.EscapeDataString(title)}", ct);
        var doc = await Parser.ParseDocumentAsync(html, ct);
        List<SourceSeriesResult> results = [];
        HashSet<string> seen = [];

        foreach (var item in doc.QuerySelectorAll("ul.search-series-list > li, ul.series-list > li, li[class^='SearchResultItem_li__']")) {
            var link = item.QuerySelector("a[href*='/episode/']");
            var href = link?.GetAttribute("href");
            if (Empty(href)) {

                continue;
            }
            var index = href.IndexOf("/episode/", OrdinalIgnoreCase);
            var seriesId = EpisodeIdFromTail(href[(index + "/episode/".Length)..]);
            if (seriesId is null || !seen.Add(seriesId)) continue;
            var resultTitle = ExtractSearchTitle(item);
            if (Empty(resultTitle)) continue;
            var url = href.StartsWith("http", OrdinalIgnoreCase) ? href : $"{BaseUrl}{href}";
            var cover = item.QuerySelector("img")?.GetAttribute("src");
            results.Add(new SourceSeriesResult(seriesId, resultTitle, url, cover));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var doc = await GetEpisodeDocumentAsync(sourceSeriesId, ct);
        var title = doc.QuerySelector("h1.series-header-title")?.TextContent.Trim() ?? sourceSeriesId;
        var description = doc.QuerySelector("p.series-header-description")?.TextContent.Trim();
        if (Empty(description))
            description = doc.QuerySelector("meta[property='og:description']")?.GetAttribute("content")?.Trim();
        var cover = doc.QuerySelector("meta[property='og:image']")?.GetAttribute("content");
        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/episode/{sourceSeriesId}", cover, description);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var doc = await GetEpisodeDocumentAsync(sourceSeriesId, ct);
        var aggregateId = ReadAggregateId(doc, sourceSeriesId);
        List<SourceChapter> chapters = [];
        var seen = new HashSet<string>(Ord);
        var offset = 0;
        var firstPageCount = -1;
        for (var page = 0; page < 100; page++) {
            var url = $"api/viewer/pagination_readable_products?type=episode&aggregate_id={aggregateId}" +
                       $"&sort_order=desc&offset={offset}";
            var json = await Client.GetStringAsync(url, ct);
            using var parsed = JsonDocument.Parse(json);
            var items = parsed.RootElement;
            if (items.ValueKind != JsonValueKind.Array || items.GetArrayLength() == 0) break;
            var count = items.GetArrayLength();
            if (firstPageCount < 0) firstPageCount = count;
            var parsedOnPage = 0;
            var newOnPage = 0;
            foreach (var item in items.EnumerateArray()) {
                var chapter = ParseChapterItem(item, sourceSeriesId);
                if (chapter is not null) {
                    chapters.Add(chapter);
                    parsedOnPage++;
                    if (seen.Add(chapter.SourceChapterId)) newOnPage++;
                }
            }
            if (parsedOnPage > 0 && newOnPage == 0) break;
            offset += count;
            if (count < firstPageCount) break;
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var episodeUrl = chapter.Url ?? $"{BaseUrl}/episode/{chapter.SourceChapterId}";
        var html = await Client.GetStringAsync($"episode/{chapter.SourceChapterId}", ct);
        var doc = await Parser.ParseDocumentAsync(html, ct);
        var raw = doc.QuerySelector("script#episode-json")?.GetAttribute("data-value");
        if (Empty(raw)) {

            throw new InvalidOperationException($"{Name}: episode {chapter.SourceChapterId} has no episode-json");
        }
        using var json = JsonDocument.Parse(raw);
        if (!json.RootElement.TryGetProperty("readableProduct", out var readableProduct) ||
            !readableProduct.TryGetProperty("pageStructure", out var pageStructure) ||
            pageStructure.ValueKind != JsonValueKind.Object ||
            !pageStructure.TryGetProperty("pages", out var pageArray) ||
            pageArray.ValueKind != JsonValueKind.Array)
            throw new ChapterLockedException($"{Name}: episode {chapter.SourceChapterId} is locked");
        var choJuGiga = pageStructure.TryGetProperty("choJuGiga", out var choJuGigaEl) ? choJuGigaEl.GetString() : null;
        var headers = new Dictionary<string, string> { ["Referer"] = episodeUrl };
        List<PageRequest> pages = [];
        foreach (var pageEl in pageArray.EnumerateArray()) {
            if (pageEl.TryGetProperty("type", out var typeEl) && typeEl.GetString() != "main") continue;
            var src = pageEl.TryGetProperty("src", out var srcEl) ? srcEl.GetString() : null;
            if (Empty(src)) continue;
            if (choJuGiga == "baku")
                pages.Add(new PageRequest(src, headers, Fetch: token => FetchAndDescrambleAsync(src, episodeUrl, token)));
            else pages.Add(new PageRequest(src, headers));
        }
        return new ChapterPages(pages);
    }

    static string? EpisodeIdFromTail(string tail) {
        var end = tail.IndexOfAny(['/', '?', '#']);
        var id = end < 0 ? tail : tail[..end];
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    static string? ExtractSearchTitle(AngleSharp.Dom.IElement item) {
        var classic = item.QuerySelector(".series-title")?.TextContent.Trim();
        if (!Empty(classic)) return classic;
        var next = item.QuerySelector("p[class^='SearchResultItem_series_title__']")?.TextContent.Trim();
        if (!Empty(next)) return next;
        var dataTitle = item.GetAttribute("data-title");
        return !Empty(dataTitle) ? dataTitle : item.QuerySelector("img")?.GetAttribute("alt");
    }

    async Task<AngleSharp.Dom.IDocument> GetEpisodeDocumentAsync(string episodeId, CancellationToken ct) {
        var html = await Client.GetStringAsync($"episode/{episodeId}", ct);
        return await Parser.ParseDocumentAsync(html, ct);
    }

    string ReadAggregateId(AngleSharp.Dom.IDocument doc, string episodeId) {
        var aggregateId = doc.QuerySelector("script.js-valve")?.GetAttribute("data-giga_series");
        if (Empty(aggregateId))
            aggregateId = doc.QuerySelector(".js-readable-products-pagination")?.GetAttribute("data-aggregate-id");
        if (Empty(aggregateId))
            throw new InvalidOperationException($"{Name}: no aggregate id found on episode {episodeId}");
        return aggregateId;
    }

    SourceChapter? ParseChapterItem(JsonElement item, string sourceSeriesId) {
        var id = item.TryGetProperty("readable_product_id", out var idEl) ? idEl.GetString() : null;
        if (Empty(id)) return null;
        var isFree = item.TryGetProperty("purchase_info", out var purchaseInfo) &&
                     purchaseInfo.ValueKind == JsonValueKind.Object &&
                     purchaseInfo.TryGetProperty("is_free", out var isFreeEl) &&
                     isFreeEl.ValueKind == JsonValueKind.True;
        if (!isFree)
            isFree = item.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
                     status.TryGetProperty("label", out var labelEl) &&
                     labelEl.GetString() == "is_free";
        if (!isFree) {

            return null;
        }
        var title = item.TryGetProperty("title", out var titleEl) ? titleEl.GetString() : null;
        DateTime? releaseDate = null;
        if (item.TryGetProperty("display_open_at", out var dateEl) && dateEl.ValueKind == JsonValueKind.String &&
            DateTime.TryParse(
                dateEl.GetString(), Inv,
                AdjustToUniversal | AssumeUniversal, out var parsedDate))
            releaseDate = parsedDate;
        var number = GigaViewerChapterNumber.Parse(title);
        return new SourceChapter(
            Name, sourceSeriesId, id, NumberRaw: title, Number: number, Volume: null, Title: title, Language: "ja",
            ReleaseDate: releaseDate, Url: $"{BaseUrl}/episode/{id}");
    }

    async Task<byte[]> FetchAndDescrambleAsync(string src, string episodeUrl, CancellationToken ct) {
        PublicAddressGuard.EnsureAllowed(src);
        using var request = new HttpRequestMessage(HttpMethod.Get, src);
        request.Headers.Referrer = new Uri(episodeUrl);
        using var response = await ImageClient.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return await ImageWorkGate.RunAsync(() => Task.FromResult(GigaViewerDescrambler.Descramble(bytes)), ImageWorkGate.Weigh(bytes), ct);
    }
}
