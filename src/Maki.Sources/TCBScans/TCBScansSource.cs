namespace Maki.Sources.TCBScans;

public partial class TCBScansSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-tcbscans";

    [GeneratedRegex(@"/mangas/(\d+/[^""']+)")]
    private static partial Regex MangaUrl();

    [GeneratedRegex(@"/chapters/(\d+/[^""']+)")]
    private static partial Regex ChapterUrl();

    private readonly SourceCatalog _catalog = new(TimeSpan.FromMinutes(10));

    public string Name => "tcbscans";
    public string DisplayName => "TCB Scans";
    public string BaseUrl => DefaultBaseUrl(Environment.GetEnvironmentVariable("MAKI_SOURCE_TCBSCANS_BASEURL"));
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceKind Kind => SourceKind.Scanlator;

    public static string DefaultBaseUrl(string? overrideUrl) =>
        string.IsNullOrWhiteSpace(overrideUrl) ? "https://tcbonepiecechapters.com" : overrideUrl.TrimEnd('/');

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) => SourceUrl.PathTail(url, BaseUrl, "/mangas/");

    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        _catalog.SearchAsync(title, FetchCatalogAsync, ct);

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"mangas/{sourceSeriesId}", ct);
        return new SourceSeriesDetail(
            sourceSeriesId,
            doc.QuerySelector("div.order-1 h1, h1")?.TextContent.Trim() ?? sourceSeriesId,
            $"{BaseUrl}/mangas/{sourceSeriesId}",
            null,
            doc.QuerySelector("div.order-1 p")?.TextContent.Trim());
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"mangas/{sourceSeriesId}", ct);
        var chapters = new List<SourceChapter>();
        foreach (var link in doc.QuerySelectorAll("a[href*='/chapters/']"))
        {
            var match = ChapterUrl().Match(link.GetAttribute("href") ?? string.Empty);
            if (!match.Success) continue;

            var chapterId = match.Groups[1].Value;
            var label = link.TextContent.Trim();
            var parsed = ChapterNumberParser.Parse(label);
            var title = parsed.Number is null ? label : null;
            parsed = parsed.OrSlugNumber(chapterId);

            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, chapterId, label, parsed.Number, parsed.Volume,
                title, Language: "en", ReleaseDate: null, Url: $"{BaseUrl}/chapters/{chapterId}"));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"chapters/{chapter.SourceChapterId}", ct);
        var urls = doc.QuerySelectorAll("img.fixed-ratio-content")
            .Select(img => img.GetAttribute("src") ?? img.GetAttribute("data-src"))
            .Where(src => !string.IsNullOrEmpty(src) && src!.StartsWith("http", StringComparison.Ordinal))
            .Select(src => src!)
            .ToList();

        if (urls.Count == 0)
            throw new InvalidOperationException($"No page images found for TCB Scans chapter {chapter.SourceChapterId}");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    private async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct)
    {
        var doc = await GetHtmlAsync("projects", ct);
        var catalog = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();

        foreach (var link in doc.QuerySelectorAll("a[href*='/mangas/']"))
        {
            var match = MangaUrl().Match(link.GetAttribute("href") ?? string.Empty);
            if (!match.Success) continue;

            var seriesId = match.Groups[1].Value;
            var title = SourceHelp.Text(link);
            if (title is null || !seen.Add(seriesId)) continue;

            catalog.Add(new SourceSeriesResult(seriesId, title, $"{BaseUrl}/mangas/{seriesId}", link.QuerySelector("img")?.GetAttribute("src")));
        }

        if (catalog.Count == 0) throw new InvalidOperationException("TCB Scans's catalog page listed no series");
        return catalog;
    }

    private async Task<IDocument> GetHtmlAsync(string path, CancellationToken ct) =>
        await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync(path, ct), ct);
}
