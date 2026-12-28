using System.Net;
using System.Text.RegularExpressions;
using AngleSharp.Html.Dom;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaKatana;

/// <summary>
/// MangaKatana scraper — SSR-rendered, no Cloudflare. Page images are in an inline
/// script array rather than img tags, so we extract them with a regex.
/// </summary>
public partial class MangaKatanaSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-mangakatana";

    public string Name => "mangakatana";
    public string DisplayName => "MangaKatana";
    public string BaseUrl => "https://mangakatana.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    internal TimeSpan EmptyPageDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// The site now and then answers 200 with an empty body, which would read as no results or as a series
    /// with no chapters. Such an answer is asked for again twice, then it is an error. The document is null
    /// for a 404.
    /// </summary>
    private async Task<(IHtmlDocument? Doc, Uri? Url)> GetPageAsync(string path, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var response = await Client.GetAsync(path, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (null, null);
            }

            response.EnsureSuccessStatusCode();
            var doc = await HtmlRead.ParseAsync(await response.Content.ReadAsStringAsync(ct), ct);
            if (doc.Body?.ChildElementCount > 0)
            {
                return (doc, response.RequestMessage?.RequestUri);
            }

            if (attempt == 3)
            {
                throw new InvalidOperationException($"MangaKatana answered {path} with an empty page {attempt} times");
            }

            await Task.Delay(EmptyPageDelay * attempt, ct);
        }
    }

    private async Task<IHtmlDocument> GetDocumentAsync(string path, CancellationToken ct) =>
        (await GetPageAsync(path, ct)).Doc
        ?? throw new HttpRequestException($"MangaKatana has no page {path}", null, HttpStatusCode.NotFound);

    /// <summary>
    /// Normalizes a series ID that may be a full URL (from older/broken search results)
    /// or a clean "{slug}.{id}" value.
    /// </summary>
    private static string NormalizeSeriesId(string id)
    {
        if (!id.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            return id;
        }

        if (Uri.TryCreate(id, UriKind.Absolute, out var uri))
        {
            var path = uri.AbsolutePath.TrimStart('/');
            if (path.StartsWith("manga/", StringComparison.Ordinal))
            {
                return path["manga/".Length..];
            }

            return path;
        }

        return id;
    }

    public string? ResolveSeriesIdFromUrl(Uri url) => UrlText.OnlySegmentAfter(url, BaseUrl, "/manga/");

    // ── Search ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var encodedTitle = Uri.EscapeDataString(title);
        var (doc, finalUrl) = await GetPageAsync($"page/1?search={encodedTitle}&search_by=book_name", ct);

        // A search that matches nothing 404s instead of serving an empty result page.
        if (doc is null)
        {
            return [];
        }

        // A search that matches exactly one title redirects to that series page, so there
        // is no result list to read — build the single hit out of the detail page instead.
        if (finalUrl is not null && ResolveSeriesIdFromUrl(finalUrl) is { } redirectedId)
        {
            var redirectedTitle = doc.TextOf("h1.heading") ?? title;
            var redirectedCover = doc.AttrOf("div.media div.cover img", "src");
            return [new SourceSeriesResult(redirectedId, redirectedTitle, finalUrl.ToString(), redirectedCover)];
        }

        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in doc.QuerySelectorAll("div#book_list > div.item"))
        {
            var link = item.QuerySelector("div.text > h3 > a");
            if (link is null)
            {
                continue;
            }

            var href = link.GetAttribute("href");
            // Search results return full URLs — extract just "/manga/{slug}.{id}".
            if (UrlText.ResolveHref(BaseUrl, href) is not { } hrefUri)
            {
                continue;
            }

            var path = hrefUri.AbsolutePath.TrimStart('/');
            var seriesId = path.StartsWith("manga/", StringComparison.Ordinal)
                ? path["manga/".Length..]
                : path;

            if (!seen.Add(seriesId))
            {
                continue;
            }
            var titleText = link.HasChildNodes ? link.FirstChild!.TextContent.Trim() : link.TextContent.Trim();
            var cover = item.AttrOf("img", "src");

            results.Add(new SourceSeriesResult(seriesId, titleText, hrefUri.AbsoluteUri, cover));
        }

        return results;
    }

    // ── Series detail ─────────────────────────────────────────────────

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        sourceSeriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await GetDocumentAsync($"manga/{sourceSeriesId}", ct);

        var title = doc.TextOf("h1.heading") ?? sourceSeriesId;
        var description = doc.TextOf(".summary > p");
        var cover = doc.AttrOf("div.media div.cover img", "src");

        var statusText = doc.TextOf(".value.status");
        var status = statusText switch
        {
            not null when statusText.Contains("Ongoing", StringComparison.OrdinalIgnoreCase) => "Ongoing",
            not null when statusText.Contains("Completed", StringComparison.OrdinalIgnoreCase) => "Completed",
            _ => null
        };

        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/manga/{sourceSeriesId}", cover, description, status);
    }

    // ── Chapters ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        sourceSeriesId = NormalizeSeriesId(sourceSeriesId);
        var doc = await GetDocumentAsync($"manga/{sourceSeriesId}", ct);

        var chapters = new List<SourceChapter>();
        foreach (var row in doc.QuerySelectorAll("tr:has(.chapter)"))
        {
            var link = row.QuerySelector("a");
            if (link is null)
            {
                continue;
            }

            var href = link.GetAttribute("href");
            if (string.IsNullOrWhiteSpace(href))
            {
                continue;
            }

            // Chapter id is the c{number} part of the URL.
            var beforeC = href.LastIndexOf("/c", StringComparison.Ordinal);
            var chapterId = beforeC >= 0 ? href[(beforeC + 1)..] : href;

            var label = link.TextContent.Trim();
            var parsed = ChapterNumberParser.Parse(label);
            var title = parsed.Number is null && label.Length > 0 ? label : null;
            parsed = parsed.OrSlugNumber(href);

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                chapterId,
                label,
                parsed.Number,
                parsed.Volume,
                title,
                Language: "en",
                UtcDate.ParseExact(row.TextOf(".update_time"), "MMM-dd-yyyy"),
                Url: href));
        }

        // Site lists newest first.
        return SourceChapterList.Normalize(chapters);
    }

    // ── Page images ───────────────────────────────────────────────────

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var seriesId = NormalizeSeriesId(chapter.SourceSeriesId);
        var pageUrl = $"manga/{seriesId}/{chapter.SourceChapterId}";
        var doc = await GetDocumentAsync(pageUrl, ct);

        var imageScript = doc.QuerySelectorAll("script")
            .FirstOrDefault(s => s.TextContent.Contains("data-src"))
            ?.TextContent;

        if (imageScript is null)
        {
            throw new InvalidOperationException($"No image script on {pageUrl}");
        }

        // Find the JS array name that holds image URLs.
        // Pattern: data-src['"],\s*(\w+)  — the array variable name follows "data-src".
        var arrayNameMatch = ArrayNameRegex().Match(imageScript);
        if (!arrayNameMatch.Success)
        {
            throw new InvalidOperationException($"No image array name in the script on {pageUrl}");
        }

        var arrayName = arrayNameMatch.Groups[1].Value;

        // Extract the array contents: var {name}=['url1','url2',...]
        var arrayMatch = ArrayDeclarationRegex().Matches(imageScript)
            .FirstOrDefault(m => m.Groups[1].Value == arrayName);
        if (arrayMatch is null)
        {
            throw new InvalidOperationException($"No '{arrayName}' image array in the script on {pageUrl}");
        }

        var pages = ImageUrlRegex()
            .Matches(arrayMatch.Groups[2].Value)
            .Select(m => m.Groups[1].Value)
            .ToPageRequests(BaseUrl);

        return new ChapterPages(pages);
    }

    [GeneratedRegex(@"data-src['""],\s*(\w+)")]
    private static partial Regex ArrayNameRegex();

    [GeneratedRegex(@"var\s+(\w+)\s*=\s*\[([^\]]*)]", RegexOptions.Singleline)]
    private static partial Regex ArrayDeclarationRegex();

    [GeneratedRegex(@"'([^']*)'")]
    private static partial Regex ImageUrlRegex();
}
