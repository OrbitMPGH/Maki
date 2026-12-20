namespace Maki.Sources.MangaTube;

public class MangaTubeSource(IHttpClientFactory httpClientFactory, ISourceProxyResolver? proxies = null) : SourceBase {
    public const string HttpClientName = "source-mangatube";
    readonly MangaTubeSession _session = new(httpClientFactory, HttpClientName, "mangatube", proxies);
    static readonly TimeZoneInfo BerlinTimeZone = ResolveBerlinTimeZone();

    public override string Name => "mangatube";
    public override string DisplayName => "Manga-Tube";
    public override string BaseUrl => "https://manga-tube.me";
    public override IReadOnlyList<string> SupportedLanguages => ["de"];
    public override IReadOnlyList<string> CoverHosts => ["mtcdn.org"];
    public (bool Solved, DateTimeOffset? ExpiresAt) ChallengeState => (_session.ChallengeSolved, _session.PassExpiresAt);

    public override string? ResolveSeriesIdFromUrl(Uri url) => SingleSegmentTail(url, "/series/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var root = await GetJsonAsync($"api/manga/quick-search?query={Uri.EscapeDataString(title)}", null, ct);
        return root.Items("data").Select(item => {
            var slug = item.Str("slug");
            if (Empty(slug)) return null;
            var url = item.Str("url");
            return new SourceSeriesResult(slug, item.NonEmpty("title") ?? slug, Empty(url) ? $"{BaseUrl}/series/{slug}" : $"{BaseUrl}{url}", item.Str("cover"));
        }).OfType<SourceSeriesResult>().ToList();
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await GetJsonAsync($"api/manga/{sourceSeriesId}", SeriesHeaders(sourceSeriesId), ct);
        var manga = root.Obj("data")?.Obj("manga") ?? root;
        var status = manga.Int("status") switch { 1 => "Ongoing", 2 => "Completed", _ => null };
        return new SourceSeriesDetail(sourceSeriesId, manga.NonEmpty("title") ?? sourceSeriesId,
            $"{BaseUrl}/series/{sourceSeriesId}", manga.Str("cover"), manga.NonEmpty("description"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var path = $"api/manga/{sourceSeriesId}/chapters";
        var res = await _session.SendAsync(HttpMethod.Get, path, SeriesHeaders(sourceSeriesId), ct);
        if (res.Status == HttpStatusCode.Unauthorized) return [];
        res.EnsureSuccess(path);
        var rows = res.AsJson().Obj("data")?.Arr("chapters")
            ?? throw new InvalidOperationException($"Manga-Tube response for {path} has no data.chapters array.");
        List<SourceChapter> chapters = [];
        foreach (var row in rows.EnumerateArray()) {
            if (row.ValueKind != JsonValueKind.Object || row.Bool("hidden") == true || row.Bool("published") == false) continue;
            var chapterId = row.Property("id");
            if (Empty(chapterId)) continue;
            var number = row.Int("number") ?? 0;
            var sub = row.Int("subNumber") ?? 0;
            var vol = row.Int("volume") ?? 0;
            var raw = sub == 0 ? number.ToString(Inv) : $"{number}.{sub}";
            var parsed = ChapterNumberParser.Parse(raw, vol > 0 ? vol.ToString(Inv) : null);
            var chapterTitle = row.NonEmpty("name") ?? (parsed.Number is null ? $"Chapter {raw}" : null);
            chapters.Add(MakeChapter(sourceSeriesId, chapterId, raw, parsed.Number, parsed.Volume, chapterTitle,
                releaseDate: ParseReleaseDate(row.Str("publishedAt")), url: $"{BaseUrl}/series/{sourceSeriesId}/read/{chapterId}"));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var path = $"api/manga/{chapter.SourceSeriesId}/chapter/{chapter.SourceChapterId}";
        var res = await _session.SendAsync(HttpMethod.Get, path, SeriesHeaders(chapter.SourceSeriesId), ct);
        if (res.Status == HttpStatusCode.Unauthorized)
            throw new ChapterLockedException($"Chapter {chapter.NumberRaw} of {chapter.SourceSeriesId} is licence-restricted on Manga-Tube.");
        res.EnsureSuccess(path);
        var urls = (res.AsJson().Obj("data")?.Obj("chapter")?.Items("pages") ?? [])
            .Select(p => (Page: p.Int("page") ?? int.MaxValue, Url: p.NonEmpty("url") ?? p.NonEmpty("alt_source")))
            .Where(p => p.Url is not null)
            .OrderBy(p => p.Page)
            .Select(p => p.Url!)
            .ToList();
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    static Dictionary<string, string> SeriesHeaders(string id) =>
        new() { ["Referer"] = $"https://manga-tube.me/series/{id}", ["Use-Parameter"] = "manga_slug" };

    async Task<JsonElement> GetJsonAsync(string path, IReadOnlyDictionary<string, string>? headers, CancellationToken ct) {
        var res = await _session.SendAsync(HttpMethod.Get, path, headers, ct);
        res.EnsureSuccess(path);
        return res.AsJson();
    }

    internal static DateTime? ParseReleaseDate(string? raw) {
        if (Blank(raw) || !DateTime.TryParseExact(raw, "yyyy-MM-dd HH:mm:ss", Inv, DateTimeStyles.None, out var local)) return null;
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (BerlinTimeZone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, BerlinTimeZone);
    }

    static TimeZoneInfo ResolveBerlinTimeZone() {
        foreach (var id in new[] { "Europe/Berlin", "W. Europe Standard Time" })
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch (TimeZoneNotFoundException) { } catch (InvalidTimeZoneException) { }
        return TimeZoneInfo.Utc;
    }
}
