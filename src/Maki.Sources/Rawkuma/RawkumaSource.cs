namespace Maki.Sources.Rawkuma;

public class RawkumaSource(IHtmlFetcher htmlFetcher, string? baseUrlOverride = null) : FetcherSourceBase(htmlFetcher, "rawkuma") {
    const string DefaultBaseUrl = "https://rawkuma.net";
    readonly string _baseUrl =
        (baseUrlOverride ?? Environment.GetEnvironmentVariable("MAKI_SOURCE_RAWKUMA_BASEURL"))?.TrimEnd('/') ?? DefaultBaseUrl;

    public override string Name => "rawkuma";
    public override string DisplayName => "Rawkuma";
    public override string BaseUrl => _baseUrl;
    public override SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public override IReadOnlyList<string> SupportedLanguages => ["ja"];

    public override string? ResolveSeriesIdFromUrl(Uri url) => SingleSegmentTail(url, "/manga/");

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var url = $"{BaseUrl}/wp-json/wp/v2/manga?search={Uri.EscapeDataString(title)}&orderby=relevance&per_page=20&_fields=id,slug,title,link,meta,content";
        var root = await FetchArrayAsync(url, ct);
        List<SourceSeriesResult> results = [];
        foreach (var item in root.EnumerateArray()) {
            if (TaxName(item, "type") == "Novel" || item.Str("slug") is not { Length: > 0 } slug) continue;
            var name = WebUtility.HtmlDecode(item.Obj("title")?.Str("rendered") ?? slug);
            results.Add(new SourceSeriesResult(slug, name, Rebase(item.Str("link")) ?? $"{BaseUrl}/manga/{slug}/",
                Rebase(MetaValue(item, "thumbnail")), ExternalIds: SearchExternalIds(item)));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var item = await GetSeriesItemAsync(sourceSeriesId, ct);
        var name = WebUtility.HtmlDecode(item.Obj("title")?.Str("rendered") ?? sourceSeriesId);
        var description = item.Obj("content")?.Str("rendered") is { } rendered
            ? SourceHelp.ParseHtml(rendered).Body?.TextContent.Trim() : null;
        return new SourceSeriesDetail(sourceSeriesId, name, Rebase(item.Str("link")) ?? $"{BaseUrl}/manga/{sourceSeriesId}/",
            Rebase(MetaValue(item, "thumbnail")), description, SourceHelp.MapStatus(TaxName(item, "status")));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var mangaId = (await GetSeriesItemAsync(sourceSeriesId, ct)).GetProperty("id").GetInt64();
        var doc = await GetHtmlAsync($"{BaseUrl}/wp-admin/admin-ajax.php?manga_id={mangaId}&page=99&action=chapter_list", ct);
        List<SourceChapter> chapters = [];
        foreach (var row in doc.QuerySelectorAll("div[data-chapter-number]")) {
            var href = Rebase(row.AttrOf("a[href]", "href"));
            var chapterId = LastPathSegment(href);
            if (chapterId is null) continue;
            var raw = row.Attr("data-chapter-number");
            var number = decimal.TryParse(raw, AllowDecimalPoint, Inv, out var direct)
                ? direct : ChapterNumberParser.Parse(row.TextOf("span")).Number;
            chapters.Add(MakeChapter(sourceSeriesId, chapterId, raw, number,
                releaseDate: SourceHelp.ParseUtc(row.AttrOf("time[datetime]", "datetime")), url: href));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var doc = await GetHtmlAsync(Rebase(chapter.Url) ?? $"{BaseUrl}/manga/{chapter.SourceSeriesId}/{chapter.SourceChapterId}/", ct);
        var urls = doc.QuerySelectorAll("section[data-image-data] > img[src]").Select(i => i.Src()).OfType<string>();
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    async Task<JsonElement> GetSeriesItemAsync(string slug, CancellationToken ct) {
        var root = await FetchArrayAsync($"{BaseUrl}/wp-json/wp/v2/manga?slug={Uri.EscapeDataString(slug)}&_fields=id,slug,title,link,meta,content", ct);
        foreach (var item in root.EnumerateArray()) return item;
        throw new KeyNotFoundException($"No Rawkuma manga found for slug '{slug}'");
    }

    async Task<JsonElement> FetchArrayAsync(string url, CancellationToken ct) {
        var body = await Fetcher.GetHtmlAsync(url, ct);
        JsonElement root;
        try { root = JsonRead.Parse(PreUnwrap.Unwrap(body, url)); }
        catch (JsonException) { throw new InvalidOperationException($"Unexpected response from {url}: {BodyText.Snippet(body)}"); }
        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException($"Unexpected response from {url}: {BodyText.Snippet(body)}");
        return root;
    }

    static IReadOnlyDictionary<string, string>? SearchExternalIds(JsonElement item) =>
        long.TryParse(MetaValue(item, "mangaupdates_id"), Integer, Inv, out var id) && id > 0
            ? SourceExternalIds.From((ExternalIdService.MangaUpdates, ToBase36(id))) : null;

    internal static string ToBase36(long value) {
        const string digits = "0123456789abcdefghijklmnopqrstuvwxyz";
        if (value <= 0) return "0";
        Stack<char> chars = [];
        for (; value > 0; value /= 36) chars.Push(digits[(int)(value % 36)]);
        return new string(chars.ToArray());
    }

    static string? MetaValue(JsonElement item, string key) => item.Obj("meta")?.Obj("meta")?.Str(key);
    static string? TaxName(JsonElement item, string taxonomy) =>
        item.Obj("meta")?.Items("tax").FirstOrDefault(e => e.Str("taxonomy") == taxonomy).Str("name");

    string? Rebase(string? url) {
        if (Empty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        if (!IsDefaultHost(uri.Host) || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var baseUri) || IsDefaultHost(baseUri.Host))
            return url;
        return $"{BaseUrl}{uri.PathAndQuery}{uri.Fragment}";
    }

    static bool IsDefaultHost(string host) => EqI(host, "rawkuma.net") || EqI(host, "www.rawkuma.net");

    string? LastPathSegment(string? href) {
        if (ResolveHref(href, false) is not { } uri) return null;
        var segs = uri.AbsolutePath.Split('/', RemoveEmptyEntries);
        return segs.Length > 0 ? segs[^1] : null;
    }
}
