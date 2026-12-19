namespace Maki.Sources.Atsumaru;

public class AtsumaruSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-atsumaru";

    private const string CdnBaseUrl = "https://cdn.atsu.moe";
    // Positional Typesense parameters: query_by, query_by_weights, num_typos, prefix must match in length.
    private const string SearchFields = "title,englishTitle,otherNames";

    public string Name => "atsumaru";
    public string DisplayName => "Atsumaru";
    public string BaseUrl => "https://atsu.moe";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/manga/", firstSegmentOnly: true)
        ?? SourceUrl.PathTail(url, BaseUrl, "/read/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var filter = Uri.EscapeDataString("medium:=Comic && hidden:!=true");
        var root = await JsonRead.GetAsync(
            Client,
            $"search/manga?q={Uri.EscapeDataString(title)}" +
            $"&query_by={SearchFields}&query_by_weights=4,3,2&num_typos=2,2,1&prefix=true,true,true" +
            "&include_fields=id,title,englishTitle,poster,posterMedium,synopsis,weebCentralId" +
            $"&filter_by={filter}&per_page=20",
            ct);

        if (JsonRead.Arr(root, "hits") is not { } hits) return [];

        var results = new List<SourceSeriesResult>();
        foreach (var hit in hits.EnumerateArray())
        {
            var doc = JsonRead.Obj(hit, "document") ?? hit;
            var id = JsonRead.Property(doc, "id");
            if (string.IsNullOrEmpty(id)) continue;

            results.Add(new SourceSeriesResult(
                id,
                JsonRead.Property(doc, "title", "englishTitle") ?? "Unknown",
                SeriesUrl(id),
                ImageUrl(JsonRead.Property(doc, "posterMedium", "poster")),
                JsonRead.Property(doc, "synopsis"),
                SourceExternalIds.From((ExternalIdService.WeebCentral, JsonRead.Property(doc, "weebCentralId")))));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manga/page?id={Uri.EscapeDataString(sourceSeriesId)}", ct);
        var page = JsonRead.Obj(root, "mangaPage") ?? root;
        var cover = JsonRead.Obj(page, "poster") is { } poster
            ? ImageUrl(JsonRead.Property(poster, "mediumImage", "image"))
            : null;

        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Property(page, "title", "englishTitle") ?? sourceSeriesId,
            SeriesUrl(sourceSeriesId),
            cover,
            JsonRead.Property(page, "synopsis"),
            JsonRead.Property(page, "status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manga/info?mangaId={Uri.EscapeDataString(sourceSeriesId)}", ct);
        if (JsonRead.Arr(root, "chapters") is not { } rows)
            throw new InvalidOperationException($"Atsumaru manga/info for {sourceSeriesId} has a missing or non-array 'chapters'");

        var listed = new List<ListedChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = JsonRead.Property(row, "id");
            if (string.IsNullOrEmpty(id) || !row.TryGetProperty("number", out var numEl) || numEl.ValueKind != JsonValueKind.Number)
                continue;

            var pageCount = row.TryGetProperty("pageCount", out var pEl) && pEl.ValueKind == JsonValueKind.Number
                && pEl.TryGetInt32(out var pages) && pages > 0 ? pages : (int?)null;

            listed.Add(new ListedChapter(
                id, numEl.GetDecimal(), numEl.GetRawText(),
                JsonRead.Property(row, "title"), JsonRead.Property(row, "scanId") ?? string.Empty, pageCount));
        }

        // Prefer the scanlation group covering the most chapters so the series stays consistent.
        var coverage = listed.GroupBy(c => c.ScanId).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return SourceChapterList.Normalize(
            listed,
            c => new SourceChapter(
                Name, sourceSeriesId, c.Id, c.NumberRaw, c.Number, Volume: null,
                Title: string.IsNullOrWhiteSpace(c.Title) ? null : c.Title,
                Language: "en", ReleaseDate: null, Url: $"{BaseUrl}/read/{sourceSeriesId}/{c.Id}", PageCount: c.PageCount),
            group => group.OrderByDescending(c => coverage.GetValueOrDefault(c.ScanId)).ThenBy(c => c.ScanId, StringComparer.Ordinal).First());
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(
            Client,
            $"read/chapter?mangaId={Uri.EscapeDataString(chapter.SourceSeriesId)}&chapterId={Uri.EscapeDataString(chapter.SourceChapterId)}",
            ct);

        if (JsonRead.Obj(root, "readChapter") is not { } read || JsonRead.Arr(read, "pages") is not { } pageArray)
            throw new InvalidOperationException(
                $"No page list in the response for chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId}");

        // CDN 403s the default Maki/ User-Agent, so pages carry the browser UA.
        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/", ["User-Agent"] = BrowserUserAgent.Value };
        var pages = pageArray.EnumerateArray()
            .OrderBy(p => JsonRead.Int(p, "number") ?? int.MaxValue)
            .Select(p => ImageUrl(JsonRead.Property(p, "image")))
            .Where(url => url is not null)
            .Select(url => new PageRequest(url!, headers))
            .ToList();

        return new ChapterPages(pages);
    }

    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manga/page?id={Uri.EscapeDataString(sourceSeriesId)}", ct);
        var page = JsonRead.Obj(root, "mangaPage") ?? root;

        return SourceExternalIds.From(
            (ExternalIdService.MangaBaka, JsonRead.Property(page, "mangaBakaId")),
            (ExternalIdService.Mal, JsonRead.Property(page, "malId")),
            (ExternalIdService.AniList, JsonRead.Property(page, "anilistId")),
            (ExternalIdService.Kitsu, JsonRead.Property(page, "kitsuId")),
            (ExternalIdService.MangaUpdates, JsonRead.Property(page, "mangaUpdatesId")));
    }

    private string SeriesUrl(string sourceSeriesId) => $"{BaseUrl}/manga/{sourceSeriesId}";

    private static string? ImageUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return path;

        var relative = path.TrimStart('/');
        if (!relative.StartsWith("static/", StringComparison.OrdinalIgnoreCase)) relative = $"static/{relative}";
        return $"{CdnBaseUrl}/{relative}";
    }

    private record ListedChapter(string Id, decimal Number, string NumberRaw, string? Title, string ScanId, int? PageCount);
}
