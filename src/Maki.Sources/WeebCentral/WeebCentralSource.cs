namespace Maki.Sources.WeebCentral;

public partial class WeebCentralSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("weebcentral");

    public string Name => "weebcentral";
    public string DisplayName => "Weeb Central";
    public string BaseUrl => "https://weebcentral.com";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> CoverHosts => ["temp.compsci88.com"];

    private async Task<IDocument> GetDocumentAsync(string path, CancellationToken ct) =>
        await SourceHelp.ParseHtmlAsync(await _fetcher.GetContentHtmlAsync($"{BaseUrl}/{path}", ct), ct);

    [GeneratedRegex(@"\s(\d+(?:\.\d+)?)\s*$")]
    private static partial Regex TrailingNumberRegex();

    internal static ParsedChapter ParseLabel(string label)
    {
        var parsed = ChapterNumberParser.Parse(label);
        if (parsed.Number is not null || parsed.Volume is not null) return parsed;
        var trailing = TrailingNumberRegex().Match(label);
        return trailing.Success
            ? new ParsedChapter(decimal.Parse(trailing.Groups[1].Value, CultureInfo.InvariantCulture), null, false)
            : parsed;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(
            $"search/data?limit=32&offset=0&text={Uri.EscapeDataString(title)}" +
            "&sort=Best%20Match&order=Ascending&official=Any&display_mode=Full%20Display", ct);

        var covers = new Dictionary<string, string>();
        foreach (var link in doc.QuerySelectorAll("a[href*='/series/']"))
        {
            var seriesId = AfterMarker(link.GetAttribute("href")!, "/series/");
            if (link.QuerySelector("img")?.GetAttribute("src") is { } cover) covers.TryAdd(seriesId, cover);
        }

        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();
        foreach (var link in doc.QuerySelectorAll("a.link[href*='/series/'], a.link-hover[href*='/series/']"))
        {
            var href = link.GetAttribute("href")!;
            var seriesId = AfterMarker(href, "/series/");
            var name = SourceHelp.Text(link);
            if (name is null || !seen.Add(seriesId)) continue;
            results.Add(new SourceSeriesResult(seriesId, name, href, covers.GetValueOrDefault(seriesId)));
        }
        return results;
    }

    private static string AfterMarker(string href, string marker) =>
        href[(href.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];

    public string? ResolveSeriesIdFromUrl(Uri url) => SourceUrl.PathTail(url, BaseUrl, "/series/");

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync($"series/{sourceSeriesId}", ct);
        return new SourceSeriesDetail(
            sourceSeriesId,
            doc.QuerySelector("h1")?.TextContent.Trim() ?? sourceSeriesId,
            $"{BaseUrl}/series/{sourceSeriesId}",
            null,
            doc.QuerySelector("li p.whitespace-pre-wrap, p.whitespace-pre-wrap")?.TextContent.Trim());
    }

    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync($"series/{sourceSeriesId}", ct);
        var links = doc.QuerySelectorAll("a[href]")
            .Select(a => a.GetAttribute("href"))
            .Where(href => href is not null && href.StartsWith("http", StringComparison.OrdinalIgnoreCase));
        return SourceExternalIds.FromUrls(links);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync($"series/{sourceSeriesId.Split('/')[0]}/full-chapter-list", ct);
        var chapters = new List<SourceChapter>();
        foreach (var link in doc.QuerySelectorAll("a[href*='/chapters/']"))
        {
            var href = link.GetAttribute("href")!;
            var chapterId = AfterMarker(href, "/chapters/");
            var label = link.QuerySelector("span.grow > span")?.TextContent.Trim() ?? link.TextContent.Trim();
            var parsed = ParseLabel(label);
            DateTime? releaseDate = link.QuerySelector("time")?.GetAttribute("datetime") is { } time
                && DateTime.TryParse(time, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dt)
                ? dt : null;

            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, chapterId, label, parsed.Number, parsed.Volume,
                parsed.Number is null ? label : null, Language: "en", releaseDate, href));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync($"chapters/{chapter.SourceChapterId}/images?is_prev=False&current_page=1&reading_style=long_strip", ct);
        var urls = doc.QuerySelectorAll("img")
            .Select(img => img.GetAttribute("src"))
            .Where(src => !string.IsNullOrEmpty(src) && src!.StartsWith("http", StringComparison.Ordinal))
            .Select(src => src!)
            .ToList();

        if (urls.Count == 0)
            throw new InvalidOperationException($"No page images found for WeebCentral chapter {chapter.SourceChapterId}");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }
}
