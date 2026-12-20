namespace Maki.Sources.MangaLivre;

public partial class MangaLivreSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-mangalivre";
    public override string Name => "mangalivre";
    public override string DisplayName => "Manga Livre";
    public override string BaseUrl => "https://mangalivre.to";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["pt-BR"];

    [GeneratedRegex(@"capitulo-(\d+)(?:_(\d+))?", IgnoreCase)]
    private static partial Regex ChapterSlugRegex();
    [GeneratedRegex(@"^(\d{1,2})\s+de\s+(\p{L}+)\s+de\s+(\d{4})$", IgnoreCase)]
    private static partial Regex PortugueseDateRegex();

    static readonly Dictionary<string, int> PortugueseMonths = new(OrdIgnoreCase) {
        ["janeiro"] = 1, ["fevereiro"] = 2, ["março"] = 3, ["abril"] = 4, ["maio"] = 5, ["junho"] = 6,
        ["julho"] = 7, ["agosto"] = 8, ["setembro"] = 9, ["outubro"] = 10, ["novembro"] = 11, ["dezembro"] = 12
    };

    public override string? ResolveSeriesIdFromUrl(Uri url) => PathTail(url, "/manga/", firstSegmentOnly: true);

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        using var response = await Client.PostAsync(
            "wp-admin/admin-ajax.php",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["action"] = "wp-manga-search-manga", ["title"] = title }), ct);
        response.EnsureSuccessStatusCode();
        List<SourceSeriesResult> results = [];
        var seen = new HashSet<string>(Ord);
        foreach (var entry in JsonRead.Parse(await response.Content.ReadAsStringAsync(ct)).Items("data")) {
            var url = entry.Str("url");
            var entryTitle = entry.Str("title");
            if (Empty(url) || Empty(entryTitle) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) continue;
            if (PathTail(uri, "/manga/", firstSegmentOnly: true) is not { } id || !seen.Add(id)) continue;
            results.Add(new SourceSeriesResult(id, entryTitle, url));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}/", ct);
        return new SourceSeriesDetail(
            sourceSeriesId, doc.TextOf("div.post-title h1") ?? sourceSeriesId, $"{BaseUrl}/manga/{sourceSeriesId}/",
            doc.AttrOf("div.summary_image img", "src"), doc.TextOf("div.summary__content p"), StatusOf(doc));
    }

    static string? StatusOf(IDocument doc) {
        foreach (var item in doc.QuerySelectorAll("div.post-content_item")) {
            if (!string.Equals(item.TextOf(".summary-heading h5"), "Status", OrdinalIgnoreCase)) continue;
            var value = item.TextOf(".summary-content");
            return value switch {
                not null when value.Contains("Andamento", OrdinalIgnoreCase) => "Ongoing",
                not null when value.Contains("Conclu", OrdinalIgnoreCase) || value.Contains("Complet", OrdinalIgnoreCase) => "Completed",
                _ => value
            };
        }
        return null;
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"manga/{sourceSeriesId}/", ct);
        List<SourceChapter> chapters = [];
        foreach (var box in doc.QuerySelectorAll("div.chapter-box")) {
            var link = box.QuerySelector("a");
            var href = link.Href();
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var uri)) continue;
            if (PathTail(uri, $"/manga/{sourceSeriesId}/", firstSegmentOnly: true) is not { } slug) continue;
            var m = ChapterSlugRegex().Match(slug);
            decimal? number = m.Success
                ? decimal.Parse(m.Groups[2].Success ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : m.Groups[1].Value, Inv)
                : null;
            var label = link!.TextContent.Trim();
            chapters.Add(MakeChapter(
                sourceSeriesId, slug, label, number, title: number is null && label.Length > 0 ? label : null,
                releaseDate: ParsePortugueseDate(box.TextOf(".chapter-date")), url: href));
        }
        return Normalize(chapters);
    }

    static DateTime? ParsePortugueseDate(string? text) {
        if (text is null) return null;
        var m = PortugueseDateRegex().Match(text);
        if (!m.Success || !PortugueseMonths.TryGetValue(m.Groups[2].Value, out var month)) return null;
        try {
            return new DateTime(int.Parse(m.Groups[3].Value, Inv), month,
                int.Parse(m.Groups[1].Value, Inv), 0, 0, 0, DateTimeKind.Utc);
        } catch (ArgumentOutOfRangeException) { return null; }
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var doc = await GetHtmlAsync($"manga/{chapter.SourceSeriesId}/{chapter.SourceChapterId}/", ct);
        var urls = doc.QuerySelectorAll("img.wp-manga-chapter-img").Select(img => img.Src()).OfType<string>();
        return PagesOrThrow(urls, chapter.SourceChapterId, referer: false);
    }
}
