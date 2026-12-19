namespace Maki.Sources.Asura;

public class AsuraSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-asura";

    public string Name => "asura";
    public string DisplayName => "Asura Scans";
    public string BaseUrl => "https://asurascans.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content => SourceContent.Manhwa | SourceContent.Manhua;
    public IReadOnlyList<string> CoverHosts => ["asuracomic.net"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/comics/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"api/series?search={Uri.EscapeDataString(title)}", ct);
        if (JsonRead.Arr(root, "data") is not { } data) return [];

        var results = new List<SourceSeriesResult>();
        foreach (var item in data.EnumerateArray())
        {
            var slug = PublicSlug(item);
            if (string.IsNullOrEmpty(slug)) continue;
            results.Add(new SourceSeriesResult(
                slug,
                JsonRead.Str(item, "title") ?? "Unknown",
                $"{BaseUrl}/comics/{slug}",
                JsonRead.Str(item, "cover", "thumbnail")));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"api/series/{sourceSeriesId}", ct);
        var data = JsonRead.Obj(root, "data") ?? root;

        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Str(data, "title") ?? sourceSeriesId,
            $"{BaseUrl}/comics/{sourceSeriesId}",
            JsonRead.Str(data, "cover"),
            JsonRead.Str(data, "description", "summary"),
            JsonRead.Str(data, "status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"api/series/{sourceSeriesId}/chapters", ct);
        var rows = JsonRead.Arr(root, "data") ?? (root.ValueKind == JsonValueKind.Array ? root : (JsonElement?)null)
            ?? throw new InvalidOperationException($"Asura Scans series/{sourceSeriesId}/chapters has no chapter array");

        var chapters = new List<SourceChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            // Keep premium chapters listed so GetPagesAsync can throw ChapterLockedException and retry on unlock.
            var rawNumber = JsonRead.Property(row, "number");
            if (string.IsNullOrEmpty(rawNumber)) continue;

            var parsed = ChapterNumberParser.Parse(rawNumber);
            if (parsed.Number is null) continue;

            var chapterTitle = JsonRead.Str(row, "title");
            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, $"{sourceSeriesId}|{rawNumber}", rawNumber, parsed.Number, parsed.Volume,
                Title: string.IsNullOrWhiteSpace(chapterTitle) ? null : chapterTitle,
                Language: "en", ReleaseDate: null, Url: $"{BaseUrl}/comics/{sourceSeriesId}/chapter/{rawNumber}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var sep = chapter.SourceChapterId.LastIndexOf('|');
        var seriesSlug = sep >= 0 ? chapter.SourceChapterId[..sep] : chapter.SourceChapterId;
        var number = sep >= 0 ? chapter.SourceChapterId[(sep + 1)..] : chapter.SourceChapterId;

        var root = await JsonRead.GetAsync(Client, $"api/series/{seriesSlug}/chapters/{number}", ct);
        if (JsonRead.Obj(root, "data") is not { } data || !data.TryGetProperty("chapter", out var ch))
            throw new InvalidOperationException($"Asura Scans series/{seriesSlug}/chapters/{number} has no chapter payload");

        var pages = new List<PageRequest>();
        if (JsonRead.Arr(ch, "pages") is { } pageArray)
        {
            var headers = SourceHelp.Referer(BaseUrl);
            foreach (var page in pageArray.EnumerateArray())
            {
                var url = page.ValueKind == JsonValueKind.String ? page.GetString() : JsonRead.Str(page, "url");
                if (!string.IsNullOrEmpty(url)) pages.Add(new PageRequest(url, headers));
            }
        }

        if (pages.Count == 0 && JsonRead.Bool(ch, "is_premium") == true)
            throw new ChapterLockedException(
                $"Chapter {number} of {seriesSlug} is still in its early-access window",
                JsonRead.DateOffset(ch, "early_access_until"));

        return new ChapterPages(pages);
    }

    private static string PublicSlug(JsonElement item) =>
        JsonRead.Str(item, "public_url") is { } url && url.StartsWith("/comics/", StringComparison.Ordinal)
            ? url["/comics/".Length..].Trim('/')
            : JsonRead.Str(item, "slug") ?? string.Empty;
}
