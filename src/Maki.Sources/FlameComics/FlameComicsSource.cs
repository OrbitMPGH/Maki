namespace Maki.Sources.FlameComics;

public class FlameComicsSource(IHtmlFetcher htmlFetcher) : ISource {
    readonly IHtmlFetcher _fetcher = htmlFetcher.For("flamecomics");
    const string CdnUrl = "https://cdn.flamecomics.xyz";
    readonly SourceCatalog _catalog = new(Mins(30));
    public string Name => "flamecomics";
    public string DisplayName => "Flame Comics";
    public string BaseUrl => "https://flamecomics.xyz";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content => SourceContent.Manhwa | SourceContent.Manhua | SourceContent.Manga;
    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true) is { } id && id.All(char.IsAsciiDigit) ? id : null;
    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        _catalog.SearchAsync(title, FetchCatalogAsync, ct);
    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"series/{sourceSeriesId}", ct);
        var series = props.Obj("series") ?? default;
        return new SourceSeriesDetail(
            sourceSeriesId, series.Property("title") ?? sourceSeriesId, $"{BaseUrl}/series/{sourceSeriesId}",
            CoverUrl(sourceSeriesId, series), BodyText.Plain(series.Property("description")),
            series.Property("status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"series/{sourceSeriesId}", ct);
        if (props.Arr("chapters") is not { } rows)
            throw new InvalidOperationException($"Flame Comics series/{sourceSeriesId} has a missing or non-array 'chapters'");
        List<SourceChapter> chapters = [];
        foreach (var row in rows.EnumerateArray()) {
            var token = row.Property("token");
            var numberRaw = row.Property("chapter");
            if (Empty(token) || Empty(numberRaw)) continue;
            var chapterTitle = row.Property("title");
            chapters.Add(
                new SourceChapter(
                Name, sourceSeriesId, token, numberRaw, ChapterNumberParser.Parse(numberRaw).Number, Volume: null,
                Title: Blank(chapterTitle) ? null : chapterTitle, Language: "en",
                UnixTime(row, "release_date"), Url: $"{BaseUrl}/series/{sourceSeriesId}/{token}"));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var props = await GetPagePropsAsync($"series/{chapter.SourceSeriesId}/{chapter.SourceChapterId}", ct);
        if (props.Obj("chapter") is not { } data || data.Obj("images") is not { } images)
            throw new InvalidOperationException($"No image list in the page data for series/{chapter.SourceSeriesId}/{chapter.SourceChapterId}");
        var seriesId = data.Property("series_id") ?? chapter.SourceSeriesId;
        var stamp = data.Property("edit_time");
        var query = Empty(stamp) ? "" : $"?{stamp}";
        return new ChapterPages(
        images.EnumerateObject().Select(p => (Index: int.TryParse(p.Name, Integer, Inv, out var i) ? i : int.MaxValue, Name: p.Value.Property("name"))).Where(p => !Empty(p.Name)).OrderBy(p => p.Index).Select(p => new PageRequest($"{CdnUrl}/uploads/images/series/{seriesId}/{chapter.SourceChapterId}/{Uri.EscapeDataString(p.Name!)}{query}")).ToList());
    }

    async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct) {
        var props = await GetPagePropsAsync("browse", ct);
        if (props.Arr("series") is not { } rows)
            throw new InvalidOperationException("Flame Comics browse page data has no series array");
        List<SourceSeriesResult> catalog = [];
        HashSet<string> seen = [];
        foreach (var row in rows.EnumerateArray()) {

            var id = row.Property("series_id");
            var title = row.Property("title");
            if (Empty(id) || Empty(title) || !seen.Add(id)) continue;
            catalog.Add(new SourceSeriesResult(id, title, $"{BaseUrl}/series/{id}", CoverUrl(id, row), BodyText.Plain(row.Property("description"))));
        }
        return catalog;
    }

    async Task<JsonElement> GetPagePropsAsync(string path, CancellationToken ct) {
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetContentHtmlAsync($"{BaseUrl}/{path}", ct), ct);
        var payload = doc.QuerySelector("script#__NEXT_DATA__")?.TextContent;
        if (Blank(payload))
            throw new InvalidOperationException($"Flame Comics returned no __NEXT_DATA__ for /{path}");
        var root = JsonRead.Parse(payload);
        return root.Obj("props") is { } props && props.TryGetProperty("pageProps", out var pageProps)
            ? pageProps
            : throw new InvalidOperationException($"Flame Comics __NEXT_DATA__ for /{path} has no props.pageProps");
    }

    static string? CoverUrl(string seriesId, JsonElement series) {
        var cover = series.Property("cover");
        if (Empty(cover)) return null;
        var stamp = series.Property("last_edit");
        return $"{CdnUrl}/uploads/images/series/{seriesId}/{Uri.EscapeDataString(cover)}{(string.IsNullOrEmpty(stamp) ? string.Empty : $"?{stamp}")}";
    }

    static DateTime? UnixTime(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(v.GetInt64()).UtcDateTime
            : null;
}
