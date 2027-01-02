using System.Text.Json;
using AngleSharp.Dom;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Mangakakalot;

/// <summary>
/// MangaKakalot scraper, at www.mangagoku.com since the end of 2026 (mangakakalot.gg before). The pages
/// are server-rendered and go through <see cref="IHtmlFetcher"/>, since the site sits behind Cloudflare
/// and the old address answers a plain client with a challenge. The chapter list comes from
/// <c>/api/manga/{slug}/chapters</c>. Series id is the slug from <c>/manga/{slug}</c>, which the move
/// did not change.
/// </summary>
public class MangakakalotSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("mangakakalot");

    public string Name => "mangakakalot";
    public string DisplayName => "MangaKakalot";
    /// <summary>The date is the chapter's <c>updated_at</c>, not when it came out.</summary>
    public bool ReleaseDatesAreReliable => false;
    public string BaseUrl => "https://www.mangagoku.com";
    public SourceCapabilities Capabilities => SourceCapabilities.NeedsFlareSolverr;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;

    /// <summary>Both covers and page images are served from this CDN, and it 403s a missing Referer.</summary>
    public IReadOnlyList<string> CoverHosts => ["2xstorage.com"];

    /// <summary>Stops an offset walk that never sets has_more=false from looping forever.</summary>
    private const int MaxChapterPages = 100;

    /// <summary>Earlier addresses of the same site, whose links carry the same slugs.</summary>
    private static readonly string[] FormerBaseUrls = ["https://www.mangakakalot.gg", "https://www.mangakakalove.com"];

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        FormerBaseUrls.Prepend(BaseUrl)
            .Select(site => SourceUrl.PathTail(url, site, "/manga/", firstSegmentOnly: true))
            .FirstOrDefault(slug => slug is not null);

    // ── Search ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return [];
        }

        var doc = await _fetcher.GetDocumentAsync(
            $"{BaseUrl}/search?q={Uri.EscapeDataString(title.Trim())}&page=1", ct);

        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in doc.QuerySelectorAll("div.group h3 a[href]"))
        {
            var seriesId = SeriesIdFromHref(link.GetAttribute("href")!);
            if (seriesId is null || !seen.Add(seriesId))
            {
                continue;
            }

            var cover = link.Closest("div.group")?.AttrOf("img", "src");
            results.Add(new SourceSeriesResult(
                seriesId, link.TextContent.Trim(), $"{BaseUrl}/manga/{seriesId}", cover));
        }

        return results;
    }

    // ── Series detail ─────────────────────────────────────────────────

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await _fetcher.GetDocumentAsync($"{BaseUrl}/manga/{seriesId}", ct);

        var title = doc.TextOf("h1");
        var cover = doc.AttrOf("meta[property='og:image']", "content");

        // The info rows are a label span and a value span with styling classes only.
        string? Info(string label) => doc.QuerySelectorAll("span")
            .FirstOrDefault(span => span.TextContent.Trim().Equals(label, StringComparison.OrdinalIgnoreCase))
            ?.NextElementSibling?.TextContent;

        var statusText = Info("Status");

        var status = statusText switch
        {
            not null when statusText.Contains("Ongoing", StringComparison.OrdinalIgnoreCase) => "Ongoing",
            not null when statusText.Contains("Completed", StringComparison.OrdinalIgnoreCase) => "Completed",
            _ => null
        };

        return new SourceSeriesDetail(
            seriesId,
            string.IsNullOrEmpty(title) ? seriesId : title,
            $"{BaseUrl}/manga/{seriesId}",
            cover,
            doc.TextOf(".prose-summary") is { Length: > 0 } summary ? summary : null,
            status,
            SourceCredits.Of(SourceCredits.Split(Info("Author"))));
    }

    // ── Chapters ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(sourceSeriesId);
        var chapters = new List<SourceChapter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var offset = 0;

        // limit=-1 answers every chapter at once and carries no has_more. The walk only goes on if the
        // site starts capping that and says so.
        for (var page = 0; ; page++)
        {
            var url = $"{BaseUrl}/api/manga/{seriesId}/chapters?limit=-1" + (offset > 0 ? $"&offset={offset}" : string.Empty);
            var body = await _fetcher.GetHtmlAsync(url, ct);
            var root = JsonRead.ParseOrThrow(await PreUnwrap.UnwrapAsync(body, url, ct), url, received: body);

            // A listing is taken as complete, so an error body must not read as a series without chapters.
            if (!root.IsTrue("success") || !root.TryGetProperty("data", out var data) ||
                !data.TryGetArray("chapters", out var list))
            {
                throw BodyText.Unexpected(url, body);
            }

            var newOnPage = 0;
            foreach (var entry in list.EnumerateArray())
            {
                offset++;
                if (ToChapter(seriesId, entry) is { } chapter && seen.Add(chapter.SourceChapterId))
                {
                    chapters.Add(chapter);
                    newOnPage++;
                }
            }

            if (!data.TryGetProperty("pagination", out var pagination) || !pagination.IsTrue("has_more"))
            {
                break;
            }

            // Stopping early would drop every later chapter's link.
            if (newOnPage == 0 || page + 1 >= MaxChapterPages)
            {
                throw new InvalidOperationException(
                    $"MangaKakalot chapters of {seriesId} still had more after {chapters.Count}");
            }
        }

        // The API lists newest first.
        return SourceChapterList.Normalize(chapters);
    }

    private SourceChapter? ToChapter(string seriesId, JsonElement entry)
    {
        var slug = entry.GetString("chapter_slug");
        if (string.IsNullOrEmpty(slug))
        {
            return null;
        }

        var label = entry.GetString("chapter_name");
        var parsed = ChapterNumberParser.Parse(label);

        // chapter_num is authoritative when present (it survives titles the parser can't read);
        // it is a JSON number and can be fractional for .5 chapters.
        decimal? number = entry.TryGetProperty("chapter_num", out var num) && num.ValueKind == JsonValueKind.Number
            ? num.GetDecimal()
            : parsed.Number;

        DateTime? releaseDate = entry.UtcDateOrNull("updated_at");

        // A null Number is deduped by title downstream (ChapterIdentity), so it must never carry
        // a null Title too, or two different specials read as one chapter.
        var chapterTitle = number is null ? label : null;
        number ??= ChapterNumberParser.FromSlug(slug);

        return new SourceChapter(
            Name,
            seriesId,
            slug,
            label,
            number,
            parsed.Volume,
            chapterTitle,
            Language: "en",
            releaseDate,
            Url: $"{BaseUrl}/manga/{seriesId}/{slug}");
    }

    // ── Page images ───────────────────────────────────────────────────

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(chapter.SourceSeriesId);
        var doc = await _fetcher.GetDocumentAsync(
            $"{BaseUrl}/manga/{seriesId}/{chapter.SourceChapterId}", ct);

        // The CDN 403s a request with no Referer, so the header rides along to the downloader.
        var pages = doc.QuerySelectorAll("div[data-page] > img")
            .Select(img => img.GetAttribute("src"))
            .ToPageRequests(BaseUrl);

        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"No page images found for Mangakakalot chapter {chapter.SourceChapterId}");
        }

        return new ChapterPages(pages);
    }

    /// <summary>Accepts a bare slug or a full series URL, since older mappings stored the URL.</summary>
    private static string NormalizeSeriesId(string id)
    {
        if (!id.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return id.Trim('/');
        }

        return Uri.TryCreate(id, UriKind.Absolute, out var uri)
            ? SeriesIdFromHref(uri.AbsolutePath) ?? id
            : id;
    }

    /// <summary>Pulls "{slug}" out of a "/manga/{slug}" href, absolute or relative.</summary>
    private static string? SeriesIdFromHref(string href) => UrlText.PathAfter(href, "/manga/")?.Split('/')[0];
}
