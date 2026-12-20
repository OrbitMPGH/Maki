namespace Maki.Sources.Asura;

public class AsuraSource(IHttpClientFactory httpClientFactory) : ISource {
    public const string HttpClientName = "source-asura";
    public string Name => "asura";
    public string DisplayName => "Asura Scans";
    public string BaseUrl => "https://asurascans.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content => SourceContent.Manhwa | SourceContent.Manhua;
    public IReadOnlyList<string> CoverHosts => ["asuracomic.net"];
    HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    public string? ResolveSeriesIdFromUrl(Uri url) => SourceUrl.PathTail(url, BaseUrl, "/comics/", firstSegmentOnly: true);
    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var root = await JsonRead.GetAsync(Client, $"api/series?search={Uri.EscapeDataString(title)}", ct);
        if (root.Arr("data") is not { } data) return [];
        List<SourceSeriesResult> results = [];
        foreach (var item in data.EnumerateArray()) {
            var slug = PublicSlug(item);
            if (Empty(slug)) continue;
            results.Add(
        new SourceSeriesResult(slug, item.Str("title") ?? "Unknown", $"{BaseUrl}/comics/{slug}", item.Str("cover", "thumbnail")));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await JsonRead.GetAsync(Client, $"api/series/{sourceSeriesId}", ct);
        var data = root.Obj("data") ?? root;
        return new SourceSeriesDetail(
            sourceSeriesId, data.Str("title") ?? sourceSeriesId, $"{BaseUrl}/comics/{sourceSeriesId}",
            data.Str("cover"), data.Str("description", "summary"), data.Str("status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var root = await JsonRead.GetAsync(Client, $"api/series/{sourceSeriesId}/chapters", ct);
        var rows = root.Arr("data") ?? (root.ValueKind == JsonValueKind.Array ? root : (JsonElement?)null)
            ?? throw new InvalidOperationException($"Asura Scans series/{sourceSeriesId}/chapters has no chapter array");
        List<SourceChapter> chapters = [];
        foreach (var row in rows.EnumerateArray()) {

            var rawNumber = row.Property("number");
            if (Empty(rawNumber)) continue;
            var parsed = ChapterNumberParser.Parse(rawNumber);
            if (parsed.Number is null) continue;
            var chapterTitle = row.Str("title");
            chapters.Add(
                new SourceChapter(
                Name, sourceSeriesId, $"{sourceSeriesId}|{rawNumber}", rawNumber, parsed.Number, parsed.Volume,
                Title: Blank(chapterTitle) ? null : chapterTitle, Language: "en", ReleaseDate: null,
                Url: $"{BaseUrl}/comics/{sourceSeriesId}/chapter/{rawNumber}"));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var sep = chapter.SourceChapterId.LastIndexOf('|');
        var seriesSlug = sep >= 0 ? chapter.SourceChapterId[..sep] : chapter.SourceChapterId;
        var number = sep >= 0 ? chapter.SourceChapterId[(sep + 1)..] : chapter.SourceChapterId;
        var root = await JsonRead.GetAsync(Client, $"api/series/{seriesSlug}/chapters/{number}", ct);
        if (root.Obj("data") is not { } data || !data.TryGetProperty("chapter", out var ch))
            throw new InvalidOperationException($"Asura Scans series/{seriesSlug}/chapters/{number} has no chapter payload");
        List<PageRequest> pages = [];
        if (ch.Arr("pages") is { } pageArray) {
            var headers = SourceHelp.Referer(BaseUrl);
            foreach (var page in pageArray.EnumerateArray()) {
                var url = page.ValueKind == JsonValueKind.String ? page.GetString() : page.Str("url");
                if (!Empty(url)) pages.Add(new PageRequest(url, headers));
            }
        }
        if (pages.Count == 0 && ch.Bool("is_premium") == true)
            throw new ChapterLockedException(
                $"Chapter {number} of {seriesSlug} is still in its early-access window",
                ch.DateOffset("early_access_until"));
        return new ChapterPages(pages);
    }

    static string PublicSlug(JsonElement item) =>
        item.Str("public_url") is { } url && url.StartsWith("/comics/", Ordinal)
            ? url["/comics/".Length..].Trim('/')
            : item.Str("slug") ?? "";
}
