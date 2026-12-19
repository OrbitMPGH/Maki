namespace Maki.Sources.MangaLib;

// Series id is slug_url ("{id}--{slug}"); chapter id is "{volume}|{number}|{branchId}".
// Uses "download" image server (not "main", which serves AVIF bytes under .jpg).
public partial class MangaLibSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-mangalib";

    public string Name => "mangalib";
    public string DisplayName => "MangaLib";
    public string BaseUrl => "https://mangalib.me";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["ru"];
    public IReadOnlyList<string> CoverHosts => ["cdnlibs.org"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    private readonly SemaphoreSlim _imageServerGate = new(1, 1);
    private string? _downloadServerUrl;

    [GeneratedRegex(@"^\d+--")]
    private static partial Regex SeriesIdPattern();

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/manga/", firstSegmentOnly: true) is { } tail && SeriesIdPattern().IsMatch(tail) ? tail : null;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"api/manga?q={Uri.EscapeDataString(title)}&site_id%5B%5D=1", ct);
        if (JsonRead.Arr(root, "data") is not { } data) return [];

        var results = new List<SourceSeriesResult>();
        foreach (var item in data.EnumerateArray())
        {
            var slugUrl = JsonRead.Str(item, "slug_url");
            if (string.IsNullOrEmpty(slugUrl)) continue;
            results.Add(new SourceSeriesResult(slugUrl, PickSearchTitle(item), $"{BaseUrl}/ru/manga/{slugUrl}", PickCover(item)));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"api/manga/{sourceSeriesId}?fields%5B%5D=summary&fields%5B%5D=eng_name&fields%5B%5D=otherNames", ct);
        var data = JsonRead.Obj(root, "data") ?? root;
        return new SourceSeriesDetail(sourceSeriesId, PickTitle(data), $"{BaseUrl}/ru/manga/{sourceSeriesId}", PickCover(data), BuildDescription(data), MapStatus(data));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"api/manga/{sourceSeriesId}/chapters", ct);
        if (JsonRead.Arr(root, "data") is not { } rows)
            throw new InvalidOperationException($"MangaLib api/manga/{sourceSeriesId}/chapters has a missing or non-array 'data'");

        var chapters = new List<SourceChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            if (JsonRead.Arr(row, "branches") is not { } branches) continue;

            // Take first branch not behind a closed early-access window; skip if all closed.
            JsonElement? chosen = null;
            foreach (var branch in branches.EnumerateArray())
            {
                if (JsonRead.Obj(branch, "restricted_view") is { } rv && JsonRead.Bool(rv, "is_open") == false) continue;
                chosen = branch;
                break;
            }
            if (chosen is null) continue;

            var number = JsonRead.Property(row, "number");
            var volume = JsonRead.Str(row, "volume");
            var parsed = ChapterNumberParser.Parse(number, volume);
            var branchId = chosen.Value.TryGetProperty("branch_id", out var bidEl) && bidEl.ValueKind == JsonValueKind.Number
                ? bidEl.GetInt64().ToString(CultureInfo.InvariantCulture)
                : null;
            var createdAt = JsonRead.Date(chosen.Value, "created_at");
            var title = JsonRead.Str(row, "name") is { } n && !string.IsNullOrWhiteSpace(n) ? n : null;
            if (parsed.Number is null && title is null)
                title = string.IsNullOrEmpty(volume) ? "Extra" : $"Vol. {volume} extra";

            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, $"{volume}|{number}|{branchId}", number, parsed.Number, parsed.Volume,
                Title: title, Language: "ru", ReleaseDate: createdAt,
                Url: $"{BaseUrl}/ru/{sourceSeriesId}/read/v{volume}/c{number}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var parts = chapter.SourceChapterId.Split('|');
        var (volume, number, branchId) = (parts.ElementAtOrDefault(0) ?? "", parts.ElementAtOrDefault(1) ?? "", parts.ElementAtOrDefault(2) ?? "");
        var query = $"api/manga/{chapter.SourceSeriesId}/chapter?number={Uri.EscapeDataString(number)}&volume={Uri.EscapeDataString(volume)}" +
                    (string.IsNullOrEmpty(branchId) ? "" : $"&branch_id={Uri.EscapeDataString(branchId)}");

        var root = await GetJsonAsync(query, ct);
        var data = JsonRead.Obj(root, "data") ?? root;

        var pages = new List<(int Slug, string Url)>();
        if (JsonRead.Arr(data, "pages") is { } pagesEl)
        {
            foreach (var page in pagesEl.EnumerateArray())
            {
                var pageUrl = JsonRead.Str(page, "url");
                if (string.IsNullOrEmpty(pageUrl)) continue;
                pages.Add((JsonRead.Int(page, "slug") ?? int.MaxValue, pageUrl));
            }
        }

        if (pages.Count == 0)
            throw new ChapterLockedException($"MangaLib chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId} served no pages");

        var downloadServer = await GetDownloadServerUrlAsync(ct);
        // Site page urls begin with "//"; concatenation preserves the double slash the site serves.
        return SourceHelp.RefererPages(pages.OrderBy(p => p.Slug).Select(p => $"{downloadServer}{p.Url}"), BaseUrl);
    }

    private async Task<string> GetDownloadServerUrlAsync(CancellationToken ct)
    {
        if (_downloadServerUrl is not null) return _downloadServerUrl;

        await _imageServerGate.WaitAsync(ct);
        try
        {
            if (_downloadServerUrl is not null) return _downloadServerUrl;

            string? download = null, compress = null;
            var root = await GetJsonAsync("api/constants?fields%5B%5D=imageServers", ct);
            if (JsonRead.Obj(root, "data") is { } data && JsonRead.Arr(data, "imageServers") is { } servers)
            {
                foreach (var server in servers.EnumerateArray())
                {
                    if (JsonRead.Arr(server, "site_ids") is not { } siteIds ||
                        !siteIds.EnumerateArray().Any(s => s.ValueKind == JsonValueKind.Number && s.GetInt32() == 1))
                        continue;

                    var url = JsonRead.Str(server, "url");
                    if (string.IsNullOrEmpty(url)) continue;
                    switch (JsonRead.Str(server, "id"))
                    {
                        case "download": download ??= url; break;
                        case "compress": compress ??= url; break;
                    }
                }
            }

            return _downloadServerUrl = download ?? compress ?? "https://img3.cdnlibs.org";
        }
        finally
        {
            _imageServerGate.Release();
        }
    }

    private static string PickTitle(JsonElement item) =>
        JsonRead.NonEmpty(item, "rus_name") ?? JsonRead.NonEmpty(item, "eng_name") ?? JsonRead.NonEmpty(item, "name") ?? "Unknown";

    // Search titles feed SourceMatchService, which scores against English/romaji titles only.
    private static string PickSearchTitle(JsonElement item) =>
        JsonRead.NonEmpty(item, "eng_name") ?? JsonRead.NonEmpty(item, "name") ?? JsonRead.NonEmpty(item, "rus_name") ?? "Unknown";

    private static string? PickCover(JsonElement item) =>
        JsonRead.Obj(item, "cover") is { } c
            ? JsonRead.NonEmpty(c, "default") ?? JsonRead.NonEmpty(c, "md") ?? JsonRead.NonEmpty(c, "thumbnail")
            : null;

    private static string? BuildDescription(JsonElement data)
    {
        if (JsonRead.Obj(data, "summary") is not { } summary || JsonRead.Arr(summary, "content") is not { } paragraphs)
            return null;

        var lines = new List<string>();
        foreach (var p in paragraphs.EnumerateArray())
        {
            if (JsonRead.Arr(p, "content") is not { } nodes) continue;
            var text = string.Concat(nodes.EnumerateArray()
                .Where(n => JsonRead.Str(n, "type") == "text")
                .Select(n => JsonRead.Str(n, "text")));
            if (!string.IsNullOrEmpty(text)) lines.Add(text);
        }
        return lines.Count > 0 ? string.Join("\n", lines) : null;
    }

    private static string? MapStatus(JsonElement data) =>
        JsonRead.Obj(data, "status") is { } s
            ? JsonRead.Int(s, "id") switch { 1 => "Ongoing", 2 => "Completed", _ => null }
            : null;

    private async Task<JsonElement> GetJsonAsync(string path, CancellationToken ct)
    {
        var body = await Client.GetStringAsync(path, ct);
        var trimmed = body.TrimStart();
        if (trimmed.Length == 0 || trimmed[0] is not ('{' or '['))
            throw new HttpRequestException($"MangaLib API returned non-JSON content for {path} (DDoS-Guard challenge?)");
        return JsonRead.Parse(body);
    }
}
