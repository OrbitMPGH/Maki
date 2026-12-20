namespace Maki.Sources.TeamX;

public partial class TeamXSource(IHtmlFetcher htmlFetcher) : FetcherSourceBase(htmlFetcher, "teamx") {
    public override string Name => "teamx";
    public override string DisplayName => "Team-X";
    public override string BaseUrl => Environment.GetEnvironmentVariable("MAKI_SOURCE_TEAMX_BASEURL")?.TrimEnd('/') ?? "https://olympustaff.com";
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public override SourceKind Kind => SourceKind.Scanlator;
    public override SourceContent Content => SourceContent.Manhwa | SourceContent.Manga;
    public override IReadOnlyList<string> SupportedLanguages => ["ar"];

    [GeneratedRegex(@"^\s*الفصل\s+(رقم\s+)?0*\d+(\.\d+)?\s*$")] private static partial Regex InvalidChapterTitle();
    public override string? ResolveSeriesIdFromUrl(Uri url) => SingleSegmentTail(url, "/series/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"{BaseUrl}/search?keyword={Uri.EscapeDataString(title)}", ct);
        List<SourceSeriesResult> results = [];
        foreach (var card in doc.QuerySelectorAll("div.tx-grid a.tx-card")) {
            var href = card.Href();
            var name = card.TextOf("h3.tx-card-title");
            if (href is null || name is null || !Uri.TryCreate(href, UriKind.Absolute, out var uri) || ResolveSeriesIdFromUrl(uri) is not { } id) continue;
            results.Add(new SourceSeriesResult(id, name, href, FullCover(card.AttrOf("div.tx-card-poster img", "src"))));
        }
        return results;
    }

    static string? FullCover(string? thumb) {
        if (Empty(thumb)) return thumb;
        var slash = thumb.LastIndexOf('/');
        var file = slash >= 0 ? thumb[(slash + 1)..] : thumb;
        return file.StartsWith("thumbnail_", Ordinal) ? thumb[..(slash + 1)] + file["thumbnail_".Length..] : thumb;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var url = $"{BaseUrl}/series/{sourceSeriesId}";
        var doc = await FetchSeriesPageAsync(url, ct);
        var status = doc.QuerySelectorAll("div.full-list-info")
            .Select(b => b.QuerySelectorAll("small"))
            .FirstOrDefault(l => l.Length >= 2 && l[0].TextContent.Contains("الحالة"))?[1].TextContent.Trim() switch {
                "مستمرة" or "قادم قريبًا" => "Ongoing", "مكتمل" => "Completed", _ => null
            };
        return new SourceSeriesDetail(sourceSeriesId, doc.TextOf("div.author-info-title h1") ?? sourceSeriesId, url,
            doc.AttrOf("div.text-right img", "src"), doc.TextOf("div.review-content") ?? doc.TextOf("div.review-content p"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var firstUrl = $"{BaseUrl}/series/{sourceSeriesId}";
        var doc = await FetchSeriesPageAsync(firstUrl, ct);
        List<SourceChapter> chapters = [.. ParseChapterCards(sourceSeriesId, doc)];
        var lastPage = doc.QuerySelectorAll("ul.pagination a.page-link")
            .Select(l => int.TryParse(l.TextContent.Trim(), out var p) ? p : 1).DefaultIfEmpty(1).Max();
        for (var page = 2; page <= lastPage; page++)
            chapters.AddRange(ParseChapterCards(sourceSeriesId, await FetchSeriesPageAsync($"{firstUrl}?page={page}", ct)));
        return Normalize(chapters);
    }

    List<SourceChapter> ParseChapterCards(string sourceSeriesId, IDocument doc) {
        List<SourceChapter> chapters = [];
        foreach (var card in doc.QuerySelectorAll("div.chapter-card")) {
            if (card.QuerySelector("span.locked") is not null) continue;
            var href = card.AttrOf("a.chapter-link", "href");
            var raw = card.Attr("data-number");
            if (href is null || raw is null) continue;
            var parsed = ChapterNumberParser.Parse(raw);
            DateTime? release = long.TryParse(card.GetAttribute("data-date"), out var unix) ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : null;
            var chTitle = card.TextOf("div.chapter-title")?.TrimEnd('\u200F').Trim();
            if (Blank(chTitle) || chTitle == raw || InvalidChapterTitle().IsMatch(chTitle)) chTitle = null;
            chapters.Add(MakeChapter(sourceSeriesId, href[(href.LastIndexOf('/') + 1)..], raw, parsed.Number, parsed.Volume, chTitle, releaseDate: release, url: href));
        }
        return chapters;
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var url = $"{BaseUrl}/series/{chapter.SourceSeriesId}/{chapter.SourceChapterId}";
        var html = await Fetcher.GetHtmlAsync(url, ct);
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);
        var imageList = doc.QuerySelector("div.image_list")
            ?? throw new InvalidOperationException($"Team-X chapter page did not look like a chapter page: {url} ({BodyText.Snippet(html)})");
        var urls = imageList.QuerySelectorAll("img.manga-chapter-img, canvas[data-src]")
            .Select(el => el.LocalName == "canvas" ? el.Attr("data-src") : el.Src()).OfType<string>();
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    async Task<IDocument> FetchSeriesPageAsync(string url, CancellationToken ct) {
        var html = await Fetcher.GetHtmlAsync(url, ct);
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);
        if (doc.QuerySelector("div.author-info-title h1") is null)
            throw new InvalidOperationException($"Team-X series page did not look like a series page: {url} ({BodyText.Snippet(html)})");
        return doc;
    }
}
