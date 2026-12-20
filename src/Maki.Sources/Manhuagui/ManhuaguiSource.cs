using AngleSharp.Html.Dom;

namespace Maki.Sources.Manhuagui;

public partial class ManhuaguiSource(IHttpClientFactory httpClientFactory) : ISource {
    public const string HttpClientName = "source-manhuagui";
    private static readonly HtmlParser Parser = new();
    private static readonly string[] SkippedSectionMarkers = ["番外", "外传", "外傳"];
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase) {
        "manhuagui.com", "www.manhuagui.com", "tw.manhuagui.com", "m.manhuagui.com", "mhgui.com", "www.mhgui.com", "tw.mhgui.com",
        "m.mhgui.com"};
    public string Name => "manhuagui";
    public string DisplayName => "Manhuagui";
    public string BaseUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_MANHUAGUI_BASEURL")?.TrimEnd('/') ?? "https://www.manhuagui.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manhua;
    // BaoziManhuaSource already publishes zh-Hans; keeping the same tag stops a series linked to
    // both sources from splitting into two languages.
    public IReadOnlyList<string> SupportedLanguages => ["zh-Hans"];
    // Covers and page images both live on the CDN host, not on BaseUrl's own domain.
    public IReadOnlyList<string> CoverHosts => ["mhgui.com"];
    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    [GeneratedRegex(@"^/comic/(\d+)/?$")]
    private static partial Regex SeriesPathRegex();
    public string? ResolveSeriesIdFromUrl(Uri url) {
        if (!AllowedHosts.Contains(url.Host) && SourceUrl.PathTail(url, BaseUrl, "/comic/", firstSegmentOnly: true) is null)
            return null;
        var match = SeriesPathRegex().Match(url.AbsolutePath);
        return match.Success ? match.Groups[1].Value : null;
    }

    // ── Search ────────────────────────────────────────────────────────
    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var html = await Client.GetStringAsync($"s/{Uri.EscapeDataString(title)}_p1.html", ct);
        var doc = await Parser.ParseDocumentAsync(html, ct);
        var results = new List<SourceSeriesResult>();
        foreach (var item in doc.QuerySelectorAll("div.book-result > ul > li")) {
            var link = item.QuerySelector("div.book-detail dl > dt > a[href][title]");
            var href = link?.GetAttribute("href");
            var name = link?.GetAttribute("title");
            if (string.IsNullOrEmpty(href) || string.IsNullOrEmpty(name)) continue;
            if (!Uri.TryCreate(new Uri(BaseUrl), href, out var seriesUri)) continue;
            var seriesId = SourceUrl.PathTail(seriesUri, BaseUrl, "/comic/", firstSegmentOnly: true);
            if (seriesId is null) continue;
            var cover = item.QuerySelector("div.book-cover a.bcover img")?.GetAttribute("src");
            results.Add(new SourceSeriesResult(seriesId, name, $"{BaseUrl}{href}", NormalizeCoverUrl(cover)));
        }
        return results;
    }

    // ── Series detail ─────────────────────────────────────────────────
    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var doc = await GetSeriesDocumentAsync(sourceSeriesId, ct);
        var title = doc.QuerySelector("div.book-title > h1")?.TextContent.Trim() ?? sourceSeriesId;
        var cover = doc.QuerySelector("p.hcover > img")?.GetAttribute("src");
        var description = (doc.QuerySelector("#intro-all")?.TextContent ?? doc.QuerySelector("#intro-cut")?.TextContent)?.Trim();
        var status = ParseStatus(FirstStatusRedText(doc));
        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/comic/{sourceSeriesId}/", NormalizeCoverUrl(cover), description, status);
    }

    // ── Chapters ──────────────────────────────────────────────────────
    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var doc = await GetSeriesDocumentAsync(sourceSeriesId, ct);
        var statusLi = doc.QuerySelector("li.status");
        var reds = statusLi?.QuerySelectorAll("span.red").ToList();
        var latestHref = statusLi?.QuerySelector("a.blue")?.GetAttribute("href");
        var latestDateText = reds is { Count: > 1 } ? reds[1].TextContent.Trim() : null;
        DateTime? latestDate = latestDateText is not null &&
            DateTime.TryParseExact(
                latestDateText, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedDate)
                ? parsedDate
                : null;
        var chapters = new List<SourceChapter>();
        var chapterDiv = doc.QuerySelector("div.chapter");
        var headings = chapterDiv?.Children.Where(c => c.TagName.Equals("h4", StringComparison.OrdinalIgnoreCase))
            ?? Enumerable.Empty<IElement>();
        foreach (var heading in headings) {
            var sectionName = heading.QuerySelector("span")?.TextContent.Trim() ?? "";
            var listContainer = FindChapterListContainer(heading);
            if (listContainer is null || SkippedSectionMarkers.Any(sectionName.Contains)) continue;
            foreach (var link in listContainer.QuerySelectorAll("ul > li > a.status0")) {
                var href = link.GetAttribute("href");
                var label = link.GetAttribute("title") ?? link.TextContent.Trim();
                if (string.IsNullOrEmpty(href)) continue;
                var (number, volume) = ClassifyEntry(label);
                if (number is null && volume is null) continue;
                var chapterId = System.IO.Path.GetFileNameWithoutExtension(href);
                var isLatest = href.Equals(latestHref, StringComparison.Ordinal);
                chapters.Add(
        new SourceChapter(
                    Name, sourceSeriesId, chapterId, label, number, volume, Title: label, Language: "zh-Hans",
                    ReleaseDate: isLatest ? latestDate : null, Url: $"{BaseUrl}{href}"));
            }
        }
        return SourceChapterList.Normalize(chapters);
    }

    // ── Pages ─────────────────────────────────────────────────────────
    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var html = await Client.GetStringAsync($"comic/{chapter.SourceSeriesId}/{chapter.SourceChapterId}.html", ct);
        var data = PackedScript.Unpack(html);
        if (data.Files.Count == 0)
            throw new ChapterLockedException($"manhuagui chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId} has no pages");
        var encodedPath = "/" + string.Join('/', data.Path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString)) + "/";
        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/" };
        var pages = data.Files
            .Select(file => new PageRequest($"https://i.hamreus.com{encodedPath}{file}?e={data.Sl.E}&m={data.Sl.M}", headers))
            .ToList();
        return new ChapterPages(pages);
    }

    // ── Helpers ───────────────────────────────────────────────────────
    private async Task<IHtmlDocument> GetSeriesDocumentAsync(string sourceSeriesId, CancellationToken ct) {
        var html = await Client.GetStringAsync($"comic/{sourceSeriesId}/", ct);
        var doc = await Parser.ParseDocumentAsync(html, ct);
        var viewState = doc.QuerySelector("input#__VIEWSTATE")?.GetAttribute("value");
        if (string.IsNullOrEmpty(viewState)) return doc;
        var decompressed = LzString.DecompressFromBase64(viewState);
        var target = doc.QuerySelector("#erroraudit_show");
        if (!string.IsNullOrEmpty(decompressed) && target is not null) {
            var hiddenDoc = await Parser.ParseDocumentAsync(decompressed, ct);
            target.InnerHtml = hiddenDoc.Body?.InnerHtml ?? decompressed;
        }
        return doc;
    }

    private static IElement? FindChapterListContainer(IElement heading) {
        for (var sibling = heading.NextElementSibling; sibling is not null; sibling = sibling.NextElementSibling) {
            if (sibling.TagName.Equals("h4", StringComparison.OrdinalIgnoreCase)) return null;
            if (sibling.ClassList.Contains("chapter-list") || sibling.Id == "erroraudit_show") return sibling;
        }
        return null;
    }

    private static (decimal? Number, int? Volume) ClassifyEntry(string label) {
        if (CjkChapterNumber.Chapter(label) is { } chapter) return (chapter, null);
        return (null, CjkChapterNumber.Volume(label));
    }

    private static string? FirstStatusRedText(IHtmlDocument doc) => doc.QuerySelector("li.status span.red")?.TextContent.Trim();
    private static string? ParseStatus(string? statusText) => statusText switch {
        "连载中" or "連載中" => "Ongoing",
        "已完结" or "已完結" => "Completed",
        _ => null
    };
    private static string? NormalizeCoverUrl(string? url) =>
        url is null ? null : url.StartsWith("//", StringComparison.Ordinal) ? $"https:{url}" : url;
}
