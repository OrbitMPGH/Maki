namespace Maki.Sources.MangaWorld;

public partial class MangaWorldSource(IHtmlFetcher htmlFetcher) : FetcherSourceBase(htmlFetcher, "mangaworld") {
    static readonly CultureInfo ItalianCulture = CultureInfo.GetCultureInfo("it-IT");

    public override string Name => "mangaworld";
    public override string DisplayName => "MangaWorld";
    public override string BaseUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_MANGAWORLD_BASEURL")?.TrimEnd('/') ?? "https://www.mangaworld.mx";
    public override IReadOnlyList<string> SupportedLanguages => ["it"];

    [GeneratedRegex(@"capitolo\s*(\d+(?:\.\d+)?)", IgnoreCase)] private static partial Regex CapitoloPattern();
    public override string? ResolveSeriesIdFromUrl(Uri url) =>
        PathTail(url, "/manga/") is { } tail && tail.Split('/').Length == 2 ? tail : null;

    async Task<IDocument> FetchDocAsync(string url, CancellationToken ct) {
        var html = await Fetcher.GetHtmlAsync(url, ct);
        if (html.Contains("MWCookie", Ordinal))
            throw new InvalidOperationException("MangaWorld served an MWCookie interstitial instead of the page");
        return await SourceHelp.ParseHtmlAsync(html, ct);
    }

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var doc = await FetchDocAsync($"{BaseUrl}/archive?keyword={Uri.EscapeDataString(title)}", ct);
        List<SourceSeriesResult> results = [];
        foreach (var entry in doc.QuerySelectorAll("div.comics-grid div.entry")) {
            var link = entry.QuerySelector("a.thumb");
            var href = link.Href();
            if (href is null || SeriesIdFromHref(href) is not { } seriesId) continue;
            var titleText = link.Attr("title") ?? entry.TextOf("p.name a.manga-title");
            if (titleText is null) continue;
            results.Add(new SourceSeriesResult(seriesId, titleText, $"{BaseUrl}/manga/{seriesId}",
                entry.AttrOf("a.thumb img", "src"), entry.TextOf("div.story")));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var doc = await FetchDocAsync($"{BaseUrl}/manga/{sourceSeriesId}", ct);
        var info = doc.QuerySelector("div.comic-info");
        var status = info?.TextOf("a[href*='/archive?status=']") switch { "In corso" => "Ongoing", "Finito" => "Completed", _ => null };
        return new SourceSeriesDetail(sourceSeriesId, info?.TextOf("h1.name") ?? sourceSeriesId,
            $"{BaseUrl}/manga/{sourceSeriesId}", info?.AttrOf(".thumb > img", "src"), doc.TextOf("#noidungm"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var doc = await FetchDocAsync($"{BaseUrl}/manga/{sourceSeriesId}", ct);
        List<SourceChapter> chapters = [];
        foreach (var div in doc.QuerySelectorAll(".chapters-wrapper .chapter")) {
            var link = div.QuerySelector("a.chap");
            var href = link.Href();
            if (href is null || ChapterIdFromHref(href) is not { } chapterId) continue;
            var raw = div.TextOf("span.d-inline-block");
            var vol = EnclosingVolumeName(div);
            var m = CapitoloPattern().Match(raw ?? "");
            var parsed = ChapterNumberParser.Parse(m.Success ? m.Groups[1].Value : raw, vol);
            var date = SourceHelp.ParseUtc(div.QuerySelectorAll("i.chap-date").LastOrDefault().Text(), "dd MMMM yyyy", ItalianCulture);
            var fallback = parsed.Number is null ? raw ?? AnchorTextWithoutDate(link) ?? vol ?? chapterId : null;
            chapters.Add(MakeChapter(sourceSeriesId, chapterId, raw, parsed.Number, parsed.Volume, fallback, releaseDate: date, url: href));
        }
        return Normalize(chapters);
    }

    static string? AnchorTextWithoutDate(IElement? link) {
        if (link is null) return null;
        var clone = (IElement)link.Clone(deep: true);
        foreach (var d in clone.QuerySelectorAll("i.chap-date").ToList()) d.Remove();
        return clone.Text();
    }

    static string? EnclosingVolumeName(IElement div) {
        for (var node = div.ParentElement; node is not null; node = node.ParentElement) {
            if (node.ClassList.Contains("volume-element")) return node.TextOf("p.volume-name");
            if (node.ClassList.Contains("chapters-wrapper")) return null;
        }
        return null;
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var doc = await FetchDocAsync($"{BaseUrl}/manga/{chapter.SourceSeriesId}/read/{chapter.SourceChapterId}?style=list", ct);
        return PagesOrThrow(doc.QuerySelectorAll("div#page img.page-image").Select(i => i.Src()).OfType<string>(), chapter.SourceChapterId, locked: true);
    }

    static string? SeriesIdFromHref(string href) {
        var path = Uri.TryCreate(href, UriKind.Absolute, out var uri) ? uri.AbsolutePath : href;
        var idx = path.IndexOf("/manga/", OrdinalIgnoreCase);
        if (idx < 0) return null;
        var segs = path[(idx + 7)..].Trim('/').Split('/');
        return segs.Length >= 2 ? $"{segs[0]}/{segs[1]}" : null;
    }

    static string? ChapterIdFromHref(string href) {
        var idx = href.IndexOf("/read/", OrdinalIgnoreCase);
        if (idx < 0) return null;
        var id = href[(idx + 6)..].Trim('/').Split('/', '?')[0];
        return id.Length == 0 ? null : id;
    }
}
