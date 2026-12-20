namespace Maki.Sources.MangaLib;

public partial class MangaLibSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-mangalib";
    readonly SemaphoreSlim _imageServerGate = new(1, 1);
    string? _downloadServerUrl;

    public override string Name => "mangalib";
    public override string DisplayName => "MangaLib";
    public override string BaseUrl => "https://mangalib.me";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public override IReadOnlyList<string> SupportedLanguages => ["ru"];
    public override IReadOnlyList<string> CoverHosts => ["cdnlibs.org"];

    [GeneratedRegex(@"^\d+--")] private static partial Regex SeriesIdPattern();
    public override string? ResolveSeriesIdFromUrl(Uri url) =>
        PathTail(url, "/manga/", true) is { } tail && SeriesIdPattern().IsMatch(tail) ? tail : null;

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        (await FetchJsonAsync($"api/manga?q={Uri.EscapeDataString(title)}&site_id%5B%5D=1", ct)).Items("data")
            .Select(item => item.Str("slug_url") is { Length: > 0 } slug
                ? new SourceSeriesResult(slug, item.NonEmpty("eng_name") ?? item.NonEmpty("name") ?? item.NonEmpty("rus_name") ?? "Unknown",
                    $"{BaseUrl}/ru/manga/{slug}", PickCover(item))
                : null).OfType<SourceSeriesResult>().ToList();

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await FetchJsonAsync($"api/manga/{sourceSeriesId}?fields%5B%5D=summary&fields%5B%5D=eng_name&fields%5B%5D=otherNames", ct);
        var data = root.Obj("data") ?? root;
        var title = data.NonEmpty("rus_name") ?? data.NonEmpty("eng_name") ?? data.NonEmpty("name") ?? "Unknown";
        var status = data.Obj("status")?.Int("id") switch { 1 => "Ongoing", 2 => "Completed", _ => null };
        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/ru/manga/{sourceSeriesId}", PickCover(data), BuildDescription(data), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var rows = (await FetchJsonAsync($"api/manga/{sourceSeriesId}/chapters", ct)).Arr("data")
            ?? throw new InvalidOperationException($"MangaLib api/manga/{sourceSeriesId}/chapters has a missing or non-array 'data'");
        List<SourceChapter> chapters = [];
        foreach (var row in rows.EnumerateArray()) {
            var chosen = row.Items("branches").Cast<JsonElement?>().FirstOrDefault(b => b!.Value.Obj("restricted_view")?.Bool("is_open") != false);
            if (chosen is null) continue;
            var number = row.Property("number");
            var volume = row.Str("volume");
            var parsed = ChapterNumberParser.Parse(number, volume);
            var branchId = chosen.Value.Long("branch_id")?.ToString(Inv);
            var title = row.NonEmpty("name") ?? (parsed.Number is null ? (Empty(volume) ? "Extra" : $"Vol. {volume} extra") : null);
            chapters.Add(MakeChapter(sourceSeriesId, $"{volume}|{number}|{branchId}", number, parsed.Number, parsed.Volume,
                title, releaseDate: chosen.Value.Date("created_at"), url: $"{BaseUrl}/ru/{sourceSeriesId}/read/v{volume}/c{number}"));
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var parts = chapter.SourceChapterId.Split('|');
        var (vol, num, bid) = (parts.ElementAtOrDefault(0) ?? "", parts.ElementAtOrDefault(1) ?? "", parts.ElementAtOrDefault(2) ?? "");
        var query = $"api/manga/{chapter.SourceSeriesId}/chapter?number={Uri.EscapeDataString(num)}&volume={Uri.EscapeDataString(vol)}"
            + (Empty(bid) ? "" : $"&branch_id={Uri.EscapeDataString(bid)}");
        var root = await FetchJsonAsync(query, ct);
        var data = root.Obj("data") ?? root;
        var pages = data.Items("pages")
            .Select(p => (Slug: p.Int("slug") ?? int.MaxValue, Url: p.Str("url")))
            .Where(p => !Empty(p.Url))
            .OrderBy(p => p.Slug)
            .ToList();
        if (pages.Count == 0) throw new ChapterLockedException($"MangaLib chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId} served no pages");
        var server = await GetDownloadServerUrlAsync(ct);
        return SourceHelp.RefererPages(pages.Select(p => $"{server}{p.Url}"), BaseUrl);
    }

    async Task<string> GetDownloadServerUrlAsync(CancellationToken ct) {
        if (_downloadServerUrl is not null) return _downloadServerUrl;
        await _imageServerGate.WaitAsync(ct);
        try {
            if (_downloadServerUrl is not null) return _downloadServerUrl;
            string? download = null, compress = null;
            foreach (var server in (await FetchJsonAsync("api/constants?fields%5B%5D=imageServers", ct)).Obj("data")?.Items("imageServers") ?? []) {
                if (!server.Items("site_ids").Any(s => s.Int() == 1) || server.Str("url") is not { Length: > 0 } url) continue;
                switch (server.Str("id")) { case "download": download ??= url; break; case "compress": compress ??= url; break; }
            }
            return _downloadServerUrl = download ?? compress ?? "https://img3.cdnlibs.org";
        } finally { _imageServerGate.Release(); }
    }

    static string? PickCover(JsonElement item) =>
        item.Obj("cover") is { } c ? c.NonEmpty("default") ?? c.NonEmpty("md") ?? c.NonEmpty("thumbnail") : null;

    static string? BuildDescription(JsonElement data) {
        var lines = (data.Obj("summary")?.Items("content") ?? [])
            .Select(p => string.Concat(p.Items("content").Where(n => n.Str("type") == "text").Select(n => n.Str("text"))))
            .Where(t => !Empty(t)).ToList();
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    async Task<JsonElement> FetchJsonAsync(string path, CancellationToken ct) {
        var body = await Client.GetStringAsync(path, ct);
        var trimmed = body.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
            throw new HttpRequestException($"MangaLib API returned non-JSON content for {path} (DDoS-Guard challenge?)");
        return JsonRead.Parse(body);
    }
}
