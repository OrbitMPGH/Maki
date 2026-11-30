using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaFire;

/// <summary>
/// MangaFire scraper. The site is a React SPA over a JSON API whose endpoints
/// (<c>/api/v2/titles…</c>, <c>/api/v2/chapters/…</c>) require a client-signed <c>vrf</c> token minted
/// by an obfuscated anti-tamper module and answer encrypted, so every call is driven through a real
/// headless browser (<see cref="MangaFireBrowser"/>) that lets the site sign and issue the request,
/// and the browser decrypts the response it reads back off the network. Endpoints reached this way:
///   /browse?keyword={q}          → search:   {data:[{url, title, poster}]}
///   /title/{hid}[-{slug}]        → detail:   {data:{title, synopsis_html, status, links, …}}
///   (title page, walking pager)  → chapters: {data:[{id, number, name, language, type, created_at}], meta:{last_page, language}}
///   /title/{key}/chapter/{id}    → pages:    {data:{pages:{items:[{url, width, height}]}}}
/// Series id is "{hid}-{slug}" (the tail of /title/ URLs); the hid is the part before the first '-'.
/// Chapter ids are short strings ("7m9vj3e"); before the v2 API they were numbers. The readers below
/// still accept the older field names. Pages are served plain, with no tile scrambling.
/// </summary>
public class MangaFireSource(MangaFireBrowser browser) : ISource, INewestFirstChapterSource, IMovedSeriesSource
{
    private const string SourceName = "mangafire";

    public string Name => SourceName;
    public string DisplayName => "MangaFire";
    /// <summary>Its <c>createdAt</c> is the mirror's upload time and moves when a chapter is re-uploaded.</summary>
    public bool ReleaseDatesAreReliable => false;
    private const string BaseUrlConst = "https://mangafire.to";

    public string BaseUrl => BaseUrlConst;
    public SourceCapabilities Capabilities =>
        SourceCapabilities.NeedsFlareSolverr | SourceCapabilities.SupportsLanguageFilter
        | SourceCapabilities.NeedsBrowser;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;
    public IReadOnlyList<string> CoverHosts => ["s.mfcdn.nl", "static.mfcdn.nl"];
    // LanguageLabels (MangaFireBrowser) only confirms en/ja/es-la/pt-br in the wild, but the "Lang"
    // dropdown covers the rest of Maki's UI set too, same reasoning as MangaDex.
    public IReadOnlyList<string> SupportedLanguages => Core.Localization.SupportedLanguages.All;

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        // https://mangafire.to/title/{hid}-{slug}
        SourceUrl.PathTail(url, BaseUrl, "/title/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        using var json = JsonDocument.Parse(await browser.SearchAsync(title, ct));
        return ParseSearch(json.RootElement);
    }

    internal static IReadOnlyList<SourceSeriesResult> ParseSearch(JsonElement root)
    {
        var results = new List<SourceSeriesResult>();
        foreach (var item in ListOf(root).EnumerateArray())
        {
            var url = item.GetProperty("url").GetString();   // "/title/{hid}-{slug}"
            var name = item.GetProperty("title").GetString();
            if (url is null || string.IsNullOrEmpty(name) || !url.StartsWith("/title/"))
            {
                continue;
            }

            var seriesId = url["/title/".Length..].Trim('/');
            results.Add(new SourceSeriesResult(seriesId, name, $"{BaseUrlConst}{url}", PosterFrom(item)));
        }

        return results;
    }

