using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using Maki.Core.Http;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaWorld;

/// <summary>
/// MangaWorld scraper (Italian scanlations aggregator). Passive Cloudflare today (a plain client
/// gets 200, no cf-mitigated), so it doesn't declare NeedsFlareSolverr, but it is still built on
/// <see cref="IHtmlFetcher"/> so a future challenge falls back to FlareSolverr. Series id is
/// "{numericId}/{slug}" so URLs rebuild without a lookup; chapter id is the 24-hex id after "/read/".
/// </summary>
public partial class MangaWorldSource(IHtmlFetcher htmlFetcher) : ISource
{
    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("mangaworld");

    private static readonly CultureInfo ItalianCulture = CultureInfo.GetCultureInfo("it-IT");

    public string Name => "mangaworld";
    public string DisplayName => "MangaWorld";

    public string BaseUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_MANGAWORLD_BASEURL")?.TrimEnd('/') ?? "https://www.mangaworld.me";

    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public IReadOnlyList<string> SupportedLanguages => ["it"];

    [GeneratedRegex(@"capitolo\s*(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex CapitoloPattern();

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/manga/");
        return tail is not null && tail.Split('/').Length == 2 ? tail : null;
    }

    // ── Search ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var html = await _fetcher.GetHtmlAsync($"{BaseUrl}/archive?keyword={Uri.EscapeDataString(title)}", ct);
        EnsureNotCookieShell(html);
        var doc = await HtmlRead.ParseAsync(html, ct);

        var results = new List<SourceSeriesResult>();
        foreach (var entry in doc.QuerySelectorAll("div.archive-grid article.archive-card"))
        {
            var link = entry.QuerySelector("a.card-cover");
            var href = link?.GetAttribute("href");
            if (link is null || string.IsNullOrEmpty(href))
            {
                continue;
            }

            var seriesId = SeriesIdFromHref(href);
            if (seriesId is null)
            {
                continue;
            }

            var titleText = link.GetAttribute("title") ?? entry.TextOf("h3.card-title a");
            if (string.IsNullOrWhiteSpace(titleText))
            {
                continue;
            }

            var cover = entry.AttrOf("a.card-cover img", "src");
            var description = entry.TextOf("p.archive-plot");

            results.Add(new SourceSeriesResult(
                seriesId, titleText.Trim(), $"{BaseUrl}/manga/{seriesId}", cover,
                string.IsNullOrEmpty(description) ? null : description));
        }

        return results;
    }

    // ── Series detail ─────────────────────────────────────────────────

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var html = await _fetcher.GetHtmlAsync($"{BaseUrl}/manga/{sourceSeriesId}", ct);
        EnsureNotCookieShell(html);
        var doc = await HtmlRead.ParseAsync(html, ct);

        var title = doc.TextOf("h1.manga-title");
        var cover = doc.AttrOf("div.manga-cover img", "src");

        var statusText = doc.TextOf("dl.manga-facts a[href*='/archive?status=']");
        var status = MapStatus(statusText);

        var description = doc.TextOf("p.manga-plot");

