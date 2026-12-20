namespace Maki.Sources.Shinigami;

public class ShinigamiSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-shinigami";
    const int MaxListPages = 100;

    public override string Name => "shinigami";
    public override string DisplayName => "Shinigami";
    public override string BaseUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_SHINIGAMI_BASEURL")?.TrimEnd('/') ?? "https://11.shinigami.asia";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["id"];
    public override IReadOnlyList<string> CoverHosts => ["shngm.id"];

    public override string? ResolveSeriesIdFromUrl(Uri url) {
        var host = url.Host;
        if (!EqI(host, "shinigami.asia") && !host.EndsWith(".shinigami.asia", OrdinalIgnoreCase)
            && !EqI(StripWww(host), StripWww(new Uri(BaseUrl).Host)))
            return null;
        const string marker = "/series/";
        var idx = url.AbsolutePath.IndexOf(marker, OrdinalIgnoreCase);
        if (idx < 0) return null;
        var tail = url.AbsolutePath[(idx + marker.Length)..].Trim('/').Split('/')[0];
        return Guid.TryParse(tail, out _) ? tail : null;
    }

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var root = await GetApiAsync($"v1/manga/list?page=1&page_size=30&q={Uri.EscapeDataString(title)}", ct);
        return root.Items("data").Select(item => item.Str("manga_id") is { } id
            ? new SourceSeriesResult(id, item.Str("title") ?? id, $"{BaseUrl}/series/{id}", CoverUrl(item), item.Str("description"))
            : null).OfType<SourceSeriesResult>().ToList();
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var data = (await GetApiAsync($"v1/manga/detail/{sourceSeriesId}", ct)).Obj("data") is { } d ? d : default;
        var status = data.Int("status") is { } s ? s switch { 1 => "Ongoing", 2 => "Completed", 3 => "Hiatus", _ => s.ToString(Inv) } : null;
        return new SourceSeriesDetail(sourceSeriesId, data.Str("title") ?? sourceSeriesId,
            $"{BaseUrl}/series/{sourceSeriesId}", CoverUrl(data), data.Str("description"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        List<SourceChapter> chapters = [];
        var seen = new HashSet<string>(Ord);
        for (var page = 1; page <= MaxListPages; page++) {
            var root = await GetApiAsync($"v1/chapter/{sourceSeriesId}/list?page={page}&page_size=3000", ct);
            if (!root.TryGetProperty("data", out var rows) || rows.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
                throw new InvalidOperationException($"Shinigami v1/chapter/{sourceSeriesId}/list has a missing or non-array 'data'");
            int parsedOnPage = 0, newOnPage = 0;
            if (rows.ValueKind == JsonValueKind.Array)
                foreach (var row in rows.EnumerateArray())
                    if (ParseChapter(row, sourceSeriesId) is { } ch) {
                        chapters.Add(ch);
                        parsedOnPage++;
                        if (seen.Add(ch.SourceChapterId)) newOnPage++;
                    }
            if (parsedOnPage > 0 && newOnPage == 0) break;
            var meta = root.Obj("meta");
            if (meta?.Int("page") is not { } p || meta?.Int("total_page") is not { } total || p >= total) break;
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var root = await GetApiAsync($"v1/chapter/detail/{chapter.SourceChapterId}", ct);
        var data = root.Obj("data") ?? root;
        var baseUrl = data.Str("base_url")?.TrimEnd('/');
        var ch = data.Obj("chapter");
        var path = ch?.Str("path")?.Trim('/');
        var urls = !Empty(baseUrl) && !Empty(path) && ch is { } c
            ? c.Items("data").Select(f => f.GetString()).Where(n => !Empty(n)).Select(n => $"{baseUrl}/{path}/{n}")
            : [];
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    SourceChapter? ParseChapter(JsonElement row, string sourceSeriesId) {
        if (row.ValueKind != JsonValueKind.Object || row.Str("chapter_id") is not { } chapterId || row.Prop("chapter_number") is not { } numEl)
            return null;
        var raw = numEl.Text();
        var parsed = ChapterNumberParser.Parse(raw);
        var title = row.NonEmpty("chapter_title") ?? (parsed.Number is null ? (Empty(raw) ? "Extra" : $"Chapter {raw}") : null);
        return MakeChapter(sourceSeriesId, chapterId, raw, parsed.Number, parsed.Volume, title,
            releaseDate: row.Date("release_date"), url: $"{BaseUrl}/chapter/{chapterId}");
    }

    static string StripWww(string host) => host.StartsWith("www.", OrdinalIgnoreCase) ? host[4..] : host;
    static string? CoverUrl(JsonElement item) => item.NonEmpty("cover_portrait_url") ?? item.NonEmpty("cover_image_url");

    async Task<JsonElement> GetApiAsync(string path, CancellationToken ct) {
        var root = await GetJsonAsync(path, ct);
        if (root.Int("retcode") is { } code and not 0)
            throw new InvalidOperationException($"Shinigami API error: {root.Str("message") ?? "unknown error"}");
        return root;
    }
}
