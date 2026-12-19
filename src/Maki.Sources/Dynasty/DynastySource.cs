namespace Maki.Sources.Dynasty;

public partial class DynastySource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-dynasty";

    public string Name => "dynasty";
    public string DisplayName => "Dynasty Scans";
    public string BaseUrl => "https://dynasty-scans.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Doujinshi;
    public SourceRating Rating => SourceRating.Mature;
    public IReadOnlyList<string> CoverHosts => [];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    [GeneratedRegex(@"^Volume\s+(\d+)(?!\d|\.\d)", RegexOptions.IgnoreCase)]
    private static partial Regex VolumeHeaderPattern();

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true) is not { } tail ? null
        : tail.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? tail[..^".json".Length]
        : tail;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await SourceHelp.ParseHtmlAsync(
            await Client.GetStringAsync($"search?q={Uri.EscapeDataString(title)}&classes%5B%5D=Series", ct), ct);

        var results = new List<SourceSeriesResult>();
        foreach (var link in doc.QuerySelectorAll("dl.chapter-list dd a.name[href^='/series/']"))
        {
            var href = link.GetAttribute("href");
            var name = SourceHelp.Text(link);
            if (string.IsNullOrEmpty(href) || name is null) continue;
            results.Add(new SourceSeriesResult(href["/series/".Length..], name, $"{BaseUrl}{href}"));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json", ct);
        RequireSeries(sourceSeriesId, root);

        var cover = JsonRead.Property(root, "cover");
        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Property(root, "name") ?? sourceSeriesId,
            $"{BaseUrl}/series/{sourceSeriesId}",
            string.IsNullOrEmpty(cover) ? null : $"{BaseUrl}{cover}",
            BodyText.Plain(JsonRead.Property(root, "description")),
            StatusTag(root));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json", ct);
        RequireSeries(sourceSeriesId, root);

        if (JsonRead.Arr(root, "taggings") is not { } initial)
            throw new InvalidOperationException($"Dynasty Scans entry '{sourceSeriesId}' has a missing or non-array 'taggings'");

        var taggings = new List<JsonElement>(initial.EnumerateArray());
        if (root.TryGetProperty("total_pages", out var tp) && tp.ValueKind == JsonValueKind.Number)
        {
            for (var page = 2; page <= tp.GetInt32(); page++)
            {
                var pageRoot = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}.json?page={page}", ct);
                if (JsonRead.Arr(pageRoot, "taggings") is { } more) taggings.AddRange(more.EnumerateArray());
            }
        }

        var chapters = new List<SourceChapter>();
        int? volume = null;
        foreach (var tagging in taggings)
        {
            if (JsonRead.Str(tagging, "header") is { } header)
            {
                var match = VolumeHeaderPattern().Match(header);
                volume = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : null;
                continue;
            }

            var permalink = JsonRead.Property(tagging, "permalink");
            if (string.IsNullOrEmpty(permalink)) continue;

            var rawTitle = JsonRead.Property(tagging, "title");
            var parsed = ChapterNumberParser.Parse(rawTitle, volume?.ToString(CultureInfo.InvariantCulture));
            // Keep Title non-null for colon-less specials so ChapterIdentity doesn't collapse distinct ones.
            var colon = rawTitle?.IndexOf(": ", StringComparison.Ordinal) ?? -1;
            var chapterTitle = colon >= 0 ? rawTitle![(colon + 2)..] : parsed.Number is null ? rawTitle : null;

            chapters.Add(new SourceChapter(
                Name, sourceSeriesId, permalink, rawTitle, parsed.Number, parsed.Volume, chapterTitle,
                Language: "en", ReleaseDate: ReleasedOn(tagging), Url: $"{BaseUrl}/chapters/{permalink}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"chapters/{chapter.SourceChapterId}.json", ct);
        if (JsonRead.Arr(root, "pages") is not { } pageArray)
            throw new InvalidOperationException($"No page list in the response for chapters/{chapter.SourceChapterId}.json");

        return SourceHelp.RefererPages(
            pageArray.EnumerateArray().Select(p => JsonRead.Property(p, "url")).Where(u => !string.IsNullOrEmpty(u)).Select(u => $"{BaseUrl}{u}"),
            BaseUrl);
    }

    private static void RequireSeries(string sourceSeriesId, JsonElement root)
    {
        var type = JsonRead.Property(root, "type");
        if (!string.Equals(type, "Series", StringComparison.Ordinal))
            throw new InvalidOperationException($"Dynasty Scans entry '{sourceSeriesId}' is a {type ?? "unknown type"}, not a Series");
    }

    private static DateTime? ReleasedOn(JsonElement tagging) =>
        JsonRead.Property(tagging, "released_on") is { } text &&
        DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : null;

    private static string? StatusTag(JsonElement root) =>
        JsonRead.Arr(root, "tags") is { } tags
            ? tags.EnumerateArray()
                .Where(t => string.Equals(JsonRead.Property(t, "type"), "Status", StringComparison.Ordinal))
                .Select(t => JsonRead.Property(t, "name"))
                .FirstOrDefault()
            : null;
}
