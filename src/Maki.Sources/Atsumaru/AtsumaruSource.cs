namespace Maki.Sources.Atsumaru;

public class AtsumaruSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-atsumaru";
    const string CdnBaseUrl = "https://cdn.atsu.moe", SearchFields = "title,englishTitle,otherNames";

    public override string Name => "atsumaru";
    public override string DisplayName => "Atsumaru";
    public override string BaseUrl => "https://atsu.moe";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    public override string? ResolveSeriesIdFromUrl(Uri url) => PathTail(url, "/manga/", true) ?? PathTail(url, "/read/", true);

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var filter = Uri.EscapeDataString("medium:=Comic && hidden:!=true");
        var root = await GetJsonAsync($"search/manga?q={Uri.EscapeDataString(title)}&query_by={SearchFields}&query_by_weights=4,3,2&num_typos=2,2,1&prefix=true,true,true&include_fields=id,title,englishTitle,poster,posterMedium,synopsis,weebCentralId&filter_by={filter}&per_page=20", ct);
        return root.Items("hits").Select(hit => {
            var doc = hit.Obj("document") ?? hit;
            return doc.Property("id") is { Length: > 0 } id
                ? new SourceSeriesResult(id, doc.Property("title", "englishTitle") ?? "Unknown", $"{BaseUrl}/manga/{id}",
                    ImageUrl(doc.Property("posterMedium", "poster")), doc.Property("synopsis"),
                    SourceExternalIds.From((ExternalIdService.WeebCentral, doc.Property("weebCentralId"))))
                : null;
        }).OfType<SourceSeriesResult>().ToList();
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await GetJsonAsync($"manga/page?id={Uri.EscapeDataString(sourceSeriesId)}", ct);
        var page = root.Obj("mangaPage") ?? root;
        return new SourceSeriesDetail(sourceSeriesId, page.Property("title", "englishTitle") ?? sourceSeriesId,
            $"{BaseUrl}/manga/{sourceSeriesId}", ImageUrl(page.Obj("poster")?.Property("mediumImage", "image")),
            page.Property("synopsis"), page.Property("status"));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var rows = (await GetJsonAsync($"manga/info?mangaId={Uri.EscapeDataString(sourceSeriesId)}", ct)).Arr("chapters")
            ?? throw new InvalidOperationException($"Atsumaru manga/info for {sourceSeriesId} has a missing or non-array 'chapters'");
        List<(string Id, decimal Number, string Raw, string? Title, string ScanId, int? Pages)> listed = [];
        foreach (var row in rows.EnumerateArray()) {
            if (row.Property("id") is not { Length: > 0 } id || row.Prop("number") is not { ValueKind: JsonValueKind.Number } numEl) continue;
            var pages = row.Int("pageCount") is > 0 and var pc ? pc : (int?)null;
            listed.Add((id, numEl.GetDecimal(), numEl.GetRawText(), row.Property("title"), row.Property("scanId") ?? "", pages));
        }
        var coverage = listed.GroupBy(c => c.ScanId).ToDictionary(g => g.Key, g => g.Count(), Ord);
        return SourceChapterList.Normalize(listed,
            c => MakeChapter(sourceSeriesId, c.Id, c.Raw, c.Number, title: Blank(c.Title) ? null : c.Title,
                url: $"{BaseUrl}/read/{sourceSeriesId}/{c.Id}", pageCount: c.Pages),
            g => g.OrderByDescending(c => coverage.GetValueOrDefault(c.ScanId)).ThenBy(c => c.ScanId, Ord).First());
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var root = await GetJsonAsync($"read/chapter?mangaId={Uri.EscapeDataString(chapter.SourceSeriesId)}&chapterId={Uri.EscapeDataString(chapter.SourceChapterId)}", ct);
        var pageArray = root.Obj("readChapter")?.Arr("pages")
            ?? throw new InvalidOperationException($"No page list in the response for chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId}");
        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/", ["User-Agent"] = BrowserUserAgent.Value };
        return new ChapterPages(pageArray.EnumerateArray().OrderBy(p => p.Int("number") ?? int.MaxValue)
            .Select(p => ImageUrl(p.Property("image"))).OfType<string>().Select(u => new PageRequest(u, headers)).ToList());
    }

    public override async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await GetJsonAsync($"manga/page?id={Uri.EscapeDataString(sourceSeriesId)}", ct);
        var page = root.Obj("mangaPage") ?? root;
        return SourceExternalIds.From(
            (ExternalIdService.MangaBaka, page.Property("mangaBakaId")), (ExternalIdService.Mal, page.Property("malId")),
            (ExternalIdService.AniList, page.Property("anilistId")), (ExternalIdService.Kitsu, page.Property("kitsuId")),
            (ExternalIdService.MangaUpdates, page.Property("mangaUpdatesId")));
    }

    static string? ImageUrl(string? path) {
        if (Blank(path)) return null;
        if (path.StartsWith("http://", OrdinalIgnoreCase) || path.StartsWith("https://", OrdinalIgnoreCase)) return path;
        var rel = path.TrimStart('/');
        return $"{CdnBaseUrl}/{(rel.StartsWith("static/", OrdinalIgnoreCase) ? rel : $"static/{rel}")}";
    }
}
