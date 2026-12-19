namespace Maki.Sources.TeamX;

public partial class TeamXSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("teamx");

    public string Name => "teamx";
    public string DisplayName => "Team-X";
    public string BaseUrl => Environment.GetEnvironmentVariable("MAKI_SOURCE_TEAMX_BASEURL")?.TrimEnd('/') ?? "https://olympustaff.com";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content => SourceContent.Manhwa | SourceContent.Manga;
    public IReadOnlyList<string> SupportedLanguages => ["ar"];
    public IReadOnlyList<string> CoverHosts => [];

    [GeneratedRegex(@"^\s*الفصل\s+(رقم\s+)?0*\d+(\.\d+)?\s*$")]
    private static partial Regex InvalidChapterTitle();

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/series/") is { } tail && !tail.Contains('/') ? tail : null;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetHtmlAsync($"{BaseUrl}/search?keyword={Uri.EscapeDataString(title)}", ct), ct);
        var results = new List<SourceSeriesResult>();
        foreach (var card in doc.QuerySelectorAll("div.tx-grid a.tx-card"))
        {
            var href = card.GetAttribute("href");
            var name = SourceHelp.Text(card.QuerySelector("h3.tx-card-title"));
            if (string.IsNullOrEmpty(href) || name is null) continue;
            var seriesId = Uri.TryCreate(href, UriKind.Absolute, out var uri) ? ResolveSeriesIdFromUrl(uri) : null;
            if (seriesId is null) continue;
            results.Add(new SourceSeriesResult(seriesId, name, href, FullCover(card.QuerySelector("div.tx-card-poster img")?.GetAttribute("src"))));
        }
        return results;
    }

    private static string? FullCover(string? thumbnail)
    {
        if (string.IsNullOrEmpty(thumbnail)) return thumbnail;
        var slash = thumbnail.LastIndexOf('/');
        var fileName = slash >= 0 ? thumbnail[(slash + 1)..] : thumbnail;
        return fileName.StartsWith("thumbnail_", StringComparison.Ordinal)
            ? thumbnail[..(slash + 1)] + fileName["thumbnail_".Length..]
            : thumbnail;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var url = SeriesUrl(sourceSeriesId);
        var doc = await FetchSeriesPageAsync(url, ct);
        var title = SourceHelp.Text(doc.QuerySelector("div.author-info-title h1")) ?? sourceSeriesId;
        var cover = doc.QuerySelector("div.text-right img")?.GetAttribute("src");
        var desc = SourceHelp.Text(doc.QuerySelector("div.review-content")) ?? SourceHelp.Text(doc.QuerySelector("div.review-content p"));
        return new SourceSeriesDetail(sourceSeriesId, title, url, cover, desc, Status(doc));
    }

    private static string? Status(IDocument doc)
    {
        foreach (var block in doc.QuerySelectorAll("div.full-list-info"))
        {
            var labels = block.QuerySelectorAll("small");
            if (labels.Length < 2 || !labels[0].TextContent.Contains("الحالة")) continue;
            return labels[1].TextContent.Trim() switch
            {
                "مستمرة" or "قادم قريبًا" => "Ongoing",
                "مكتمل" => "Completed",
                _ => null
            };
        }
        return null;
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var firstUrl = SeriesUrl(sourceSeriesId);
        var doc = await FetchSeriesPageAsync(firstUrl, ct);
        var chapters = new List<SourceChapter>(ParseChapterCards(sourceSeriesId, doc));

        var lastPage = doc.QuerySelectorAll("ul.pagination a.page-link")
            .Select(l => int.TryParse(l.TextContent.Trim(), out var p) ? p : 1)
            .DefaultIfEmpty(1)
            .Max();

        // Trust lastPage without early stop: an all-locked page yields 0 cards after filtering.
        for (var page = 2; page <= lastPage; page++)
            chapters.AddRange(ParseChapterCards(sourceSeriesId, await FetchSeriesPageAsync($"{firstUrl}?page={page}", ct)));

        return SourceChapterList.Normalize(chapters);
    }

    private List<SourceChapter> ParseChapterCards(string sourceSeriesId, IDocument doc)
    {
        var chapters = new List<SourceChapter>();
        foreach (var card in doc.QuerySelectorAll("div.chapter-card"))
        {
            if (card.QuerySelector("span.locked") is not null) continue;
            var href = card.QuerySelector("a.chapter-link")?.GetAttribute("href");
            var numberRaw = card.GetAttribute("data-number");
            if (string.IsNullOrEmpty(href) || string.IsNullOrEmpty(numberRaw)) continue;

            var parsed = ChapterNumberParser.Parse(numberRaw);
            DateTime? releaseDate = long.TryParse(card.GetAttribute("data-date"), out var unixSeconds)
                ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime : null;

            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, href[(href.LastIndexOf('/') + 1)..], numberRaw,
                parsed.Number, parsed.Volume,
                ChapterTitle(card.QuerySelector("div.chapter-title")?.TextContent, numberRaw),
                "ar", releaseDate, href));
        }
        return chapters;
    }

    private static string? ChapterTitle(string? raw, string numberRaw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var title = raw.Trim().TrimEnd('\u200F').Trim();
        return title.Length == 0 || title == numberRaw || InvalidChapterTitle().IsMatch(title) ? null : title;
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var url = $"{SeriesUrl(chapter.SourceSeriesId)}/{chapter.SourceChapterId}";
        var html = await _fetcher.GetHtmlAsync(url, ct);
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);
        var imageList = doc.QuerySelector("div.image_list")
            ?? throw new InvalidOperationException($"Team-X chapter page did not look like a chapter page: {url} ({BodyText.Snippet(html)})");

        var urls = imageList.QuerySelectorAll("img.manga-chapter-img, canvas[data-src]")
            .Select(el => el.LocalName == "canvas" ? el.GetAttribute("data-src") : el.GetAttribute("src"))
            .Where(src => !string.IsNullOrEmpty(src))
            .Select(src => src!)
            .ToList();

        if (urls.Count == 0) throw new ChapterLockedException($"Team-X chapter {url} has no images yet");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    private async Task<IDocument> FetchSeriesPageAsync(string url, CancellationToken ct)
    {
        var html = await _fetcher.GetHtmlAsync(url, ct);
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);
        if (doc.QuerySelector("div.author-info-title h1") is null)
            throw new InvalidOperationException($"Team-X series page did not look like a series page: {url} ({BodyText.Snippet(html)})");
        return doc;
    }

    private string SeriesUrl(string sourceSeriesId) => $"{BaseUrl}/series/{sourceSeriesId}";
}
