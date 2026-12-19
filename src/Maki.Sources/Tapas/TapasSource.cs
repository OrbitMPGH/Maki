namespace Maki.Sources.Tapas;

public partial class TapasSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-tapas";

    private const int EpisodePageSize = 20;
    private const int MaxEpisodePages = 200;

    public string Name => "tapas";
    public string DisplayName => "Tapas";
    public string BaseUrl => "https://tapas.io";
    public SourceCapabilities Capabilities => SourceCapabilities.ListsLockedChapters;
    public SourceKind Kind => SourceKind.Official;
    public SourceContent Content => SourceContent.Webtoon;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public async ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true);
        if (tail is null || !url.AbsolutePath.StartsWith("/series/", StringComparison.OrdinalIgnoreCase)) return null;
        if (IsNumeric(tail)) return tail;

        try
        {
            var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync($"series/{Uri.EscapeDataString(tail)}/info", ct), ct);
            var id = doc.QuerySelector("meta[content^='tapastic://series/']")?.GetAttribute("content")?["tapastic://series/".Length..].Split('/')[0];
            return id is not null && IsNumeric(id) ? id : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync($"search?q={Uri.EscapeDataString(title.Trim())}&t=COMICS", ct), ct);
        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in doc.QuerySelectorAll("li.search-item-wrap"))
        {
            var link = item.QuerySelector(".title-section .title a[data-series-id]");
            var id = link?.GetAttribute("data-series-id");
            if (link is null || id is null || !IsNumeric(id) || !seen.Add(id)) continue;

            var authors = string.Join(", ", item.QuerySelectorAll(".sub-title a").Select(a => a.TextContent.Trim()).Where(a => a.Length > 0));
            results.Add(new SourceSeriesResult(
                id, link.TextContent.Trim(), SeriesUrl(id),
                item.QuerySelector(".item-thumb-wrap img")?.GetAttribute("src"),
                item.QuerySelector(".desc")?.TextContent.Trim(),
                Author: authors.Length > 0 ? authors : null));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        RequireNumeric(sourceSeriesId, "series");
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync($"series/{sourceSeriesId}/info", ct), ct);
        var title = SourceHelp.Text(doc.QuerySelector(".info__right .title"))
            ?? throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/info has no title");

        var schedule = doc.QuerySelectorAll(".schedule-label").Select(s => s.TextContent.Trim()).ToList();
        var status = schedule.Any(s => s.Contains("completed", StringComparison.OrdinalIgnoreCase)) ? "Completed"
            : schedule.Any(s => s.Contains("updates", StringComparison.OrdinalIgnoreCase)) ? "Ongoing"
            : null;
        return new SourceSeriesDetail(
            sourceSeriesId, title, SeriesUrl(sourceSeriesId),
            doc.QuerySelector(".thumb.js-thumbnail img")?.GetAttribute("src"),
            doc.QuerySelector(".description__body")?.TextContent.Trim(),
            status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        RequireNumeric(sourceSeriesId, "series");
        var episodes = new List<Episode>();
        for (var page = 1; ; page++)
        {
            if (page > MaxEpisodePages)
                throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/episodes still had more pages after {MaxEpisodePages}");

            var root = await JsonRead.GetAsync(Client, $"series/{sourceSeriesId}/episodes?page={page}&sort=OLDEST&max_limit={EpisodePageSize}", ct);
            if (JsonRead.Obj(root, "data") is not { } data || JsonRead.Arr(data, "episodes") is not { } rows)
                throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/episodes has no episode array");

            if (JsonRead.Obj(data, "pagination") is not { } pagination || JsonRead.Bool(pagination, "has_next") is not { } hasNext)
                throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/episodes page {page} has no pagination");

            foreach (var row in rows.EnumerateArray())
                if (EpisodeOf(row) is { } ep) episodes.Add(ep);

            if (!hasNext) break;
        }

        return SourceChapterList.Normalize(Chapters(sourceSeriesId, episodes));
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        RequireNumeric(chapter.SourceChapterId, "episode");
        var path = $"episode/{chapter.SourceChapterId}";
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync(path, ct), ct);

        // Check paywall before reading panels: locked episodes can still render preview images.
        if (doc.QuerySelector(".viewer__filter, .viewer--filtered") is not null)
            throw new ChapterLockedException($"Tapas episode {chapter.SourceChapterId} is paid or waiting to unlock");

        var article = doc.QuerySelector("article.viewer__body")
            ?? throw new InvalidOperationException($"Tapas {path} has no episode viewer");
        var urls = article.QuerySelectorAll("img.content__img").Select(ImageUrl).Where(u => u is not null).Select(u => u!);
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    private sealed record Episode(string Id, string? Title, int Scene, DateTime? Published, bool Locked);

    private static Episode? EpisodeOf(JsonElement row)
    {
        var id = JsonRead.Property(row, "id");
        if (id is null || !IsNumeric(id) || id == "0" || JsonRead.Bool(row, "scheduled") == true || JsonRead.Bool(row, "book") == true)
            return null;

        var title = JsonRead.Property(row, "title", "escape_title")?.Trim();
        var scene = JsonRead.Int(row, "scene") ?? 0;
        var published = JsonRead.Date(row, "publish_date");
        var open = JsonRead.Bool(row, "free") == true || JsonRead.Bool(row, "unlocked") == true || JsonRead.Bool(row, "free_access") == true;
        return new Episode(id, string.IsNullOrEmpty(title) ? null : WebUtility.HtmlDecode(title), scene, published, !open);
    }

    // Use title numbers when the first non-extra episode carries one; otherwise count from its scene number.
    private List<SourceChapter> Chapters(string sourceSeriesId, List<Episode> episodes)
    {
        var fromTitles = EpisodeTitles.Numbers(episodes.Select(e => e.Title ?? string.Empty).ToList());
        var lead = episodes.FindIndex(e => !IsExtra(e.Title));
        var useTitles = lead < 0 || fromTitles[lead].Number is not null;
        var leadScene = lead < 0 ? 0 : episodes[lead].Scene;

        var rows = episodes.Select((e, i) => useTitles
                ? (fromTitles[i].Number, Volume: fromTitles[i].Season, Title: e.Title ?? string.Empty)
                : (Number: i >= lead && leadScene > 0 && e.Scene >= leadScene ? e.Scene - leadScene + 1 : (decimal?)null,
                    Volume: (int?)null, Title: e.Title ?? string.Empty))
            .ToList();
        var titles = EpisodeTitles.DistinctUnnumbered(rows);

        return episodes.Select((e, i) => new SourceChapter(
            Name, sourceSeriesId, e.Id,
            e.Title ?? e.Scene.ToString(CultureInfo.InvariantCulture),
            rows[i].Number, rows[i].Volume, e.Title is null ? null : titles[i],
            "en", e.Published, $"{BaseUrl}/episode/{e.Id}", Locked: e.Locked)).ToList();
    }

    private static bool IsExtra(string? title) =>
        title is not null && ExtraTitle().IsMatch(title) && ChapterNumberParser.Parse(title).NumberWithPart is null;

    [GeneratedRegex(@"\b(?:prologue|teaser|trailer|preview|intro|introduction|announcement|notice|hiatus|q\s*&\s*a)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ExtraTitle();

    private static bool IsNumeric(string value) => value.Length is > 0 and <= 18 && value.All(char.IsAsciiDigit);

    private static void RequireNumeric(string id, string what)
    {
        if (!IsNumeric(id)) throw new ArgumentException($"Tapas {what} id must be numeric, got '{id}'");
    }

    private static string? ImageUrl(IElement img) =>
        (SourceHelp.Attr(img, "data-src") ?? SourceHelp.Attr(img, "src")) is { } url
        && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? url : null;

    private string SeriesUrl(string id) => $"{BaseUrl}/series/{id}/info";
}