        return new SourceSeriesDetail(
            sourceSeriesId,
            string.IsNullOrEmpty(title) ? sourceSeriesId : title,
            $"{BaseUrl}/manga/{sourceSeriesId}",
            cover,
            string.IsNullOrEmpty(description) ? null : description,
            status,
            SourceCredits.Of(SourceCredits.TextsOf(
                doc, "dl.manga-facts a[href*='/archive?author='], dl.manga-facts a[href*='/archive?artist=']")));
    }

    private static string? MapStatus(string? statusText) => statusText switch
    {
        "In corso" => "Ongoing",
        "Finito" => "Completed",
        _ => null
    };

    // ── Chapters ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var html = await _fetcher.GetHtmlAsync($"{BaseUrl}/manga/{sourceSeriesId}", ct);
        EnsureNotCookieShell(html);
        var doc = await HtmlRead.ParseAsync(html, ct);

        var chapters = new List<SourceChapter>();
        foreach (var row in doc.QuerySelectorAll("div.volume-list li.ch-row"))
        {
            var link = row.QuerySelector("a.ch");
            var href = link?.GetAttribute("href");
            var chapterId = href is null ? null : ChapterIdFromHref(href);
            if (chapterId is null)
            {
                continue;
            }

            var numberRaw = row.TextOf("span.ch-name");
            var volumeRaw = row.Closest("div.volume")?.TextOf("span.volume-name");

            var capitolo = CapitoloPattern().Match(numberRaw ?? string.Empty);
            var parsed = capitolo.Success
                ? ChapterNumberParser.Parse(capitolo.Groups[1].Value, volumeRaw)
                : ChapterNumberParser.Parse(numberRaw, volumeRaw);

            var dateText = row.TextOf("span.ch-date");
            var releaseDate = ParseItalianDate(dateText);

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                chapterId,
                numberRaw,
                parsed.Number,
                parsed.Volume,
                // Null-number chapters need a non-null title so ChapterIdentity can dedupe by it.
                Title: parsed.Number is null ? FallbackTitle(numberRaw, link, volumeRaw, chapterId) : null,
                Language: "it",
                releaseDate,
                Url: href));
        }

        // Site lists newest first; normalize to ascending and drop duplicates.
        return SourceChapterList.Normalize(chapters);
    }

    /// <summary>
    /// Title for a null-number chapter, always the site's own text: the span label ("Oneshot") when
    /// there is one, else the chapter anchor's text with the date stripped out, else the enclosing
    /// volume name, else the chapter id as a last resort for a chapter div bare of any text at all.
    /// </summary>
    private static string FallbackTitle(string? numberRaw, IElement? link, string? volumeRaw, string chapterId)
    {
        if (!string.IsNullOrEmpty(numberRaw))
        {
            return numberRaw;
        }

        var anchorText = AnchorTextWithoutDate(link);
        if (!string.IsNullOrEmpty(anchorText))
        {
            return anchorText;
        }

        return !string.IsNullOrEmpty(volumeRaw) ? volumeRaw : chapterId;
    }

    /// <summary>The chapter anchor's text with any "span.ch-date" descendant removed first.</summary>
    private static string? AnchorTextWithoutDate(IElement? link)
    {
        if (link is null)
        {
            return null;
        }

        var clone = (IElement)link.Clone(deep: true);
        foreach (var date in clone.QuerySelectorAll("span.ch-date").ToList())
        {
            date.Remove();
        }

        return clone.TextContent.Trim();
    }

    /// <summary>Italian long-form date, e.g. "25 Settembre 2026". Unparseable returns null.</summary>
    private static DateTime? ParseItalianDate(string? text) =>
        UtcDate.ParseExact(text, "dd MMMM yyyy", ItalianCulture);

    // ── Page images ───────────────────────────────────────────────────

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var url = $"{BaseUrl}/manga/{chapter.SourceSeriesId}/read/{chapter.SourceChapterId}?style=list";
        var html = await _fetcher.GetHtmlAsync(url, ct);
        EnsureNotCookieShell(html);
        var doc = await HtmlRead.ParseAsync(html, ct);

        var pages = doc.QuerySelectorAll("img.reader-page")
            .Select(img => img.GetAttribute("src"))
            .ToPageRequests(BaseUrl);

        if (pages.Count == 0)
        {
            throw new ChapterLockedException($"MangaWorld chapter {chapter.SourceChapterId} has no pages");
        }

        return new ChapterPages(pages);
    }

    /// <summary>Pulls "{id}/{slug}" out of a "/manga/{id}/{slug}" href, absolute or relative.</summary>
    private static string? SeriesIdFromHref(string href)
    {
        var segments = UrlText.PathAfter(href, "/manga/")?.Split('/');
        return segments is { Length: >= 2 } ? $"{segments[0]}/{segments[1]}" : null;
    }

    /// <summary>Pulls the 24-hex chapter id out of a "/read/{id}" href, dropping any query string.</summary>
    private static string? ChapterIdFromHref(string href)
    {
        const string marker = "/read/";
        var index = href.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var tail = href[(index + marker.Length)..].Trim('/');
        var id = tail.Split('/', '?')[0];
        return id.Length == 0 ? null : id;
    }

    /// <summary>
    /// A small page setting "document.cookie=MWCookie=..." and reloading, not served today but not
    /// recognised by ChallengeAwareFetcher's challenge detection either. Left unhandled it would read
    /// back as a normal 200 page with no chapters, silently stalling a monitored series, so a sync
    /// fails loudly instead.
    /// </summary>
    private static void EnsureNotCookieShell(string html)
    {
        if (html.Contains("MWCookie", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "MangaWorld served an MWCookie interstitial instead of the page");
        }
    }
}
