using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.WeebCentral;

/// <summary>
/// Weeb Central scraper. The site is HTMX-driven, so we hit the partial-HTML
/// endpoints directly (search/data, full-chapter-list, chapter images).
/// Series id is stored as "{ULID}/{slug}".
/// </summary>
public partial class WeebCentralSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("weebcentral");

    public string Name => "weebcentral";
    public string DisplayName => "Weeb Central";
    public string BaseUrl => "https://weebcentral.com";
    // Cloudflare is passive here (checked 2026-12-28); the fetcher still falls back to FlareSolverr.
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> CoverHosts => ["temp.compsci88.com"];

    private async Task<AngleSharp.Dom.IDocument> GetDocumentAsync(string path, CancellationToken ct) =>
        await HtmlRead.ParseAsync(await _fetcher.GetContentHtmlAsync($"{BaseUrl}/{path}", ct), ct);

    // The site renders every numbered entry as "<word> <number>", and the word is picked per series:
    // "Chapter 12", "Episode 12", "Plot 49", "Mischief 225". Nothing else in the listing carries the
    // number, so the trailing number is the chapter whatever the word is.
    [GeneratedRegex(@"\s(\d+(?:\.\d+)?)\s*$")]
    private static partial Regex TrailingNumberRegex();

    [GeneratedRegex(@"^\s*(?:s(?:eason\s*)?[0-9]{1,2}\s*-\s*)?(?:prologue|epilogue|extra|special|bonus|side\s*story|omake|afterword|notice|hiatus)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SideLabelRegex();

    internal static ParsedChapter ParseLabel(string label)
    {
        var parsed = ChapterNumberParser.Parse(label);
        if (parsed.Number is not null || parsed.Volume is not null)
        {
            return parsed;
        }

        // "Prologue 1" is not chapter 1. It stays unnumbered, under its label.
        if (SideLabelRegex().IsMatch(label))
        {
            return parsed;
        }

        var trailing = TrailingNumberRegex().Match(label);
        return trailing.Success
            ? new ParsedChapter(decimal.Parse(trailing.Groups[1].Value, CultureInfo.InvariantCulture), null, false)
            : parsed;
    }

    // The site's search finds nothing for a title written with these ("Re:Zero", "One-Piece").
    [GeneratedRegex(@"[\s!#:(),-]+")]
    private static partial Regex SearchSeparatorRegex();

    internal static string SearchText(string title) =>
        SearchSeparatorRegex().Replace(title, " ").Trim() is { Length: > 0 } text ? text : title;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(
            $"search/data?limit=32&offset=0&text={Uri.EscapeDataString(SearchText(title))}" +
            "&sort=Best%20Match&order=Ascending&official=Any&display_mode=Full%20Display",
            ct);

        // Each result renders two anchors for the same series: a card wrapper
        // (image + badges) and a clean title link (class "link"). Index covers
        // from the wrappers, take titles from the title links.
        var covers = new Dictionary<string, string>();
        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();

        foreach (var link in doc.QuerySelectorAll("a[href*='/series/']"))
        {
            var seriesId = IdAfter(link.GetAttribute("href")!, "/series/");
            var cover = link.AttrOf("img", "src");
            if (cover != null && !covers.ContainsKey(seriesId))
            {
                covers[seriesId] = cover;
            }
        }

        foreach (var link in doc.QuerySelectorAll("a.link[href*='/series/'], a.link-hover[href*='/series/']"))
        {
            var href = link.GetAttribute("href")!;
            var seriesId = IdAfter(href, "/series/");
            var name = link.TextContent.Trim();

            if (string.IsNullOrEmpty(name) || !seen.Add(seriesId))
            {
                continue;
            }

            results.Add(new SourceSeriesResult(seriesId, name, href, covers.GetValueOrDefault(seriesId)));
        }

        return results;
    }

    private static string IdAfter(string href, string marker) =>
        href[(href.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..];

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        // https://weebcentral.com/series/{id}/{slug} — the id spans both segments
        SourceUrl.PathTail(url, BaseUrl, "/series/");

    /// <summary>Search gives <c>{ULID}/{slug}</c>, a cross-reference the bare ULID; the ULID alone names the entry.</summary>
    public string CanonicalSeriesId(string sourceSeriesId) => sourceSeriesId.Split('/', 2)[0];

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync($"series/{sourceSeriesId}", ct);

        var title = doc.TextOf("h1") ?? sourceSeriesId;
        var description = doc.TextOf("li p.whitespace-pre-wrap, p.whitespace-pre-wrap");
        // Recommended series further down show covers too, so only one named after this series counts.
        var cover = doc.QuerySelectorAll("picture img[src]")
            .Select(img => img.GetAttribute("src"))
            .FirstOrDefault(src => src!.Contains(CanonicalSeriesId(sourceSeriesId), StringComparison.OrdinalIgnoreCase));
        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/series/{sourceSeriesId}", cover, description);
    }

    /// <summary>
    /// WeebCentral renders a row of tracker icons on the series page (AniList and MangaUpdates; it
    /// links no MyAnimeList entry). They are plain anchors, so the ids come out of the hrefs.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync($"series/{sourceSeriesId}", ct);

        // Read every outbound link on the page rather than the tracker row's own markup: the row is
        // styled with utility classes that change with the site's theme, while the hrefs it holds are
        // the only thing that has to stay put for the links to work at all.
        var links = doc.QuerySelectorAll("a[href]")
            .Select(a => a.GetAttribute("href"))
            .Where(href => href != null && href.StartsWith("http", StringComparison.OrdinalIgnoreCase));

        return SourceExternalIds.FromUrls(links);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var ulid = sourceSeriesId.Split('/')[0];
        var doc = await GetDocumentAsync($"series/{ulid}/full-chapter-list", ct);

        var chapters = new List<SourceChapter>();
        foreach (var link in doc.QuerySelectorAll("a[href*='/chapters/']"))
        {
            var href = link.GetAttribute("href")!;
            var chapterId = IdAfter(href, "/chapters/");

            var label = link.TextOf("span.grow > span")
                        ?? link.TextContent.Trim();
            var parsed = ParseLabel(label);

            // A null Number is deduped by title downstream (ChapterIdentity), so it must never
            // carry a null Title too, or two different specials read as one chapter.
            var title = parsed.Number is null ? label : null;

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                chapterId,
                label,
                parsed.Number,
                parsed.Volume,
                title,
                Language: "en",
                UtcDate.Parse(link.AttrOf("time", "datetime")),
                href));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await GetDocumentAsync(
            $"chapters/{chapter.SourceChapterId}/images?is_prev=False&current_page=1&reading_style=long_strip",
            ct);

        var pages = doc.QuerySelectorAll("img")
            .Select(img => img.GetAttribute("src"))
            .Where(src => src is not null && src.StartsWith("http", StringComparison.Ordinal))
            .ToPageRequests(BaseUrl);

        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"No page images found for WeebCentral chapter {chapter.SourceChapterId}");
        }

        return new ChapterPages(pages);
    }
}