    /// <summary>The v2 API lists under <c>data</c>; the older one used <c>items</c>.</summary>
    private static JsonElement ListOf(JsonElement root) =>
        root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? data
            : root.GetProperty("items");

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        using var json = JsonDocument.Parse(await browser.SeriesAsync(sourceSeriesId, ct));
        return ParseDetail(sourceSeriesId, json.RootElement);
    }

    internal static SourceSeriesDetail ParseDetail(string sourceSeriesId, JsonElement root)
    {
        var data = root.GetProperty("data");

        var title = data.GetProperty("title").GetString() ?? sourceSeriesId;
        var description = data.TryGetProperty("synopsis_html", out var synopsis) ||
                          data.TryGetProperty("synopsisHtml", out synopsis)
            ? HtmlToText(synopsis.GetString())
            : null;
        var status = data.TryGetProperty("status", out var s) ? s.GetString() : null;

        return new SourceSeriesDetail(
            sourceSeriesId, title, $"{BaseUrlConst}/title/{sourceSeriesId}", PosterFrom(data), description, status);
    }

    /// <summary>
    /// The detail payload links MyAnimeList, AniList, MangaUpdates, MangaDex and MangaBaka, the widest
    /// set any source here publishes (the same links the title page's tracker row shows).
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        using var json = JsonDocument.Parse(await browser.SeriesAsync(sourceSeriesId, ct));
        return ParseExternalIds(json.RootElement);
    }

    internal static IReadOnlyDictionary<string, string> ParseExternalIds(JsonElement root)
    {
        var urls = new List<string?>();
        if (root.TryGetProperty("data", out var data) &&
            data.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
        {
            foreach (var link in links.EnumerateArray())
            {
                if (link.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String)
                {
                    urls.Add(url.GetString());
                }
            }
        }

        return SourceExternalIds.FromUrls(urls);
    }

    private const int MaxMovedCandidates = 3;

    /// <summary>
    /// The v2 move gave some titles a new hid under the same slug (<c>m31yx-dungeon-crawler-carl</c>
    /// became <c>20qjl-dungeon-crawler-carl</c>). Searches the slug's words and takes a result with
    /// exactly that slug under another hid: the only one when there are no tracker ids to check, else
    /// the one <see cref="PickMoved"/> picks. Nothing when the old id still shows up in the search,
    /// since the title is then still there.
    /// </summary>
    public async Task<SourceSeriesResult?> FindMovedSeriesAsync(
        string sourceSeriesId, IReadOnlyDictionary<string, string>? knownIds, CancellationToken ct = default)
    {
        if (SlugOf(sourceSeriesId) is not { } slug)
        {
            return null;
        }

        var candidates = SameSlug(sourceSeriesId, await SearchAsync(slug.Replace('-', ' '), ct));
        if (candidates.Count == 0 || candidates.Count > MaxMovedCandidates)
        {
            return null;
        }

        if (knownIds is null || knownIds.Count == 0)
        {
            return candidates.Count == 1 ? candidates[0] : null;
        }

        var checkedCandidates = new List<(SourceSeriesResult, IReadOnlyDictionary<string, string>?)>();
        foreach (var candidate in candidates)
        {
            try
            {
                checkedCandidates.Add((candidate, await GetExternalIdsAsync(candidate.SourceSeriesId, ct)));
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // listed by the search but gone itself
            }
        }

        return PickMoved(checkedCandidates, knownIds);
    }

    internal static string? SlugOf(string sourceSeriesId)
    {
        var dash = sourceSeriesId.IndexOf('-');
        return dash > 0 && dash < sourceSeriesId.Length - 1 ? sourceSeriesId[(dash + 1)..] : null;
    }

    /// <summary>
    /// Results under the same slug with another hid. Exact only: a slug one letter longer is another
    /// title. Empty when the old id is among the results.
    /// </summary>
    internal static IReadOnlyList<SourceSeriesResult> SameSlug(string sourceSeriesId, IReadOnlyList<SourceSeriesResult> results)
    {
        var slug = SlugOf(sourceSeriesId);
        if (slug is null || results.Any(r => string.Equals(r.SourceSeriesId, sourceSeriesId, StringComparison.Ordinal)))
        {
            return [];
        }

        return results
            .Where(r => string.Equals(SlugOf(r.SourceSeriesId), slug, StringComparison.Ordinal))
            .DistinctBy(r => r.SourceSeriesId)
            .ToList();
    }

    /// <summary>
    /// Several candidates share the slug, so only the one whose tracker ids agree with ours is taken.
    /// A lone candidate is taken unless its ids disagree.
    /// </summary>
    internal static SourceSeriesResult? PickMoved(
        IReadOnlyList<(SourceSeriesResult Result, IReadOnlyDictionary<string, string>? Ids)> candidates,
        IReadOnlyDictionary<string, string>? knownIds)
    {
        var verdicts = candidates
            .Select(c => (c.Result, Verdict: SourceExternalIds.Compare(knownIds, c.Ids)))
            .ToList();
        if (verdicts.Count == 1)
        {
            return verdicts[0].Verdict != ExternalIdVerdict.Mismatch ? verdicts[0].Result : null;
        }

        var matches = verdicts.Where(v => v.Verdict == ExternalIdVerdict.Match).ToList();
        return matches.Count == 1 ? matches[0].Result : null;
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var languages = SiteLanguageCodes.Parse(languageFilter);
        // One language drives the "Lang" dropdown to it; several drive it to "All", the mixed view
        // where each item carries its own code — there is no way to ask the site for a subset.
        var requested = languages.Count == 1 ? languages[0] : MangaFireBrowser.AllLanguages;

        var (rawItems, languageMatched, _) = await browser.ChaptersAsync(sourceSeriesId, requested, ct);
        EnsureLanguageMatched(languageMatched, requested);

        return BuildChapters(sourceSeriesId, rawItems, languages);
    }

    /// <summary>
    /// The list is sorted by number, newest first, so every new chapter is on the first pages. The
    /// pager stops at the first page whose wanted chapters are all known (<see cref="KnownChapters.CoversPage"/>).
    /// </summary>
    public async Task<ChapterListing> ListNewChaptersAsync(
        string sourceSeriesId, string? languageFilter, KnownChapters known, CancellationToken ct = default)
    {
        var languages = SiteLanguageCodes.Parse(languageFilter);
        var requested = languages.Count == 1 ? languages[0] : MangaFireBrowser.AllLanguages;

        var (rawItems, languageMatched, complete) = await browser.ChaptersAsync(sourceSeriesId, requested, ct,
            page => PageIsKnown(sourceSeriesId, page, languages, known));
        EnsureLanguageMatched(languageMatched, requested);

        return new ChapterListing(BuildChapters(sourceSeriesId, rawItems, languages), complete);
    }

    internal static bool PageIsKnown(
        string sourceSeriesId, IReadOnlyList<string> page, IReadOnlyList<string> languages, KnownChapters known) =>
        known.CoversPage(BuildChapters(sourceSeriesId, page, languages));

    /// <summary>
    /// The switch failed, so the list is still whatever language was loaded before the attempt, not
    /// the one requested. Filtering that against the requested language(s) legitimately yields []
    /// most of the time, and ChapterSyncService treats [] as a clean empty snapshot: it would delete
    /// every ChapterSourceLink for the series. Throwing instead of building keeps a bad switch from
    /// reading as "no chapters". Split out from <see cref="ListChaptersAsync"/> so it's testable
    /// without a real browser.
    /// </summary>
    internal static void EnsureLanguageMatched(bool languageMatched, string requested)
    {
        if (!languageMatched)
        {
            throw new InvalidOperationException($"mangafire: could not switch chapter list to '{requested}'");
        }
    }

    /// <summary>
    /// Filters and maps the browser's raw chapter-list items. Split out from <see
    /// cref="ListChaptersAsync"/> so the language-attribution rules can be tested without a real
    /// browser.
    /// </summary>
    internal static IReadOnlyList<SourceChapter> BuildChapters(
        string sourceSeriesId, IReadOnlyList<string> rawItems, IReadOnlyList<string> languages)
    {
        var chapters = new List<(SourceChapter Chapter, bool Official)>();
        foreach (var raw in rawItems)
        {
            using var doc = JsonDocument.Parse(raw);
            var item = doc.RootElement;

            // Items arrive mixed whenever the list is the "All" view — either because several
            // languages were asked for, or because the browser fell back to it for a title whose
            // dropdown has no entry for the one language that was. Either way each item carries its
            // own code and only the wanted ones are kept.
            var itemLanguage = item.TryGetProperty("language", out var lang) ? lang.GetString() : null;
            if (itemLanguage is null)
            {
                // No code at all. With one language asked for and the switch confirmed, that is the
                // language it must be in. With several languages there is nothing to attribute it
                // to, so it is dropped rather than filed under a guess.
                if (languages.Count > 1)
                {
                    continue;
                }
            }
            else if (!SourceLanguages.Includes(languages, itemLanguage))
            {
                continue;
            }

            var number = item.GetProperty("number");
            var name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            var released = (item.TryGetProperty("created_at", out var created) ||
                            item.TryGetProperty("createdAt", out created)) &&
                           created.ValueKind == JsonValueKind.Number
                ? DateTimeOffset.FromUnixTimeSeconds(created.GetInt64()).UtcDateTime
                : (DateTime?)null;
            var official = item.TryGetProperty("type", out var type) && type.GetString() == "official";

            // Whole-volume uploads are listed as chapter 0 titled "Volume 9". Carrying the volume
            // is what lets them sort inside that volume rather than ahead of chapter 1.
            var titled = ChapterNumberParser.Parse(name);
            int? volume = number.GetDecimal() == 0 && titled is { Number: null, Volume: { } v } ? v : null;

            var id = item.GetProperty("id");
            chapters.Add((new SourceChapter(
                SourceName,
                sourceSeriesId,
                id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText(),
                number.GetRawText(),
                number.GetDecimal(),
                Volume: volume,
                Title: string.IsNullOrWhiteSpace(name) ? null : name,
                Language: itemLanguage ?? languages[0],
                ReleaseDate: released,
                Url: $"{BaseUrlConst}/title/{sourceSeriesId}"), official));
        }

        // The site lists official and unofficial rips of the same chapter as separate entries;
        // keep one row per (number, volume, language), preferring the official release.
        return SourceChapterList.Normalize(
            chapters, c => c.Chapter, g => g.OrderByDescending(c => c.Official).First());
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        using var json = JsonDocument.Parse(
            await browser.PagesAsync(chapter.SourceSeriesId, chapter.SourceChapterId, ct));
        return new ChapterPages(ParsePages(chapter.SourceChapterId, json.RootElement));
    }

    internal static List<PageRequest> ParsePages(string chapterId, JsonElement root)
    {
        // v2 nests the list one level deeper ({pages:{items:[…]}}); the older API had {pages:[…]}.
        var list = root.GetProperty("data").GetProperty("pages");
        if (list.ValueKind == JsonValueKind.Object)
        {
            list = list.GetProperty("items");
        }

        // Page images live on a separate CDN that doesn't need the site's cookies; send only a Referer.
        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrlConst}/" };
        var pages = list.EnumerateArray()
            .Select(p => p.GetProperty("url").GetString())
            .Where(url => !string.IsNullOrEmpty(url))
            .Select(url => new PageRequest(url!, headers))
            .ToList();

        if (pages.Count == 0)
        {
            throw new InvalidOperationException($"No page images found for MangaFire chapter {chapterId}");
        }

        return pages;
    }

    private static string? PosterFrom(JsonElement element) =>
        element.TryGetProperty("poster", out var poster) && poster.ValueKind == JsonValueKind.Object &&
        poster.TryGetProperty("medium", out var medium)
            ? medium.GetString()
            : null;

    private static string? HtmlToText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var text = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, "<[^>]+>", string.Empty);
        return WebUtility.HtmlDecode(text).Trim();
    }
}
