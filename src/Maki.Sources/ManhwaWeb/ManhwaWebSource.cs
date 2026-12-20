namespace Maki.Sources.ManhwaWeb;

public class ManhwaWebSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-manhwaweb";
    public static string ApiUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_MANHWAWEB_APIURL")?.TrimEnd('/')
        ?? "https://manhwawebbackend-production.up.railway.app";

    public override string Name => "manhwaweb";
    public override string DisplayName => "ManhwaWeb";
    public override string BaseUrl => "https://manhwaweb.com";
    public override SourceContent Content => SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["es"];
    public override IReadOnlyList<string> CoverHosts => ["img1mw.xyz", "img2mw.xyz", "imageshack.com"];

    public override string? ResolveSeriesIdFromUrl(Uri url) => PathTail(url, "/manhwa/", true);

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        List<SourceSeriesResult> results = [];
        for (var page = 0; page < 3; page++) {
            var root = await GetJsonAsync($"manhwa/library?buscar={Uri.EscapeDataString(title)}&page={page}", ct);
            if (root.Arr("data") is not { } data) break;
            foreach (var item in data.EnumerateArray()) {
                if (EqI(item.Str("_tipo"), "novela") || item.Str("real_id") is not { Length: > 0 } realId) continue;
                results.Add(new SourceSeriesResult(realId, TitleOf(item, realId), $"{BaseUrl}/manhwa/{realId}", item.Str("_imagen")));
            }
            if (root.Bool("next") != true) break;
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await GetJsonAsync($"manhwa/see/{sourceSeriesId}", ct);
        var id = root.NonEmpty("real_id") ?? sourceSeriesId;
        return new SourceSeriesDetail(id, TitleOf(root, id), $"{BaseUrl}/manhwa/{id}", root.Str("_imagen"), root.Str("_sinopsis"), root.Str("_status"));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var root = await GetJsonAsync($"manhwa/see/{sourceSeriesId}", ct);
        var realId = root.NonEmpty("real_id") ?? sourceSeriesId;
        var internalId = root.NonEmpty("_id") ?? realId;
        var rows = root.Arr("chapters") ?? throw new InvalidOperationException($"ManhwaWeb manhwa/see/{sourceSeriesId} has a missing or non-array 'chapters'");
        List<SourceChapter> chapters = [];
        foreach (var row in rows.EnumerateArray()) {
            if (row.ValueKind != JsonValueKind.Object) continue;
            var (link, create) = TranslatedLinkAndTimestamp(row);
            var raw = row.Property("chapter");
            if (link is null || create is null || Empty(raw)) continue;
            var (chapterId, url) = RebuildOnRealId(link, internalId, realId);
            var parsed = ChapterNumberParser.Parse(raw);
            chapters.Add(MakeChapter(realId, chapterId, raw, parsed.Number, title: parsed.Number is null ? raw : null,
                releaseDate: DateTimeOffset.FromUnixTimeMilliseconds(create.Value).UtcDateTime, url: url));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var body = await Client.GetStringAsync($"chapters/see/{chapter.SourceChapterId}", ct);
        if (!body.TrimStart().StartsWith('{'))
            throw new InvalidOperationException($"ManhwaWeb pages endpoint returned a non-JSON response for chapter {chapter.SourceChapterId}: {(body.Length <= 100 ? body : body[..100])}");
        var root = JsonRead.Parse(body);
        var urls = (root.Obj("chapter")?.Items("img") ?? [])
            .Select(i => i.ValueKind == JsonValueKind.String ? i.GetString() : null)
            .Where(u => !Empty(u) && u.StartsWith("http", OrdinalIgnoreCase))
            .Cast<string>()
            .ToList();
        if (urls.Count == 0) {
            var roto = root.Str("roto");
            var reason = !Empty(roto) && !EqI(roto, "no") ? $"roto={roto}" : "no pages in the response";
            throw new ChapterLockedException($"ManhwaWeb chapter {chapter.SourceChapterId} has no pages ({reason})");
        }
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    static string TitleOf(JsonElement el, string fallback) =>
        el.NonEmpty("name_esp") ?? el.NonEmpty("the_real_name") ?? fallback;

    static (string? Link, long? Create) TranslatedLinkAndTimestamp(JsonElement row) {
        var link = row.Str("link");
        var create = row.Long("create");
        if ((link is null || create is null) && row.Arr("versions") is { } v && v.GetArrayLength() > 0) {
            link ??= v[0].Str("link");
            create ??= v[0].Long("create");
        }
        return (link, create);
    }

    static (string ChapterId, string Url) RebuildOnRealId(string link, string internalId, string realId) {
        var slash = link.LastIndexOf('/');
        var seg = slash >= 0 ? link[(slash + 1)..] : link;
        if (!Eq(internalId, realId) && seg.StartsWith(internalId, Ordinal)) {
            seg = realId + seg[internalId.Length..];
            link = slash >= 0 ? string.Concat(link.AsSpan(0, slash + 1), seg) : seg;
        }
        return (seg, link);
    }
}
