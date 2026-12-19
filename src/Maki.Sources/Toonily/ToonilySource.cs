namespace Maki.Sources.Toonily;

public partial class ToonilySource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("toonily");

    private static readonly IReadOnlyDictionary<string, string> MatureCookie =
        new Dictionary<string, string> { ["toonily-mature"] = "1" };

    public string Name => "toonily";
    public string DisplayName => "Toonily";
    public bool ReleaseDatesAreReliable => false;
    public string BaseUrl => "https://toonily.com";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public SourceContent Content => SourceContent.Manhwa;
    public SourceRating Rating => SourceRating.Adult;
    public IReadOnlyList<string> CoverHosts => ["tnlycdn.com"];

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        (SourceUrl.PathTail(url, BaseUrl, "/serie/") ?? SourceUrl.PathTail(url, BaseUrl, "/webtoon/")) is { } tail && !tail.Contains('/')
            ? tail : null;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        try { return await SearchViaAjaxAsync(title, ct); }
        catch (HttpRequestException) { return await SearchViaFallbackAsync(title, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return await SearchViaFallbackAsync(title, ct); }
    }

    private async Task<IReadOnlyList<SourceSeriesResult>> SearchViaAjaxAsync(string title, CancellationToken ct)
    {
        var body = SourceHelp.BuildFormBody(
            ("action", "madara_load_more"),
            ("page", "0"),
            ("template", "madara-core/content/content-archive"),
            ("vars[paged]", "1"),
            ("vars[template]", "archive"),
            ("vars[posts_per_page]", "25"),
            ("vars[post_type]", "wp-manga"),
            ("vars[post_status]", "publish"),
            ("vars[manga_archives_item_layout]", "big_thumbnail"),
            ("vars[s]", title));
        var html = await _fetcher.FetchAsync(new HtmlFetchRequest($"{BaseUrl}/wp-admin/admin-ajax.php", MatureCookie, body), ct);
        return ToResults(MadaraParser.ParseArchive(await SourceHelp.ParseHtmlAsync(html, ct)));
    }

    private async Task<IReadOnlyList<SourceSeriesResult>> SearchViaFallbackAsync(string title, CancellationToken ct)
    {
        var slug = SearchSlug(title);
        if (slug.Length == 0) return [];
        var html = await _fetcher.FetchAsync(new HtmlFetchRequest($"{BaseUrl}/search/{slug}", MatureCookie), ct);
        return ToResults(MadaraParser.ParseArchive(await SourceHelp.ParseHtmlAsync(html, ct)));
    }

    internal static string SearchSlug(string title) => UrlText.Slugify(title, '-');

    private IReadOnlyList<SourceSeriesResult> ToResults(IReadOnlyList<MadaraParser.ArchiveItem> items)
    {
        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var seriesId = Uri.TryCreate(item.Href, UriKind.Absolute, out var uri) ? ResolveSeriesIdFromUrl(uri) : null;
            if (seriesId is null || !seen.Add(seriesId)) continue;
            results.Add(new SourceSeriesResult(seriesId, item.Title, $"{BaseUrl}/serie/{seriesId}/", item.CoverUrl));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetHtmlAsync($"{BaseUrl}/serie/{seriesId}/", ct), ct);
        var info = MadaraParser.ParseSeries(doc);
        return new SourceSeriesDetail(seriesId, info.Title ?? seriesId, $"{BaseUrl}/serie/{seriesId}/", info.CoverUrl, info.Description, MapStatus(info.Status));
    }

    internal static string? MapStatus(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "ongoing" => "Ongoing",
        "completed" or "ended" => "Completed",
        _ => null
    };

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetHtmlAsync($"{BaseUrl}/serie/{seriesId}/", ct), ct);
        return SourceChapterList.Normalize(MadaraParser.ParseChapters(doc).Select(i => ToChapter(seriesId, i)).OfType<SourceChapter>());
    }

    private SourceChapter? ToChapter(string seriesId, MadaraParser.ChapterItem item)
    {
        var chapterId = Uri.TryCreate(new Uri(BaseUrl), item.Href, out var hrefUri)
            ? SourceUrl.PathTail(hrefUri, BaseUrl, $"/serie/{seriesId}/", firstSegmentOnly: true) : null;
        if (chapterId is null) return null;

        var parsed = ChapterNumberParser.Parse(item.Name, item.VolumeRaw);
        var title = parsed.Number is null ? item.Name : null;
        parsed = parsed.OrSlugNumber(item.Href);

        return new SourceChapter(
            Name, seriesId, chapterId, item.Name, parsed.Number, parsed.Volume,
            title, Language: "en", ParseReleaseDate(item.DateText), Url: item.Href);
    }

    private static DateTime? ParseReleaseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        return DateTime.TryParseExact(text, "MMM d, yy", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var absolute)
            ? absolute
            : RelativeDate.Parse(text);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(chapter.SourceSeriesId);
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetHtmlAsync($"{BaseUrl}/serie/{seriesId}/{chapter.SourceChapterId}/", ct), ct);
        var urls = MadaraParser.ParsePages(doc)
            .Select(img => (Img: img, Url: MadaraParser.ImageUrl(img)))
            .Where(p => !string.IsNullOrWhiteSpace(p.Url) && !IsPromoImage(p.Img, p.Url!))
            .Select(p => p.Url!)
            .ToList();

        if (urls.Count == 0)
            throw new ChapterLockedException($"Toonily chapter {chapter.SourceChapterId} has no pages (locked or not yet public).");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    private static bool IsPromoImage(IElement img, string url) =>
        string.Equals(img.GetAttribute("id"), "image-999", StringComparison.Ordinal) ||
        url.Contains("/wp-content/", StringComparison.OrdinalIgnoreCase);

    private string NormalizeSeriesId(string id) =>
        !id.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? id.Trim('/')
        : Uri.TryCreate(id, UriKind.Absolute, out var uri) ? ResolveSeriesIdFromUrl(uri) ?? id : id;
}
