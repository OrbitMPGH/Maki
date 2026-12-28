using System.Text.RegularExpressions;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.TCBScans;

/// <summary>
/// TCB Scans scraper — a small, fast scanlation group for major Shonen Jump titles
/// (One Piece, Jujutsu Kaisen, My Hero Academia, Chainsaw Man…). Plain HTML, no
/// Cloudflare. It has no search endpoint, so we match against its full /projects
/// catalog, which is small enough to fetch and cache. Series/chapter ids are the
/// "{numericId}/{slug}" tails of /mangas/ and /chapters/ URLs.
/// </summary>
public partial class TCBScansSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-tcbscans";

    [GeneratedRegex(@"/mangas/(\d+/[^""']+)")]
    private static partial Regex MangaUrl();

    [GeneratedRegex(@"/chapters/(\d+/[^""']+)")]
    private static partial Regex ChapterUrl();

    private readonly SourceCatalog _catalog = new(TimeSpan.FromMinutes(10));

    public string Name => "tcbscans";
    public string DisplayName => "TCB Scans";
    public string BaseUrl => DefaultBaseUrl(Environment.GetEnvironmentVariable("MAKI_SOURCE_TCBSCANS_BASEURL"));

    public static string DefaultBaseUrl(string? overrideUrl) =>
        string.IsNullOrWhiteSpace(overrideUrl) ? "https://tcbonepiecechapters.com" : overrideUrl.TrimEnd('/');
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public IReadOnlyList<string> CoverHosts => ["onepiecechapters.com"];
    public SourceKind Kind => SourceKind.Scanlator;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        // https://tcbonepiecechapters.com/mangas/{id}/{slug} — the id spans both segments
        SourceUrl.PathTail(url, BaseUrl, "/mangas/");

    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        _catalog.SearchAsync(title, FetchCatalogAsync, ct);

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"mangas/{sourceSeriesId}", ct);
        var title = doc.TextOf("div.order-1 h1, h1") ?? sourceSeriesId;
        var description = doc.TextOf("div.order-1 p");
        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/mangas/{sourceSeriesId}", doc.AttrOf("div.order-1 img", "src"), description);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"mangas/{sourceSeriesId}", ct);

        var chapters = new List<SourceChapter>();
        foreach (var link in doc.QuerySelectorAll("a[href*='/chapters/']"))
        {
            var match = ChapterUrl().Match(link.GetAttribute("href") ?? string.Empty);
            if (!match.Success)
            {
                continue;
            }

            var chapterId = match.Groups[1].Value; // "7991/one-piece-chapter-1187"
            var label = link.TextContent.Trim();
            var parsed = ChapterNumberParser.Parse(label);

            // A null Number is deduped by title downstream (ChapterIdentity), so it must never
            // carry a null Title too, or two different specials read as one chapter. That title is
            // the row's whole text, since changing it would make the same special a new chapter.
            var title = parsed.Number is null ? label : null;

            // "One Piece  Chapter 1203" on one line, the chapter's own title under it.
            if (link.TextOf("div.font-bold") is { } heading && ChapterNumberParser.Parse(heading) is { Number: not null } headed)
            {
                (label, parsed) = (heading, headed);
                title = link.TextOf("div.text-gray-500") is { Length: > 0 } subtitle ? subtitle : null;
            }

            parsed = parsed.OrSlugNumber(chapterId);

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                chapterId,
                label,
                parsed.Number,
                parsed.Volume,
                title,
                Language: "en", // TCB is English-only
                ReleaseDate: null,
                Url: $"{BaseUrl}/chapters/{chapterId}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"chapters/{chapter.SourceChapterId}", ct);

        // Page images carry the fixed-ratio-content class; the site logo does not.
        var pages = doc.QuerySelectorAll("img.fixed-ratio-content")
            .Select(img => img.GetAttribute("src") ?? img.GetAttribute("data-src"))
            .Where(src => src is not null && src.StartsWith("http", StringComparison.Ordinal))
            .ToPageRequests(BaseUrl);

        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"No page images found for TCB Scans chapter {chapter.SourceChapterId}");
        }

        return new ChapterPages(pages);
    }

    private async Task<List<SourceSeriesResult>> FetchCatalogAsync(CancellationToken ct)
    {
        var doc = await Client.GetDocumentAsync("projects", ct);
        var catalog = new List<SourceSeriesResult>();
        var seen = new HashSet<string>();

        // Each card links its series twice: once around the cover, once around the title.
        var covers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var link in doc.QuerySelectorAll("a[href*='/mangas/']"))
        {
            var match = MangaUrl().Match(link.GetAttribute("href") ?? string.Empty);
            if (match.Success && link.AttrOf("img", "src") is { Length: > 0 } cover)
            {
                covers.TryAdd(match.Groups[1].Value, cover);
            }
        }

        foreach (var link in doc.QuerySelectorAll("a[href*='/mangas/']"))
        {
            var match = MangaUrl().Match(link.GetAttribute("href") ?? string.Empty);
            if (!match.Success)
            {
                continue;
            }

            var seriesId = match.Groups[1].Value; // "5/one-piece"
            var title = link.TextContent.Trim();
            if (string.IsNullOrEmpty(title) || !seen.Add(seriesId))
            {
                continue;
            }

            catalog.Add(new SourceSeriesResult(
                seriesId, title, $"{BaseUrl}/mangas/{seriesId}", covers.GetValueOrDefault(seriesId)));
        }

        if (catalog.Count == 0)
        {
            throw new InvalidOperationException("TCB Scans's catalog page listed no series");
        }

        return catalog;
    }
}
