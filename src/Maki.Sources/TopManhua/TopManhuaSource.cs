namespace Maki.Sources.TopManhua;

public class TopManhuaSource(IHttpClientFactory httpClientFactory, TopManhuaImageBrowser imageBrowser)
    : HttpSourceBase(httpClientFactory, HttpClientName), IPageCountSource {
    public const string HttpClientName = "source-topmanhua";
    static readonly IReadOnlyDictionary<string, string> PageHeaders = new Dictionary<string, string> {
        ["Referer"] = "https://www.topmanhua.fan/",
        ["User-Agent"] = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:153.0) Gecko/20100101 Firefox/153.0",
        ["Accept"] = "image/avif,image/webp,image/png,image/svg+xml,image/*;q=0.8,*/*;q=0.5",
        ["Accept-Language"] = "en-US,en;q=0.9", ["Sec-Fetch-Dest"] = "image", ["Sec-Fetch-Mode"] = "no-cors",
        ["Sec-Fetch-Site"] = "cross-site", ["Sec-GPC"] = "1", ["Priority"] = "u=5, i"
    };

    public override string Name => "topmanhua";
    public override string DisplayName => "TopManhua";
    public override bool ReleaseDatesAreReliable => false;
    public override string BaseUrl => "https://www.topmanhua.fan";
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr | SourceCapabilities.NeedsBrowser;
    public override SourceContent Content => SourceContent.Manhwa | SourceContent.Manhua;
    public override SourceRating Rating => SourceRating.Mature;
    public override IReadOnlyList<string> CoverHosts => ["2xstorage.com", "zinmanga1.com"];

    public override string? ResolveSeriesIdFromUrl(Uri url) => SingleSegmentTail(url, "/manhua/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"?s={Uri.EscapeDataString(title)}&post_type=wp-manga", ct);
        List<SourceSeriesResult> results = [];
        var seen = new HashSet<string>(Ord);
        foreach (var item in doc.QuerySelectorAll(".c-tabs-item > div")) {
            var link = item.QuerySelector(".post-title > h3 > a");
            if (link is null || ResolveHref(link.GetAttribute("href")) is not { } hrefUri) continue;
            var path = hrefUri.AbsolutePath.TrimStart('/');
            var id = path.StartsWith("manhua/", Ordinal) ? path["manhua/".Length..] : path;
            if (!seen.Add(id)) continue;
            var titleText = link.HasChildNodes ? link.FirstChild!.TextContent.Trim() : link.TextContent.Trim();
            results.Add(new SourceSeriesResult(id, titleText, hrefUri.AbsoluteUri, item.QuerySelector("img")?.GetAttribute("src")));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"manhua/{sourceSeriesId}", ct);
        var statusText = doc.TextOf("div.post-content_item:nth-child(2)");
        var status = statusText switch {
            not null when statusText.Contains("Ongoing", OrdinalIgnoreCase) => "Ongoing",
            not null when statusText.Contains("Completed", OrdinalIgnoreCase) => "Completed",
            _ => null
        };
        return new SourceSeriesDetail(
            sourceSeriesId, doc.TextOf(".post-title > h1") ?? sourceSeriesId, $"{BaseUrl}/manhua/{sourceSeriesId}",
            doc.QuerySelector("div.summary_image > a > img")?.GetAttribute("src"),
            doc.QuerySelector(".summary__content > p:nth-child(2)")?.TextContent.Trim(), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"manhua/{sourceSeriesId}", ct);
        List<SourceChapter> chapters = [];
        foreach (var row in doc.QuerySelectorAll(".chapter-list > div")) {
            var link = row.QuerySelector("a");
            var href = link.Href();
            if (link is null || href is null) continue;
            var beforeC = href.LastIndexOf("/chapter-", Ordinal);
            var chapterId = beforeC >= 0 ? href[(beforeC + 1)..] : href;
            chapters.Add(ParsedChapter(
                sourceSeriesId, chapterId, link.TextContent.Trim(), href,
                releaseDate: SourceHelp.ParseUtc(row.TextOf(".chapter-release-date")), url: href));
        }
        return Normalize(chapters);
    }

    public async Task<int> CountPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
        (await PageUrlsAsync(chapter, ct)).Count;

    async Task<List<string>> PageUrlsAsync(SourceChapter chapter, CancellationToken ct) {
        var doc = await GetHtmlAsync($"manhua/{chapter.SourceSeriesId}/{chapter.SourceChapterId}", ct);
        var urls = doc.QuerySelectorAll(".reading-content > div > img")
            .Select(img => img.Attr("data-src")).OfType<string>().ToList();
        return urls.Count > 0 ? urls
            : throw new InvalidOperationException($"No page images found for TopManhua chapter {chapter.SourceChapterId}");
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var urls = await PageUrlsAsync(chapter, ct);
        var capturable = new List<string>(urls.Count);
        var hostVerdicts = new Dictionary<string, bool>(OrdIgnoreCase);
        foreach (var url in urls) {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
            var key = uri.Scheme + "://" + uri.IdnHost;
            if (!hostVerdicts.TryGetValue(key, out var allowed))
                allowed = hostVerdicts[key] = await PublicAddressGuard.IsPublicHostAsync(uri, ct);
            if (allowed) capturable.Add(url);
        }
        var staged = await imageBrowser.FetchImagesAsync($"{BaseUrl}/manhua/{chapter.SourceSeriesId}/{chapter.SourceChapterId}", capturable, ct);
        return BuildStagedPages(urls, PageHeaders, staged);
    }

    internal static ChapterPages BuildStagedPages(IReadOnlyList<string> urls, IReadOnlyDictionary<string, string> headers, TopManhuaImageBrowser.StagedImages staged) {
        var remaining = new ConcurrentDictionary<string, int>(Ord);
        foreach (var url in urls) remaining.AddOrUpdate(url, 1, static (_, c) => c + 1);
        var pages = urls.Select(url => staged.TryGetPath(url, out var path)
            ? new PageRequest(url, headers, Fetch: async token => {
                try { return await File.ReadAllBytesAsync(path, token); } finally { if (remaining.AddOrUpdate(url, 0, static (_, c) => c - 1) <= 0) TryDeleteFile(path); }
            }, SkipCooldown: true)
            : new PageRequest(url, headers)).ToList();
        return new ChapterPages(pages, staged.Dispose);
    }

    static void TryDeleteFile(string path) {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
