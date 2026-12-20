namespace Maki.Sources.Dynasty;

public partial class DynastySource(IHttpClientFactory httpClientFactory) : ISource {
    public const string HttpClientName = "source-dynasty";
    public string Name => "dynasty";
    public string DisplayName => "Dynasty Scans";
    public string BaseUrl => "https://dynasty-scans.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Doujinshi;
    public SourceRating Rating => SourceRating.Mature;
    public IReadOnlyList<string> CoverHosts => [];
    HttpClient Client => httpClientFactory.CreateClient(HttpClientName);
    [GeneratedRegex(@"^Volume\s+(\d+)(?!\d|\.\d)", IgnoreCase)]
    private static partial Regex VolumeHeaderPattern();
    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true) is not { } tail ? null
        : tail.EndsWith(".json", OrdinalIgnoreCase) ? tail[..^".json".Length] : tail;
    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync($"search?q={Uri.EscapeDataString(title)}&classes%5B%5D=Series", ct), ct);
        List<SourceSeriesResult> results = [];
        foreach (var link in doc.QuerySelectorAll("dl.chapter-list dd a.name[href^='/series/']")) {
            var href = link.GetAttribute("href");
            var name = link.Text();
            if (Empty(href) || name is null) continue;
            results.Add(new SourceSeriesResult(href["/series/".Length..], name, $"{BaseUrl}{href}"));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json", ct);
        RequireSeries(sourceSeriesId, root);
        var cover = root.Property("cover");
        return new SourceSeriesDetail(
            sourceSeriesId, root.Property("name") ?? sourceSeriesId, $"{BaseUrl}/series/{sourceSeriesId}",
            Empty(cover) ? null : $"{BaseUrl}{cover}", BodyText.Plain(root.Property("description")),
            StatusTag(root));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json", ct);
        RequireSeries(sourceSeriesId, root);
        if (root.Arr("taggings") is not { } initial)
            throw new InvalidOperationException($"Dynasty Scans entry '{sourceSeriesId}' has a missing or non-array 'taggings'");
        var taggings = new List<JsonElement>(initial.EnumerateArray());
        if (root.TryGetProperty("total_pages", out var tp) && tp.ValueKind == JsonValueKind.Number)
            for (var page = 2; page <= tp.GetInt32(); page++) {
                var pageRoot = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json?page={page}", ct);
                if (pageRoot.Arr("taggings") is { } more) taggings.AddRange(more.EnumerateArray());
            }
        List<SourceChapter> chapters = [];
        int? volume = null;
        foreach (var tagging in taggings) {
            if (tagging.Str("header") is { } header) {
                var match = VolumeHeaderPattern().Match(header);
                volume = match.Success ? int.Parse(match.Groups[1].Value, Inv) : null;
                continue;
            }
            var permalink = tagging.Property("permalink");
            if (Empty(permalink)) continue;
            var rawTitle = tagging.Property("title");
            var parsed = ChapterNumberParser.Parse(rawTitle, volume?.ToString(Inv));

            var colon = rawTitle?.IndexOf(": ", Ordinal) ?? -1;
            var chapterTitle = colon >= 0 ? rawTitle![(colon + 2)..] : parsed.Number is null ? rawTitle : null;
            chapters.Add(
                new SourceChapter(
                Name, sourceSeriesId, permalink, rawTitle, parsed.Number, parsed.Volume, chapterTitle, Language: "en",
                ReleaseDate: ReleasedOn(tagging), Url: $"{BaseUrl}/chapters/{permalink}"));
        }
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var root = await JsonRead.GetAsync(Client, $"chapters/{chapter.SourceChapterId}.json", ct);
        if (root.Arr("pages") is not { } pageArray)
            throw new InvalidOperationException($"No page list in the response for chapters/{chapter.SourceChapterId}.json");
        return SourceHelp.RefererPages(
            pageArray.EnumerateArray().Select(p => p.Property("url")).Where(u => !Empty(u)).Select(u => $"{BaseUrl}{u}"),
            BaseUrl);
    }

    static void RequireSeries(string sourceSeriesId, JsonElement root) {
        var type = root.Property("type");
        if (!Eq(type, "Series"))
            throw new InvalidOperationException($"Dynasty Scans entry '{sourceSeriesId}' is a {type ?? "unknown type"}, not a Series");
    }

    static DateTime? ReleasedOn(JsonElement tagging) =>
        tagging.Property("released_on") is { } text &&
        DateTime.TryParseExact(text, "yyyy-MM-dd", Inv, AssumeUniversal | AdjustToUniversal, out var date)
            ? date
            : null;
    static string? StatusTag(JsonElement root) =>
        root.Arr("tags") is { } tags
            ? tags.EnumerateArray()
                .Where(t => string.Equals(t.Property("type"), "Status", Ordinal))
                .Select(t => t.Property("name"))
                .FirstOrDefault()
            : null;
}
