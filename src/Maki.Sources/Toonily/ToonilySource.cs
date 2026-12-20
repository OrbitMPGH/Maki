namespace Maki.Sources.Toonily;

public partial class ToonilySource(IHtmlFetcher htmlFetcher) : FetcherSourceBase(htmlFetcher, "toonily") {
    static readonly IReadOnlyDictionary<string, string> MatureCookie =
        new Dictionary<string, string> { ["toonily-mature"] = "1" };

    public override string Name => "toonily";
    public override string DisplayName => "Toonily";
    public override bool ReleaseDatesAreReliable => false;
    public override string BaseUrl => "https://toonily.com";
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public override SourceContent Content => SourceContent.Manhwa;
    public override SourceRating Rating => SourceRating.Adult;
    public override IReadOnlyList<string> CoverHosts => ["tnlycdn.com"];

    public override string? ResolveSeriesIdFromUrl(Uri url) =>
        SingleSegmentTail(url, "/serie/") ?? SingleSegmentTail(url, "/webtoon/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        try { return await SearchViaAjaxAsync(title, ct); } catch (HttpRequestException) { return await SearchViaFallbackAsync(title, ct); } catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return await SearchViaFallbackAsync(title, ct); }
    }

    async Task<IReadOnlyList<SourceSeriesResult>> SearchViaAjaxAsync(string title, CancellationToken ct) {
        var body = SourceHelp.BuildFormBody(
            ("action", "madara_load_more"), ("page", "0"), ("template", "madara-core/content/content-archive"),
            ("vars[paged]", "1"), ("vars[template]", "archive"), ("vars[posts_per_page]", "25"), ("vars[post_type]", "wp-manga"),
            ("vars[post_status]", "publish"), ("vars[manga_archives_item_layout]", "big_thumbnail"), ("vars[s]", title));
        var html = await Fetcher.FetchAsync(new HtmlFetchRequest($"{BaseUrl}/wp-admin/admin-ajax.php", MatureCookie, body), ct);
        return ToResults(MadaraParser.ParseArchive(await SourceHelp.ParseHtmlAsync(html, ct)));
    }

    async Task<IReadOnlyList<SourceSeriesResult>> SearchViaFallbackAsync(string title, CancellationToken ct) {
        var slug = SearchSlug(title);
        if (slug.Length == 0) return [];
        var html = await Fetcher.FetchAsync(new HtmlFetchRequest($"{BaseUrl}/search/{slug}", MatureCookie), ct);
        return ToResults(MadaraParser.ParseArchive(await SourceHelp.ParseHtmlAsync(html, ct)));
    }

    internal static string SearchSlug(string title) => UrlText.Slugify(title, '-');

    IReadOnlyList<SourceSeriesResult> ToResults(IReadOnlyList<MadaraParser.ArchiveItem> items) {
        List<SourceSeriesResult> results = [];
        var seen = new HashSet<string>(Ord);
        foreach (var item in items) {
            var id = Uri.TryCreate(item.Href, UriKind.Absolute, out var uri) ? ResolveSeriesIdFromUrl(uri) : null;
            if (id is null || !seen.Add(id)) continue;
            results.Add(new SourceSeriesResult(id, item.Title, $"{BaseUrl}/serie/{id}/", item.CoverUrl));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var id = NormalizeSeriesId(sourceSeriesId);
        var info = MadaraParser.ParseSeries(await GetHtmlAsync($"{BaseUrl}/serie/{id}/", ct));
        return new SourceSeriesDetail(id, info.Title ?? id, $"{BaseUrl}/serie/{id}/", info.CoverUrl, info.Description, MapStatus(info.Status));
    }

    internal static string? MapStatus(string? raw) => raw?.Trim().ToLowerInvariant() switch {
        "ongoing" => "Ongoing",
        "completed" or "ended" => "Completed",
        _ => null
    };

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var id = NormalizeSeriesId(sourceSeriesId);
        var doc = await GetHtmlAsync($"{BaseUrl}/serie/{id}/", ct);
        return Normalize(MadaraParser.ParseChapters(doc).Select(i => ToChapter(id, i)).OfType<SourceChapter>());
    }

    SourceChapter? ToChapter(string seriesId, MadaraParser.ChapterItem item) {
        var chapterId = Uri.TryCreate(new Uri(BaseUrl), item.Href, out var hrefUri)
            ? PathTail(hrefUri, $"/serie/{seriesId}/", firstSegmentOnly: true) : null;
        if (chapterId is null) return null;
        var date = SourceHelp.ParseUtc(item.DateText, "MMM d, yy") ?? RelativeDate.Parse(item.DateText);
        return ParsedChapter(seriesId, chapterId, item.Name, item.Href, item.VolumeRaw, releaseDate: date, url: item.Href);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var id = NormalizeSeriesId(chapter.SourceSeriesId);
        var doc = await GetHtmlAsync($"{BaseUrl}/serie/{id}/{chapter.SourceChapterId}/", ct);
        var urls = MadaraParser.ParsePages(doc)
            .Select(img => (Img: img, Url: MadaraParser.ImageUrl(img)))
            .Where(p => !Blank(p.Url) && !IsPromoImage(p.Img, p.Url!))
            .Select(p => p.Url!);
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    static bool IsPromoImage(IElement img, string url) =>
        img.GetAttribute("id") == "image-999" || url.Contains("/wp-content/", OrdinalIgnoreCase);

    string NormalizeSeriesId(string id) =>
        !id.StartsWith("http", OrdinalIgnoreCase) ? id.Trim('/')
        : Uri.TryCreate(id, UriKind.Absolute, out var uri) ? ResolveSeriesIdFromUrl(uri) ?? id : id;
}
