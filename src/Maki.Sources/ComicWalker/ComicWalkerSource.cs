namespace Maki.Sources.ComicWalker;

public partial class ComicWalkerSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-comicwalker";

    private const int SearchPageSize = 30;
    private const int MaxPages = 500 / SearchPageSize;

    [GeneratedRegex(@"^KC_\d+_S$")]
    private static partial Regex SeriesIdPattern();

    public string Name => "comicwalker";
    public string DisplayName => "KadoComi (Comic Walker)";
    public string BaseUrl => "https://comic-walker.com";
    public SourceCapabilities Capabilities => SourceCapabilities.FreeWindowListing;
    public SourceKind Kind => SourceKind.Official;
    public bool ReleaseDatesAreReliable => false;
    public IReadOnlyList<string> SupportedLanguages => ["ja"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/detail/", firstSegmentOnly: false);
        return tail is not null && !tail.Contains('/') && SeriesIdPattern().IsMatch(tail) ? tail : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();
        var encodedTitle = Uri.EscapeDataString(title);
        var offset = 0;

        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"api/search/keywords?keywords={encodedTitle}&limit={SearchPageSize}&offset={offset}";
            var (body, root) = await GetJsonAsync(url, ct);
            if (JsonRead.Arr(root, "result") is not { } result) throw Unexpected(url, body);

            var (pageCount, added) = (0, 0);
            foreach (var item in result.EnumerateArray())
            {
                pageCount++;
                var code = JsonRead.Str(item, "code");
                if (string.IsNullOrEmpty(code) || !seen.Add(code)) continue;
                added++;
                results.Add(new SourceSeriesResult(code, JsonRead.Str(item, "title") ?? code, $"{BaseUrl}/detail/{code}", Cover(item)));
            }

            if (pageCount < SearchPageSize || added == 0) break;
            offset += pageCount;
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var (_, _, root) = await GetWorkAsync(sourceSeriesId, ct);
        var work = root.GetProperty("work");

        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Str(work, "title") ?? sourceSeriesId,
            $"{BaseUrl}/detail/{sourceSeriesId}",
            Cover(work),
            JsonRead.Str(work, "summary"),
            JsonRead.Str(work, "serializationStatus") switch
            {
                "ongoing" => "Ongoing",
                "finished" => "Completed",
                _ => null
            });
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var (url, body, root) = await GetWorkAsync(sourceSeriesId, ct);
        var work = root.GetProperty("work");
        var language = JsonRead.Str(work, "language") is { Length: > 0 } lang ? lang : "ja";

        if (JsonRead.Obj(root, "latestEpisodes") is not { } latest || JsonRead.Arr(latest, "result") is not { } episodes)
            throw Unexpected(url, body);

        var chapters = new List<SourceChapter>();
        foreach (var ep in episodes.EnumerateArray())
        {
            if (JsonRead.Str(ep, "type") != "normal" || JsonRead.Bool(ep, "isActive") != true) continue;

            var id = JsonRead.Str(ep, "id");
            var code = JsonRead.Str(ep, "code");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(code)) throw Unexpected(url, body);

            var epTitle = JsonRead.Str(ep, "title");
            if (string.IsNullOrEmpty(epTitle))
            {
                var epNo = JsonRead.Obj(ep, "internal") is { } intEl && intEl.TryGetProperty("episodeNo", out var noEl) && noEl.ValueKind == JsonValueKind.Number
                    ? noEl.GetInt32().ToString(CultureInfo.InvariantCulture)
                    : null;
                epTitle = epNo ?? code;
            }

            var subTitle = JsonRead.Str(ep, "subTitle");
            var displayTitle = string.IsNullOrEmpty(subTitle) ? epTitle : $"{epTitle} - {subTitle}";

            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, id, epTitle, ChapterNumberParser.Parse(epTitle).NumberWithPart, Volume: null,
                Title: displayTitle, Language: language, ReleaseDate: JsonRead.Date(ep, "updateDate"),
                Url: $"{BaseUrl}/detail/{sourceSeriesId}/episodes/{code}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var url = $"api/contents/viewer?episodeId={Uri.EscapeDataString(chapter.SourceChapterId)}&imageSizeType=width:1284";
        var (body, root) = await GetJsonAsync(url, ct);
        if (JsonRead.Arr(root, "manuscripts") is not { } manuscripts) throw Unexpected(url, body);
        if (manuscripts.GetArrayLength() == 0)
            throw new ChapterLockedException($"Episode {chapter.SourceChapterId} has no free pages (its free window closed)");

        var pages = new List<(int Page, PageRequest Request)>();
        foreach (var m in manuscripts.EnumerateArray())
        {
            var drmMode = JsonRead.Str(m, "drmMode");
            if (drmMode != "xor")
                throw new NotSupportedException($"Unsupported drmMode '{drmMode}' on episode {chapter.SourceChapterId}");

            var imageUrl = JsonRead.Str(m, "drmImageUrl");
            var drmHash = JsonRead.Str(m, "drmHash");
            if (string.IsNullOrEmpty(imageUrl) || string.IsNullOrEmpty(drmHash)) throw Unexpected(url, body);

            pages.Add((JsonRead.Int(m, "page") ?? 0, new PageRequest(imageUrl, Headers: null, XorKeyHex: drmHash)));
        }

        return new ChapterPages(pages.OrderBy(p => p.Page).Select(p => p.Request).ToList());
    }

    private static string? Cover(JsonElement item) =>
        JsonRead.Str(item, "bookCover") is { Length: > 0 } c ? c : JsonRead.Str(item, "originalThumbnail");

    private async Task<(string Url, string Body, JsonElement Root)> GetWorkAsync(string workCode, CancellationToken ct)
    {
        var url = $"api/contents/details/work?workCode={Uri.EscapeDataString(workCode)}";
        var (body, root) = await GetJsonAsync(url, ct);
        return root.TryGetProperty("work", out _) ? (url, body, root) : throw Unexpected(url, body);
    }

    private async Task<(string Body, JsonElement Root)> GetJsonAsync(string url, CancellationToken ct)
    {
        var body = await Client.GetStringAsync(url, ct);
        try { return (body, JsonRead.Parse(body)); }
        catch (JsonException) { throw Unexpected(url, body); }
    }

    private static InvalidOperationException Unexpected(string url, string body) =>
        new($"Unexpected response from {url}: {(body.Length <= 100 ? body : body[..100])}");
}
