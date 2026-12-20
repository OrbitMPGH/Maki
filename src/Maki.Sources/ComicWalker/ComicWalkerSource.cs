namespace Maki.Sources.ComicWalker;

public partial class ComicWalkerSource(IHttpClientFactory httpClientFactory) : ISource {
    public const string HttpClientName = "source-comicwalker";
    const int SearchPageSize = 30;
    const int MaxPages = 500 / SearchPageSize;
    [GeneratedRegex(@"^KC_\d+_S$")]
    private static partial Regex SeriesIdPattern();
    public string Name => "comicwalker";
    public string DisplayName => "KadoComi (Comic Walker)";
    public string BaseUrl => "https://comic-walker.com";
    public SourceCapabilities Capabilities => SourceCapabilities.FreeWindowListing;
    public SourceKind Kind => SourceKind.Official;
    public bool ReleaseDatesAreReliable => false;
    public IReadOnlyList<string> SupportedLanguages => ["ja"];
    HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    public string? ResolveSeriesIdFromUrl(Uri url) {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/detail/", firstSegmentOnly: false);
        return tail is not null && !tail.Contains('/') && SeriesIdPattern().IsMatch(tail) ? tail : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        List<SourceSeriesResult> results = [];
        HashSet<string> seen = [];
        var encodedTitle = Uri.EscapeDataString(title);
        var offset = 0;
        for (var page = 0; page < MaxPages; page++) {
            var url = $"api/search/keywords?keywords={encodedTitle}&limit={SearchPageSize}&offset={offset}";
            var (body, root) = await GetJsonAsync(url, ct);
            if (root.Arr("result") is not { } result) throw Unexpected(url, body);
            var (pageCount, added) = (0, 0);
            foreach (var item in result.EnumerateArray()) {
                pageCount++;
                var code = item.Str("code");
                if (Empty(code) || !seen.Add(code)) continue;
                added++;
                results.Add(new SourceSeriesResult(code, item.Str("title") ?? code, $"{BaseUrl}/detail/{code}", Cover(item)));
            }
            if (pageCount < SearchPageSize || added == 0) break;
            offset += pageCount;
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var (_, _, root) = await GetWorkAsync(sourceSeriesId, ct);
        var work = root.GetProperty("work");
        return new SourceSeriesDetail(
            sourceSeriesId,
            work.Str("title") ?? sourceSeriesId,
            $"{BaseUrl}/detail/{sourceSeriesId}",
            Cover(work),
            work.Str("summary"),
            work.Str("serializationStatus") switch {
                "ongoing" => "Ongoing",
                "finished" => "Completed",
                _ => null
            });
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var (url, body, root) = await GetWorkAsync(sourceSeriesId, ct);
        var work = root.GetProperty("work");
        var language = work.Str("language") is { Length: > 0 } lang ? lang : "ja";
        if (root.Obj("latestEpisodes") is not { } latest || latest.Arr("result") is not { } episodes)
            throw Unexpected(url, body);
        List<SourceChapter> chapters = [];
        foreach (var ep in episodes.EnumerateArray()) {
            if (ep.Str("type") != "normal" || ep.Bool("isActive") != true) continue;
            var id = ep.Str("id");
            var code = ep.Str("code");
            if (Empty(id) || Empty(code)) throw Unexpected(url, body);
            var epTitle = ep.Str("title");
            if (Empty(epTitle)) {
                var epNo = ep.Obj("internal") is { } intEl && intEl.TryGetProperty("episodeNo", out var noEl) && noEl.ValueKind == JsonValueKind.Number
                    ? noEl.GetInt32().ToString(Inv)
                    : null;
                epTitle = epNo ?? code;
            }
            var subTitle = ep.Str("subTitle");
            var displayTitle = Empty(subTitle) ? epTitle : $"{epTitle} - {subTitle}";
            chapters.Add(
                new SourceChapter(
                Name, sourceSeriesId, id, epTitle, ChapterNumberParser.Parse(epTitle).NumberWithPart, Volume: null,
                Title: displayTitle, Language: language, ReleaseDate: ep.Date("updateDate"),
                Url: $"{BaseUrl}/detail/{sourceSeriesId}/episodes/{code}"));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var url = $"api/contents/viewer?episodeId={Uri.EscapeDataString(chapter.SourceChapterId)}&imageSizeType=width:1284";
        var (body, root) = await GetJsonAsync(url, ct);
        if (root.Arr("manuscripts") is not { } manuscripts) throw Unexpected(url, body);
        if (manuscripts.GetArrayLength() == 0)
            throw new ChapterLockedException($"Episode {chapter.SourceChapterId} has no free pages (its free window closed)");
        var pages = new List<(int Page, PageRequest Request)>();
        foreach (var m in manuscripts.EnumerateArray()) {
            var drmMode = m.Str("drmMode");
            if (drmMode != "xor")
                throw new NotSupportedException($"Unsupported drmMode '{drmMode}' on episode {chapter.SourceChapterId}");
            var imageUrl = m.Str("drmImageUrl");
            var drmHash = m.Str("drmHash");
            if (Empty(imageUrl) || Empty(drmHash)) throw Unexpected(url, body);
            pages.Add((m.Int("page") ?? 0, new PageRequest(imageUrl, Headers: null, XorKeyHex: drmHash)));
        }
        return new ChapterPages(pages.OrderBy(p => p.Page).Select(p => p.Request).ToList());
    }

    static string? Cover(JsonElement item) =>
        item.Str("bookCover") is { Length: > 0 } c ? c : item.Str("originalThumbnail");
    async Task<(string Url, string Body, JsonElement Root)> GetWorkAsync(string workCode, CancellationToken ct) {
        var url = $"api/contents/details/work?workCode={Uri.EscapeDataString(workCode)}";
        var (body, root) = await GetJsonAsync(url, ct);
        return root.TryGetProperty("work", out _) ? (url, body, root) : throw Unexpected(url, body);
    }

    async Task<(string Body, JsonElement Root)> GetJsonAsync(string url, CancellationToken ct) {
        var body = await Client.GetStringAsync(url, ct);
        try { return (body, JsonRead.Parse(body)); } catch (JsonException) { throw Unexpected(url, body); }
    }

    static InvalidOperationException Unexpected(string url, string body) =>
        new($"Unexpected response from {url}: {(body.Length <= 100 ? body : body[..100])}");
}
