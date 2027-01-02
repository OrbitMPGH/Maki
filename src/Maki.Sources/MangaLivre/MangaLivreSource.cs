using System.Globalization;
using System.Text.RegularExpressions;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaLivre;

/// <summary>
/// Manga Livre scraper — Brazilian Portuguese, <c>mangalivre.to</c>. The dominant BR manga site
/// has moved domains repeatedly under DMCA pressure (previously <c>.tv</c>/<c>.one</c>/others);
/// this is the address live as of writing. Search is Madara's "load more" AJAX call, which unlike
/// <c>wp-manga-search-manga</c> answers with covers, but the rest of the theme is customized
/// — chapter lists are <c>div.chapter-box</c>, not Madara's usual <c>li.wp-manga-chapter</c>.
/// <para>
/// Chapter labels are Portuguese ("Capitulo 1190"), which <c>ChapterNumberParser</c>'s English
/// "ch"/"chapter" patterns don't recognize, so the chapter number is read off the URL slug
/// (<c>capitulo-1190</c>, or <c>capitulo-1189_1</c> for a ".1" sub-chapter) instead of the label.
/// Release dates are rendered in Portuguese ("22 de agosto de 2026") and parsed by hand against a
/// month-name table rather than via a Portuguese <see cref="CultureInfo"/>, so a date parse never
/// depends on which locale happens to be installed.
/// </para>
/// </summary>
public partial class MangaLivreSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-mangalivre";

    public string Name => "mangalivre";
    public string DisplayName => "Manga Livre";
    public string BaseUrl => "https://mangalivre.to";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["pt-BR"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    private const int SearchPageSize = 25;

    /// <summary>
    /// A series page without this comes from a cache at the site that can be months old and misses every
    /// chapter since.
    /// </summary>
    private const string Uncached = "?nocache=1";

    [GeneratedRegex(@"capitulo-(\d+)(?:_(\d+))?(.*)", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterSlugRegex();

    [GeneratedRegex(@"^\s*cap[ií]tulo\s*\d+(?:[.,_]\d+)?[\s\p{Pd}:]*", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterLabelPrefixRegex();

    private static readonly Dictionary<string, int> PortugueseMonths = new(StringComparer.OrdinalIgnoreCase)
    {
        ["janeiro"] = 1, ["fevereiro"] = 2, ["março"] = 3, ["abril"] = 4,
        ["maio"] = 5, ["junho"] = 6, ["julho"] = 7, ["agosto"] = 8,
        ["setembro"] = 9, ["outubro"] = 10, ["novembro"] = 11, ["dezembro"] = 12
    };

    [GeneratedRegex(@"^(\d{1,2})\s+de\s+(\p{L}+)\s+de\s+(\d{4})$", RegexOptions.IgnoreCase)]
    private static partial Regex PortugueseDateRegex();

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/manga/", firstSegmentOnly: true);

    // ── Search ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        using var response = await Client.PostAsync(
            "wp-admin/admin-ajax.php",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["action"] = "madara_load_more",
                ["page"] = "0",
                ["template"] = "madara-core/content/content-search",
                ["vars[s]"] = title,
                ["vars[paged]"] = "1",
                ["vars[template]"] = "search",
                ["vars[post_type]"] = "wp-manga",
                ["vars[post_status]"] = "publish",
                ["vars[posts_per_page]"] = SearchPageSize.ToString(CultureInfo.InvariantCulture)
            }),
            ct);
        response.EnsureSuccessStatusCode();

        var body = await response.Content.ReadAsStringAsync(ct);
        var doc = await HtmlRead.ParseAsync(body, ct);
        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in doc.QuerySelectorAll(".c-tabs-item__content"))
        {
            var link = card.QuerySelector(".post-title a[href]");
            var name = link?.TextContent.Trim();
            if (string.IsNullOrEmpty(name) || UrlText.ResolveHref(BaseUrl, link!.GetAttribute("href")) is not { } uri)
            {
                continue;
            }

            var seriesId = SourceUrl.PathTail(uri, BaseUrl, "/manga/", firstSegmentOnly: true);
            if (seriesId is null || !seen.Add(seriesId))
            {
                continue;
            }

            results.Add(new SourceSeriesResult(
                seriesId, name, uri.AbsoluteUri, card.AttrOf(".tab-thumb img", "src")?.Trim()));
        }

        // No match is a blank body. A challenge or error page has text of its own, as has WordPress' bare "0".
        if (results.Count == 0 && doc.QuerySelector(".c-tabs-item__content") is null &&
            !string.IsNullOrWhiteSpace(doc.Body?.TextContent))
        {
            throw BodyText.Unexpected("admin-ajax.php", body);
        }

        return results;
    }

    // ── Series detail ─────────────────────────────────────────────────

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"manga/{sourceSeriesId}/{Uncached}", ct);

        var title = doc.TextOf("div.post-title h1") ?? sourceSeriesId;
        var cover = doc.AttrOf("div.summary_image img", "src")?.Trim();
        // .summary__content carries the real synopsis in its first <p>, followed by the site's
        // own SEO filler paragraphs (cross-promo, "other things to follow" etc.) — only the first
        // paragraph is the actual description.
        var description = doc.TextOf("div.summary__content p");
        var status = StatusOf(doc);

        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/manga/{sourceSeriesId}/", cover, description, status,
            MadaraParser.ParseAuthors(doc));
    }

    private static string? StatusOf(AngleSharp.Dom.IDocument doc)
    {
        foreach (var item in doc.QuerySelectorAll("div.post-content_item"))
        {
            var label = item.TextOf(".summary-heading h5");
            if (!string.Equals(label, "Status", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = item.TextOf(".summary-content");
            return value switch
            {
                not null when value.Contains("Andamento", StringComparison.OrdinalIgnoreCase) => "Ongoing",
                not null when value.Contains("Conclu", StringComparison.OrdinalIgnoreCase) ||
                              value.Contains("Complet", StringComparison.OrdinalIgnoreCase) => "Completed",
                _ => value
            };
        }

        return null;
    }

    // ── Chapters ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"manga/{sourceSeriesId}/{Uncached}", ct);

        var chapters = new List<(SourceChapter Chapter, bool Suffixed)>();
        foreach (var box in doc.QuerySelectorAll("div.chapter-box"))
        {
            var link = box.QuerySelector("a");
            var href = link?.GetAttribute("href");
            if (href is null || !Uri.TryCreate(href, UriKind.Absolute, out var uri))
            {
                continue;
            }

            var chapterSlug = SourceUrl.PathTail(uri, BaseUrl, $"/manga/{sourceSeriesId}/", firstSegmentOnly: true);
            if (chapterSlug is null)
            {
                continue;
            }

            var slugMatch = ChapterSlugRegex().Match(chapterSlug);
            decimal? number = null;
            var suffixed = slugMatch.Success && slugMatch.Groups[3].Value.Any(char.IsLetter);
            if (slugMatch.Success)
            {
                number = slugMatch.Groups[2].Success
                    ? decimal.Parse($"{slugMatch.Groups[1].Value}.{slugMatch.Groups[2].Value}", CultureInfo.InvariantCulture)
                    : decimal.Parse(slugMatch.Groups[1].Value, CultureInfo.InvariantCulture);
            }

            var label = link!.TextContent.Trim();
            var dateText = box.TextOf(".chapter-date");
            var releaseDate = ParsePortugueseDate(dateText);

            // "Capítulo 218 - EXTRA": what follows the number is the chapter's title. A label that adds nothing
            // ("capitulo-12-v2", "Capitulo 12") is a second upload.
            var chapterTitle = number is null ? label : suffixed ? ChapterLabelPrefixRegex().Replace(label, "") : "";
            suffixed = suffixed && chapterTitle.Length > 0;

            chapters.Add((new SourceChapter(
                Name,
                sourceSeriesId,
                chapterSlug,
                label,
                number,
                Volume: null,
                Title: chapterTitle.Length > 0 ? chapterTitle : null,
                Language: "pt-BR",
                releaseDate,
                Url: href), suffixed));
        }

        // "capitulo-218-extra" is usually the only chapter 218. Beside a plain one it is a chapter of its
        // own, so it is listed by its label instead of being dropped as a copy.
        var plain = chapters.Where(c => !c.Suffixed).Select(c => c.Chapter.Number).ToHashSet();
        return SourceChapterList.Normalize(chapters.Select(c =>
            c.Suffixed && plain.Contains(c.Chapter.Number)
                ? c.Chapter with { Number = null, Title = c.Chapter.NumberRaw }
                : c.Chapter));
    }

    private static DateTime? ParsePortugueseDate(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var match = PortugueseDateRegex().Match(text);
        if (!match.Success || !PortugueseMonths.TryGetValue(match.Groups[2].Value, out var month))
        {
            return null;
        }

        var day = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        var year = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
        try
        {
            return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    // ── Page images ───────────────────────────────────────────────────

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"manga/{chapter.SourceSeriesId}/{chapter.SourceChapterId}/", ct);

        // Same-origin CDN (wp-content/uploads on this domain) — no special headers needed.
        var pages = doc.QuerySelectorAll("img.wp-manga-chapter-img")
            .Select(img => img.GetAttribute("src")?.Trim())
            .ToPageRequests();

        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"No page images found for Manga Livre chapter {chapter.SourceChapterId}");
        }

        return new ChapterPages(pages);
    }
}
