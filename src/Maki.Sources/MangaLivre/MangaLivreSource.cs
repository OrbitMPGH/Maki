namespace Maki.Sources.MangaLivre;

public partial class MangaLivreSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-mangalivre";

    public string Name => "mangalivre";
    public string DisplayName => "Manga Livre";
    public string BaseUrl => "https://mangalivre.to";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["pt-BR"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    [GeneratedRegex(@"capitulo-(\d+)(?:_(\d+))?", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterSlugRegex();

    [GeneratedRegex(@"^(\d{1,2})\s+de\s+(\p{L}+)\s+de\s+(\d{4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PortugueseDateRegex();

    private static readonly Dictionary<string, int> PortugueseMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["janeiro"] = 1, ["fevereiro"] = 2, ["março"] = 3, ["abril"] = 4,
        ["maio"] = 5, ["junho"] = 6, ["julho"] = 7, ["agosto"] = 8,
        ["setembro"] = 9, ["outubro"] = 10, ["novembro"] = 11, ["dezembro"] = 12
    };

    public string? ResolveSeriesIdFromUrl(Uri url) => SourceUrl.PathTail(url, BaseUrl, "/manga/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        using var response = await Client.PostAsync(
            "wp-admin/admin-ajax.php",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["action"] = "wp-manga-search-manga", ["title"] = title }),
            ct);
        response.EnsureSuccessStatusCode();

        if (JsonRead.Arr(JsonRead.Parse(await response.Content.ReadAsStringAsync(ct)), "data") is not { } data) return [];

        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in data.EnumerateArray())
        {
            var url = JsonRead.Str(entry, "url");
            var entryTitle = JsonRead.Str(entry, "title");
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(entryTitle) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
            if (SourceUrl.PathTail(uri, BaseUrl, "/manga/", firstSegmentOnly: true) is not { } seriesId || !seen.Add(seriesId)) continue;
            results.Add(new SourceSeriesResult(seriesId, entryTitle, url));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}/", ct);
        var title = doc.QuerySelector("div.post-title h1")?.TextContent.Trim() ?? sourceSeriesId;
        var cover = doc.QuerySelector("div.summary_image img")?.GetAttribute("src")?.Trim();
        // First <p> is the synopsis; later paragraphs are site SEO filler.
        var description = doc.QuerySelector("div.summary__content p")?.TextContent.Trim();
        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/manga/{sourceSeriesId}/", cover, description, StatusOf(doc));
    }

    private static string? StatusOf(IDocument doc)
    {
        foreach (var item in doc.QuerySelectorAll("div.post-content_item"))
        {
            if (!string.Equals(item.QuerySelector(".summary-heading h5")?.TextContent.Trim(), "Status", StringComparison.OrdinalIgnoreCase)) continue;
            var value = item.QuerySelector(".summary-content")?.TextContent.Trim();
            return value switch
            {
                not null when value.Contains("Andamento", StringComparison.OrdinalIgnoreCase) => "Ongoing",
                not null when value.Contains("Conclu", StringComparison.OrdinalIgnoreCase) || value.Contains("Complet", StringComparison.OrdinalIgnoreCase) => "Completed",
                _ => value
            };
        }
        return null;
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}/", ct);
        var chapters = new List<SourceChapter>();
        foreach (var box in doc.QuerySelectorAll("div.chapter-box"))
        {
            var link = box.QuerySelector("a");
            var href = link?.GetAttribute("href");
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var uri)) continue;
            if (SourceUrl.PathTail(uri, BaseUrl, $"/manga/{sourceSeriesId}/", firstSegmentOnly: true) is not { } slug) continue;

            var m = ChapterSlugRegex().Match(slug);
            decimal? number = m.Success
                ? decimal.Parse(m.Groups[2].Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : m.Groups[1].Value, CultureInfo.InvariantCulture)
                : null;

            var label = link!.TextContent.Trim();
            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, slug, label, number, Volume: null,
                Title: number is null && label.Length > 0 ? label : null,
                Language: "pt-BR", ParsePortugueseDate(box.QuerySelector(".chapter-date")?.TextContent.Trim()), Url: href));
        }
        return SourceChapterList.Normalize(chapters);
    }

    private static DateTime? ParsePortugueseDate(string? text)
    {
        if (text is null) return null;
        var m = PortugueseDateRegex().Match(text);
        if (!m.Success || !PortugueseMonths.TryGetValue(m.Groups[2].Value, out var month)) return null;
        try { return new DateTime(int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), month, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), 0, 0, 0, DateTimeKind.Utc); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await GetHtmlAsync($"manga/{chapter.SourceSeriesId}/{chapter.SourceChapterId}/", ct);
        var pages = doc.QuerySelectorAll("img.wp-manga-chapter-img")
            .Select(img => img.GetAttribute("src")?.Trim())
            .Where(src => !string.IsNullOrEmpty(src))
            .Select(src => new PageRequest(src!))
            .ToList();
        return pages.Count > 0
            ? new ChapterPages(pages)
            : throw new InvalidOperationException($"No page images found for Manga Livre chapter {chapter.SourceChapterId}");
    }

    private async Task<IDocument> GetHtmlAsync(string path, CancellationToken ct) =>
        await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync(path, ct), ct);
}
