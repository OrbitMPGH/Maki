namespace Maki.Sources.MangaPill;

public class MangaPillSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-mangapill";

    public string Name => "mangapill";
    public string DisplayName => "MangaPill";
    public string BaseUrl => "https://mangapill.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;
    public IReadOnlyList<string> CoverHosts => ["cdn.readdetectiveconan.com"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) => SourceUrl.PathTail(url, BaseUrl, "/manga/");

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"search?q={Uri.EscapeDataString(title)}", ct);
        var results = new List<SourceSeriesResult>();
        foreach (var link in doc.QuerySelectorAll("a.mb-2[href^='/manga/']"))
        {
            var href = link.GetAttribute("href")!;
            var name = link.TextContent.Trim();
            if (string.IsNullOrEmpty(name)) continue;
            var cover = link.ParentElement?.ParentElement?.QuerySelector("figure img")?.GetAttribute("data-src");
            results.Add(new SourceSeriesResult(href["/manga/".Length..], name, $"{BaseUrl}{href}", cover));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}", ct);
        return new SourceSeriesDetail(
            sourceSeriesId,
            doc.QuerySelector("h1")?.TextContent.Trim() ?? sourceSeriesId,
            $"{BaseUrl}/manga/{sourceSeriesId}",
            null,
            doc.QuerySelector("p.text-sm, p.text-secondary")?.TextContent.Trim());
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}", ct);
        var chapters = new List<SourceChapter>();
        foreach (var link in doc.QuerySelectorAll("a[href^='/chapters/']"))
        {
            var href = link.GetAttribute("href")!;
            var label = (link.GetAttribute("title") ?? link.TextContent).Trim();
            var parsed = ChapterNumberParser.Parse(label);
            var title = parsed.Number is null && label.Length > 0 ? label : null;
            parsed = parsed.OrSlugNumber(href);
            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, href["/chapters/".Length..], label, parsed.Number, parsed.Volume,
                title, Language: "en", ReleaseDate: null, Url: $"{BaseUrl}{href}"));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"chapters/{chapter.SourceChapterId}", ct);
        var urls = doc.QuerySelectorAll("img.js-page")
            .Select(img => img.GetAttribute("data-src") ?? img.GetAttribute("src"))
            .Where(src => !string.IsNullOrEmpty(src))
            .Select(src => src!)
            .ToList();
        return urls.Count > 0
            ? SourceHelp.RefererPages(urls, BaseUrl)
            : throw new InvalidOperationException($"No page images found for MangaPill chapter {chapter.SourceChapterId}");
    }

    private async Task<IDocument> GetHtmlAsync(string path, CancellationToken ct) =>
        await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync(path, ct), ct);
}
