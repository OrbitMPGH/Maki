using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Maki.Core.Http;
using Maki.Core.Http.Proxy;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.BaoziManhua;

/// <summary>
/// Baozi Manhua (包子漫画), Simplified Chinese manhua on <c>cn.baozimh.com</c>, server-rendered AMP HTML
/// behind a proof-of-work page (<see cref="BaoziGatekeeper"/>).
/// <para>
/// A comic id from a search or a pasted URL may be an old alias or lack its canonical <c>_xxxxx</c>
/// suffix; <c>/comic/{id}</c> redirects to the canonical form, so series and chapter fetches read the id
/// back off the final URL.
/// </para>
/// <para>
/// A chapter is addressed as "{sectionSlot}_{chapterSlot}" (almost always section 0). Its pages come from
/// the app's reader on <c>appcn.baozimh.com</c>: the website's own reader answers with one placeholder
/// image that asks for the app. Cloudflare refuses some .NET clients there, which FlareSolverr then covers.
/// </para>
/// </summary>
public partial class BaoziManhuaSource(
    IHttpClientFactory httpClientFactory, IHtmlFetcher htmlFetcher, ISourceProxyResolver? proxies = null) : ISource
{
    public const string HttpClientName = "source-baozimanhua";

    /// <summary>Has to open every connection without resuming a TLS session: Cloudflare refuses a resumed one.</summary>
    public const string ReaderHttpClientName = "source-baozimanhua-reader";

    private const string ReaderUrl = "https://appcn.baozimh.com/baozimhapp/comic/chapter";

    private static readonly Dictionary<string, string> ReaderHeaders = new()
    {
        ["Referer"] = "https://cn.baozimh.com/",
        ["Accept"] = "text/html,application/xhtml+xml",
    };

    private readonly IHtmlFetcher _fetcher = htmlFetcher.For("baozimanhua");

    private readonly BaoziGatekeeper _reader = new(httpClientFactory, ReaderHttpClientName, "baozimanhua", "https://cn.baozimh.com/", proxies);

    private readonly BaoziGatekeeper _site = new(httpClientFactory, HttpClientName, "baozimanhua", "https://cn.baozimh.com/", proxies);

    /// <summary>Canonical ids by the alias a mapping stores.</summary>
    private readonly ConcurrentDictionary<string, string> _canonicalIds = new(StringComparer.Ordinal);

    public string Name => "baozimanhua";
    public string DisplayName => "Baozi Manhua";
    public string BaseUrl => "https://cn.baozimh.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manhua;
    public IReadOnlyList<string> SupportedLanguages => ["zh-Hans"];

    /// <summary>Covers and page images are served off sibling CDN hosts, not this one.</summary>
    public IReadOnlyList<string> CoverHosts => ["baozimh.com", "bzcdn.net"];

    [GeneratedRegex(@"section_slot=(\d+).*chapter_slot=(\d+)")]
    private static partial Regex SlotRegex();

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/comic/", firstSegmentOnly: true);

    // ── Search ────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var (html, _) = await _site.GetAsync($"search?q={Uri.EscapeDataString(title)}", ct);
        var doc = await HtmlRead.ParseAsync(html, ct);
        if (doc.QuerySelector(".classify-items") is not { } list)
        {
            throw new InvalidOperationException("Baozi Manhua's search page has no result list");
        }

        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var link in list.QuerySelectorAll("div.comics-card a.comics-card__poster"))
        {
            var seriesId = Uri.TryCreate(new Uri(BaseUrl), link.GetAttribute("href"), out var seriesUri)
                ? SourceUrl.PathTail(seriesUri, BaseUrl, "/comic/", firstSegmentOnly: true)
                : null;
            var name = link.GetAttribute("title");
            if (seriesId is null || string.IsNullOrEmpty(name) || !seen.Add(seriesId))
            {
                continue;
            }

            results.Add(new SourceSeriesResult(seriesId, name, $"{BaseUrl}/comic/{seriesId}", link.AttrOf("amp-img", "src")));
        }

        return results;
    }

    // ── Series detail ─────────────────────────────────────────────────

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var (doc, canonicalId) = await GetSeriesDocAsync(sourceSeriesId, ct);

        var title = doc.TextOf("h1.comics-detail__title") ?? canonicalId;
        var description = doc.TextOf("p.comics-detail__desc");
        var cover = doc.AttrOf("meta[name='og:image']", "content");
        var statusText = doc.AttrOf("meta[name='og:novel:status']", "content");
        var status = statusText switch
        {
            "连载中" => "Ongoing",
            "已完结" => "Completed",
            _ => statusText
        };

        return new SourceSeriesDetail(canonicalId, title, $"{BaseUrl}/comic/{canonicalId}", cover, description, status);
    }

    // ── Chapters ──────────────────────────────────────────────────────

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var (doc, canonicalId) = await GetSeriesDocAsync(sourceSeriesId, ct);

        var chapters = new List<SourceChapter>();
        foreach (var link in doc.QuerySelectorAll("a.comics-chapters__item"))
        {
            var href = link.GetAttribute("href");
            var match = href is null ? null : SlotRegex().Match(href);
            if (match is not { Success: true })
            {
                continue;
            }

            var section = match.Groups[1].Value;
            var slot = match.Groups[2].Value;
            var label = link.TextContent.Trim();

            // chapter_slot is zero-based and one lower than the site's own displayed chapter
            // number, so the number has to come from the label ("第1186话 ...") instead.
            var number = CjkChapterNumber.Chapter(label);

            chapters.Add(new SourceChapter(
                Name,
                canonicalId,
                $"{section}_{slot}",
                label,
                number,
                Volume: null,
                Title: number is null ? label : null,
                Language: "zh-Hans",
                ReleaseDate: null,
                Url: $"{BaseUrl}/user/page_direct?comic_id={canonicalId}&section_slot={section}&chapter_slot={slot}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    // ── Page images ───────────────────────────────────────────────────

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var parts = chapter.SourceChapterId.Split('_', 2);
        if (parts.Length != 2)
        {
            throw new InvalidOperationException($"Unrecognised Baozi chapter id '{chapter.SourceChapterId}'");
        }

        var seriesId = await CanonicalIdAsync(chapter.SourceSeriesId, ct);
        var doc = await HtmlRead.ParseAsync(await ReadChapterAsync($"{ReaderUrl}/{seriesId}/{parts[0]}_{parts[1]}.html", ct), ct);

        // The strip also holds the app's own adverts.
        var pages = doc.QuerySelectorAll(".comic-contain img[data-src]:not([class*='bzmh-ad'])")
            .Select(img => PageImage(img.GetAttribute("data-src")))
            .ToPageRequests();
        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"Baozi Manhua's reader shows no pages for {seriesId} chapter {chapter.SourceChapterId}");
        }

        return new ChapterPages(pages);
    }

    private async Task<string> ReadChapterAsync(string url, CancellationToken ct)
    {
        try
        {
            return (await _reader.GetAsync(url, ct)).Html;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            return await _fetcher.FetchAsync(new HtmlFetchRequest(url, Headers: ReaderHeaders), ct);
        }
    }

    private static readonly string[] ImageHosts = [".baozicdn.com", ".bzcdn.net", ".baozimh.com"];

    /// <summary>
    /// The image on the host that serves every one of them. The s1/s2 hosts the reader names do not answer
    /// from everywhere, and a <c>/w640/</c> path is a scaled-down copy.
    /// </summary>
    internal static string? PageImage(string? src)
    {
        if (!Uri.TryCreate(src, UriKind.Absolute, out var url) || (url.Scheme != "https" && url.Scheme != "http"))
        {
            return null;
        }

        return ImageHosts.Any(host => url.Host.EndsWith(host, StringComparison.OrdinalIgnoreCase))
            ? $"https://static-tw.baozimh.com{url.PathAndQuery.Replace("/w640/", "/", StringComparison.Ordinal)}"
            : src;
    }

    /// <summary>
    /// The reader does not redirect an alias: it shows that id's own chapters, which can be another
    /// upload. A canonical id carries a suffix after an underscore.
    /// </summary>
    private async Task<string> CanonicalIdAsync(string sourceSeriesId, CancellationToken ct)
    {
        if (sourceSeriesId.Contains('_'))
        {
            return sourceSeriesId;
        }

        return _canonicalIds.TryGetValue(sourceSeriesId, out var known)
            ? known
            : (await GetSeriesDocAsync(sourceSeriesId, ct)).CanonicalId;
    }

    /// <summary>
    /// Fetches <c>/comic/{id}</c>, following the redirect a non-canonical id gets, and returns both
    /// the parsed document and the canonical id read back off the final URL.
    /// </summary>
    private async Task<(AngleSharp.Html.Dom.IHtmlDocument Doc, string CanonicalId)> GetSeriesDocAsync(
        string sourceSeriesId, CancellationToken ct)
    {
        var (html, finalUrl) = await _site.GetAsync($"comic/{sourceSeriesId}", ct);
        var doc = await HtmlRead.ParseAsync(html, ct);
        var canonicalId = SourceUrl.PathTail(finalUrl, BaseUrl, "/comic/", firstSegmentOnly: true) ?? sourceSeriesId;
        _canonicalIds[sourceSeriesId] = canonicalId;
        return (doc, canonicalId);
    }
}
