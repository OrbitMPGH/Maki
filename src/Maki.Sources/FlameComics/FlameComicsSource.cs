namespace Maki.Sources.FlameComics;

public class FlameComicsSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("flamecomics");

    private const string CdnUrl = "https://cdn.flamecomics.xyz";
    private readonly SourceCatalog _catalog = new(TimeSpan.FromMinutes(30));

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

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var props = await GetPagePropsAsync($"series/{sourceSeriesId}", ct);
        var series = JsonRead.Obj(props, "series") ?? default;

        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Property(series, "title") ?? sourceSeriesId,
            $"{BaseUrl}/series/{sourceSeriesId}",
            CoverUrl(sourceSeriesId, series),
            BodyText.Plain(JsonRead.Property(series, "description")),
            JsonRead.Property(series, "status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var props = await GetPagePropsAsync($"series/{sourceSeriesId}", ct);
        if (JsonRead.Arr(props, "chapters") is not { } rows)
            throw new InvalidOperationException($"Flame Comics series/{sourceSeriesId} has a missing or non-array 'chapters'");

        var chapters = new List<SourceChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            var token = JsonRead.Property(row, "token");
            var numberRaw = JsonRead.Property(row, "chapter");
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(numberRaw)) continue;

            var chapterTitle = JsonRead.Property(row, "title");
            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, token, numberRaw, ChapterNumberParser.Parse(numberRaw).Number, Volume: null,
                Title: string.IsNullOrWhiteSpace(chapterTitle) ? null : chapterTitle,
                Language: "en", UnixTime(row, "release_date"), Url: $"{BaseUrl}/series/{sourceSeriesId}/{token}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var props = await GetPagePropsAsync($"series/{chapter.SourceSeriesId}/{chapter.SourceChapterId}", ct);
        if (JsonRead.Obj(props, "chapter") is not { } data || JsonRead.Obj(data, "images") is not { } images)
            throw new InvalidOperationException(
                $"No image list in the page data for series/{chapter.SourceSeriesId}/{chapter.SourceChapterId}");

        var seriesId = JsonRead.Property(data, "series_id") ?? chapter.SourceSeriesId;
        var stamp = JsonRead.Property(data, "edit_time");
        var query = string.IsNullOrEmpty(stamp) ? string.Empty : $"?{stamp}";

        return new ChapterPages(images.EnumerateObject()
            .Select(p => (
                Index: int.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : int.MaxValue,
                Name: JsonRead.Property(p.Value, "name")))
            .Where(p => !string.IsNullOrEmpty(p.Name))
            .OrderBy(p => p.Index)
            .Select(p => new PageRequest($"{CdnUrl}/uploads/images/series/{seriesId}/{chapter.SourceChapterId}/{Uri.EscapeDataString(p.Name!)}{query}"))
            .ToList());
    }

    private async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct)
    {
        var props = await GetPagePropsAsync("browse", ct);
        if (JsonRead.Arr(props, "series") is not { } rows)
            throw new InvalidOperationException("Flame Comics browse page data has no series array");

        var catalog = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();
        foreach (var row in rows.EnumerateArray())
        {
            // Requiring series_id filters out prose novels (which key on novel_id instead).
            var id = JsonRead.Property(row, "series_id");
            var title = JsonRead.Property(row, "title");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title) || !seen.Add(id)) continue;

            catalog.Add(new SourceSeriesResult(
                id, title, $"{BaseUrl}/series/{id}", CoverUrl(id, row), BodyText.Plain(JsonRead.Property(row, "description"))));
        }

        return catalog;
    }

    private async Task<JsonElement> GetPagePropsAsync(string path, CancellationToken ct)
    {
        var doc = await SourceHelp.ParseHtmlAsync(await _fetcher.GetContentHtmlAsync($"{BaseUrl}/{path}", ct), ct);
        var payload = doc.QuerySelector("script#__NEXT_DATA__")?.TextContent;
        if (string.IsNullOrWhiteSpace(payload))
            throw new InvalidOperationException($"Flame Comics returned no __NEXT_DATA__ for /{path}");

        var root = JsonRead.Parse(payload);
        return JsonRead.Obj(root, "props") is { } props && props.TryGetProperty("pageProps", out var pageProps)
            ? pageProps
            : throw new InvalidOperationException($"Flame Comics __NEXT_DATA__ for /{path} has no props.pageProps");
    }

    private static string? CoverUrl(string seriesId, JsonElement series)
    {
        var cover = JsonRead.Property(series, "cover");
        if (string.IsNullOrEmpty(cover)) return null;
        var stamp = JsonRead.Property(series, "last_edit");
        return $"{CdnUrl}/uploads/images/series/{seriesId}/{Uri.EscapeDataString(cover)}{(string.IsNullOrEmpty(stamp) ? string.Empty : $"?{stamp}")}";
    }

    private static DateTime? UnixTime(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(v.GetInt64()).UtcDateTime
            : null;
}
