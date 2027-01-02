using System.Text.Json;
using Maki.Core.Http;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Atsumaru;

/// <summary>
/// Atsumaru (atsu.moe) source. The site is a React SPA over a JSON API at /api, so every
/// call here is JSON — no markup parsing and no Cloudflare challenge. Series ids are short
/// opaque strings ("94bKW"), chapter ids likewise ("l4Sdzg4h"); a chapter is only addressable
/// together with its series, which is why <see cref="GetPagesAsync"/> passes both.
/// <para>
/// Images (posters and pages alike) live on cdn.atsu.moe and are referenced by site-relative
/// path, sometimes with the leading "/static" already on it and sometimes without, so every
/// path goes through <see cref="ImageUrl"/> rather than being concatenated at the call site.
/// The CDN is a subdomain of the site's own domain, so the cover proxy allows it without a
/// <see cref="ISource.CoverHosts"/> entry.
/// </para>
/// <para>
/// Atsumaru carries several scanlation groups per series and lists every group's chapters in
/// one flat array, so a 200-chapter series can arrive as 800 rows. See
/// <see cref="ListChaptersAsync"/> for how one group is picked.
/// </para>
/// </summary>
public class AtsumaruSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-atsumaru";

    /// <summary>Where poster and page images are served from; a subdomain of <see cref="BaseUrl"/>.</summary>
    private const string CdnBaseUrl = "https://cdn.atsu.moe";

    /// <summary>
    /// The search index is Typesense, which requires the caller to name the fields to match on
    /// (it 400s with "No search fields specified" otherwise). These are the site's own three
    /// title fields and weights; the arrays are positional, so all three must stay the same length.
    /// </summary>
    private const string SearchFields = "title,englishTitle,otherNames";

    /// <summary>More of one group's chapters than this on one day is a series being imported, not chapters coming out.</summary>
    private const int MaxReleasesPerDay = 3;

    public string Name => "atsumaru";
    public string DisplayName => "Atsumaru";
    public string BaseUrl => "https://atsu.moe";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    /// <summary>The day a chapter reached this mirror, which can be long after it came out.</summary>
    public bool ReleaseDatesAreReliable => false;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        // https://atsu.moe/manga/{id}, or a /read/{id}/{chapterId} link copied mid-chapter.
        SourceUrl.PathTail(url, BaseUrl, "/manga/", firstSegmentOnly: true)
        ?? SourceUrl.PathTail(url, BaseUrl, "/read/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        // medium:=Comic drops the prose novels the same index holds — they have no page images.
        // hidden:!=true is what the site's own search sends; hidden rows are unreadable.
        var filter = Uri.EscapeDataString("medium:=Comic && hidden:!=true");
        var root = await JsonRead.GetAsync(
            Client,
            $"search/manga?q={Uri.EscapeDataString(title)}" +
            $"&query_by={SearchFields}&query_by_weights=4,3,2&num_typos=2,2,1&prefix=true,true,true" +
            "&include_fields=id,title,englishTitle,poster,posterMedium,synopsis,weebCentralId" +
            $"&filter_by={filter}&per_page=20",
            ct);

        if (!root.TryGetArray("hits", out var hits))
        {
            return [];
        }

        var results = new List<SourceSeriesResult>();
        foreach (var hit in hits.EnumerateArray())
        {
            var document = hit.TryGetProperty("document", out var d) ? d : hit;
            var id = JsonRead.Property(document, "id");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var name = JsonRead.Property(document, "title") ?? JsonRead.Property(document, "englishTitle") ?? "Unknown";
            var cover = ImageUrl(JsonRead.Property(document, "posterMedium") ?? JsonRead.Property(document, "poster"));

            // The index records which WeebCentral entry each title is, and nothing else cross-site —
            // the trackers live on the series page instead. Carrying it here makes a confirmed
            // Atsumaru match double as a ready WeebCentral mapping, at no extra request.
            var crossRefs = SourceExternalIds.From(
                (ExternalIdService.WeebCentral, JsonRead.Property(document, "weebCentralId")));

            results.Add(new SourceSeriesResult(
                id, name, SeriesUrl(id), cover, JsonRead.Property(document, "synopsis"), crossRefs));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manga/page?id={Uri.EscapeDataString(sourceSeriesId)}", ct);
        var page = root.TryGetProperty("mangaPage", out var p) ? p : root;

        string? cover = null;
        if (page.TryGetProperty("poster", out var poster) && poster.ValueKind == JsonValueKind.Object)
        {
            cover = ImageUrl(JsonRead.Property(poster, "mediumImage") ?? JsonRead.Property(poster, "image"));
        }

        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Property(page, "title") ?? JsonRead.Property(page, "englishTitle") ?? sourceSeriesId,
            SeriesUrl(sourceSeriesId),
            cover,
            JsonRead.Property(page, "synopsis"),
            JsonRead.Property(page, "status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        // manga/allChapters tags each row with its scanlation group (scanlationMangaId), which is what
        // makes picking between duplicates possible. manga/info lists the same rows without dates.
        var root = await JsonRead.GetAsync(Client, $"manga/allChapters?mangaId={Uri.EscapeDataString(sourceSeriesId)}", ct);
        if (!root.TryGetArray("chapters", out var rows))
        {
            throw new InvalidOperationException(
                $"Atsumaru manga/allChapters for {sourceSeriesId} has a missing or non-array 'chapters'");
        }

        var listed = new List<ListedChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = JsonRead.Property(row, "id");
            if (string.IsNullOrEmpty(id) ||
                !row.TryGetProperty("number", out var numberEl) ||
                numberEl.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            // The API gives the number already parsed, and it is genuinely fractional for
            // interstitial chapters (Berserk has 99.5), so take it as-is rather than
            // re-deriving one from the title.
            listed.Add(new ListedChapter(
                id,
                numberEl.GetDecimal(),
                numberEl.GetRawText(),
                JsonRead.Property(row, "title"),
                JsonRead.Property(row, "scanlationMangaId") ?? string.Empty,
                row.TryGetProperty("pageCount", out var pagesEl) && pagesEl.ValueKind == JsonValueKind.Number &&
                pagesEl.TryGetInt32(out var pages) && pages > 0 ? pages : null,
                row.Int64OrNull("createdAt") is { } created ? Core.UnixTime.FromMilliseconds(created)?.UtcDateTime : null));
        }

        // A series added in one go gives its whole back catalogue the day of the import.
        var importDays = listed
            .Where(c => c.CreatedAt is not null)
            .GroupBy(c => (c.ScanId, c.CreatedAt!.Value.Date))
            .Where(g => g.Count() > MaxReleasesPerDay)
            .Select(g => g.Key)
            .ToHashSet();

        // Every group's chapters arrive in one array, so most numbers appear several times.
        // Prefer the group that covers the most of the series and break ties on the id, so the
        // whole series reads as one group's work instead of hopping between them chapter to
        // chapter — a page-count or recency rule would pick a different winner per chapter.
        var coverage = listed
            .GroupBy(c => c.ScanId)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return SourceChapterList.Normalize(
            listed,
            c => new SourceChapter(
                Name,
                sourceSeriesId,
                c.Id,
                c.NumberRaw,
                c.Number,
                Volume: null,
                Title: string.IsNullOrWhiteSpace(c.Title) ? null : c.Title,
                // Atsumaru hosts English scans only and states no language per chapter.
                Language: "en",
                ReleaseDate: c.CreatedAt is { } created && !importDays.Contains((c.ScanId, created.Date)) ? created : null,
                Url: $"{BaseUrl}/read/{sourceSeriesId}/{c.Id}",
                PageCount: c.PageCount),
            group => group
                .OrderByDescending(c => coverage.GetValueOrDefault(c.ScanId))
                .ThenBy(c => c.ScanId, StringComparer.Ordinal)
                .First());
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(
            Client,
            $"read/chapter?mangaId={Uri.EscapeDataString(chapter.SourceSeriesId)}" +
            $"&chapterId={Uri.EscapeDataString(chapter.SourceChapterId)}",
            ct);

        if (!root.TryGetProperty("readChapter", out var read) ||
            !read.TryGetArray("pages", out var pageArray))
        {
            throw new InvalidOperationException(
                $"No page list in the response for chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId}");
        }

        // The CDN's Cloudflare rules 403 any User-Agent starting with "Maki/" (since 2026-11), which the
        // shared page client sends, so pages carry the browser UA the API client already uses.
        var headers = new Dictionary<string, string>
        {
            ["Referer"] = $"{BaseUrl}/",
            ["User-Agent"] = BrowserUserAgent.Value,
        };
        // Past its chapter limit the site answers with one promo image instead of the chapter.
        if (pageArray.GetArrayLength() == 1 &&
            JsonRead.Property(pageArray[0], "image")?.StartsWith("/static/promo/", StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new RateLimitException(
                $"Atsumaru served a promo image instead of chapter {chapter.SourceChapterId}: its chapter limit is reached");
        }

        var pages = new List<PageRequest>();
        foreach (var page in pageArray
                     .EnumerateArray()
                     .OrderBy(p => p.TryGetProperty("number", out var n) ? JsonRead.Int(n) ?? int.MaxValue : int.MaxValue))
        {
            var url = ImageUrl(JsonRead.Property(page, "image"));
            if (url is not null)
            {
                pages.Add(new PageRequest(url, headers));
            }
        }

        return new ChapterPages(pages);
    }

    /// <summary>
    /// Atsumaru's series page carries the tracker ids outright, MangaBaka's among them — so a
    /// candidate can be confirmed against the exact key our own metadata is keyed on rather than by
    /// title. The search index doesn't include these fields (it is a separate Typesense collection
    /// holding only what the results grid renders), so this costs one page call per candidate.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manga/page?id={Uri.EscapeDataString(sourceSeriesId)}", ct);
        var page = root.TryGetProperty("mangaPage", out var p) ? p : root;

        // An id field comes as a string on most rows but as a bare number on some; reading only one of
        // the two would silently lose half the ids.
        return SourceExternalIds.From(
            (ExternalIdService.MangaBaka, JsonRead.Property(page, "mangaBakaId")),
            (ExternalIdService.Mal, JsonRead.Property(page, "malId")),
            (ExternalIdService.AniList, JsonRead.Property(page, "anilistId")),
            (ExternalIdService.Kitsu, JsonRead.Property(page, "kitsuId")),
            (ExternalIdService.MangaUpdates, JsonRead.Property(page, "mangaUpdatesId")));
    }

    private string SeriesUrl(string sourceSeriesId) => $"{BaseUrl}/manga/{sourceSeriesId}";

    /// <summary>
    /// Turns an image path into a CDN URL. The API is inconsistent about the "/static" prefix —
    /// search hits carry it, the series page's poster object doesn't — so normalise both ways
    /// rather than trusting either.
    /// </summary>
    private static string? ImageUrl(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        var relative = path.TrimStart('/');
        if (!relative.StartsWith("static/", StringComparison.OrdinalIgnoreCase))
        {
            relative = $"static/{relative}";
        }

        return $"{CdnBaseUrl}/{relative}";
    }

    /// <summary>A chapter row as listed, before duplicates across scanlation groups are resolved.</summary>
    private record ListedChapter(string Id, decimal Number, string NumberRaw, string? Title, string ScanId, int? PageCount, DateTime? CreatedAt);
}
