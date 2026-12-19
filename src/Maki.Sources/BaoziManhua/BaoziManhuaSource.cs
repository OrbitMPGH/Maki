namespace Maki.Sources.BaoziManhua;

public partial class BaoziManhuaSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-baozimanhua";

    private readonly SourceCatalog _catalog = new(TimeSpan.FromMinutes(30));

    public string Name => "baozimanhua";
    public string DisplayName => "Baozi Manhua";
    public string BaseUrl => "https://cn.baozimh.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manhua;
    public IReadOnlyList<string> SupportedLanguages => ["zh-Hans"];
    public IReadOnlyList<string> CoverHosts => ["baozimh.com", "bzcdn.net"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    [GeneratedRegex(@"section_slot=(\d+).*chapter_slot=(\d+)")]
    private static partial Regex SlotRegex();

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/comic/", firstSegmentOnly: true);

    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        _catalog.SearchAsync(title, FetchCatalogAsync, ct);

    private async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct)
    {
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync("classify", ct), ct);
        var catalog = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var baseUri = new Uri(BaseUrl);

        foreach (var link in doc.QuerySelectorAll("div.comics-card a.comics-card__poster"))
        {
            var seriesId = Uri.TryCreate(baseUri, link.GetAttribute("href"), out var uri)
                ? SourceUrl.PathTail(uri, BaseUrl, "/comic/", firstSegmentOnly: true)
                : null;
            var title = link.GetAttribute("title");
            if (seriesId is null || string.IsNullOrEmpty(title) || !seen.Add(seriesId)) continue;

            catalog.Add(new SourceSeriesResult(
                seriesId, title, $"{BaseUrl}/comic/{seriesId}", link.QuerySelector("amp-img")?.GetAttribute("src")));
        }

        if (catalog.Count == 0) throw new InvalidOperationException("Baozi Manhua's catalog page listed no series");
        return catalog;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var (doc, canonicalId) = await GetSeriesDocAsync(sourceSeriesId, ct);
        var status = SourceHelp.Meta(doc, "og:novel:status") switch
        {
            "连载中" => "Ongoing",
            "已完结" => "Completed",
            var s => s
        };

        return new SourceSeriesDetail(
            canonicalId,
            doc.QuerySelector("h1.comics-detail__title")?.TextContent.Trim() ?? canonicalId,
            $"{BaseUrl}/comic/{canonicalId}",
            SourceHelp.Meta(doc, "og:image"),
            doc.QuerySelector("p.comics-detail__desc")?.TextContent.Trim(),
            status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var (doc, canonicalId) = await GetSeriesDocAsync(sourceSeriesId, ct);
        var chapters = new List<SourceChapter>();

        foreach (var link in doc.QuerySelectorAll("a.comics-chapters__item"))
        {
            if (link.GetAttribute("href") is not { } href || SlotRegex().Match(href) is not { Success: true } match)
                continue;

            var (section, slot) = (match.Groups[1].Value, match.Groups[2].Value);
            var label = link.TextContent.Trim();
            // chapter_slot is zero-based, so parse the displayed chapter number from the label.
            var number = CjkChapterNumber.Chapter(label);

            chapters.Add(new SourceChapter(
                Name, canonicalId, $"{section}_{slot}", label, number, Volume: null,
                Title: number is null ? label : null, Language: "zh-Hans", ReleaseDate: null,
                Url: $"{BaseUrl}/user/page_direct?comic_id={canonicalId}&section_slot={section}&chapter_slot={slot}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var parts = chapter.SourceChapterId.Split('_', 2);
        if (parts.Length != 2)
            throw new InvalidOperationException($"Unrecognised Baozi chapter id '{chapter.SourceChapterId}'");

        var html = await Client.GetStringAsync(
            $"user/page_direct?comic_id={chapter.SourceSeriesId}&section_slot={parts[0]}&chapter_slot={parts[1]}", ct);
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);

        return new ChapterPages(doc.QuerySelectorAll("amp-img[id^='chapter-img-']")
            .Select(img => img.GetAttribute("src"))
            .Where(src => !string.IsNullOrEmpty(src))
            .Select(src => new PageRequest(src!))
            .ToList());
    }

    private async Task<(IDocument Doc, string CanonicalId)> GetSeriesDocAsync(string sourceSeriesId, CancellationToken ct)
    {
        // Non-canonical ids 302 to the suffixed canonical id; read it back off the final URL.
        using var response = await Client.GetAsync($"comic/{sourceSeriesId}", ct);
        response.EnsureSuccessStatusCode();
        var doc = await SourceHelp.ParseHtmlAsync(await response.Content.ReadAsStringAsync(ct), ct);
        var canonicalId = response.RequestMessage?.RequestUri is { } finalUrl
            ? SourceUrl.PathTail(finalUrl, BaseUrl, "/comic/", firstSegmentOnly: true) ?? sourceSeriesId
            : sourceSeriesId;
        return (doc, canonicalId);
    }
}
