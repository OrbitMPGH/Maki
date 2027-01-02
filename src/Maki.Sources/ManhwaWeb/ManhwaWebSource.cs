using Maki.Core;
using System.Text.Json;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.ManhwaWeb;

/// <summary>
/// ManhwaWeb source. The SPA (manhwaweb.com) is Cloudflare-fronted, but everything the source
/// needs comes from its separate JSON API host, which answers plain HTTP with no challenge.
/// <para>
/// A series carries two ids: <c>_id</c> and <c>real_id</c>. They usually match, but not always
/// (a renamed series keeps its original <c>_id</c>). Chapter links in the series JSON are built
/// on <c>_id</c>, while the page endpoint only accepts the <c>real_id</c> form, so
/// <see cref="ListChaptersAsync"/> rewrites every chapter's id and URL to the <c>real_id</c> form
/// before handing it out, and <see cref="GetPagesAsync"/> never has to know the difference.
/// </para>
/// <para>
/// The catalog also lists prose novels (<c>_tipo == "novela"</c>), which are dropped from search.
/// </para>
/// </summary>
public class ManhwaWebSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-manhwaweb";

    public static string ApiUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_MANHWAWEB_APIURL")?.TrimEnd('/')
        ?? "https://api.manhwaweb.com";

    public string Name => "manhwaweb";
    public string DisplayName => "ManhwaWeb";
    public string BaseUrl => "https://manhwaweb.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["es"];
    public IReadOnlyList<string> CoverHosts => ["img1mw.xyz", "img2mw.xyz", "imageshack.com"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/manhwa/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var results = new List<SourceSeriesResult>();

        // page is 0-based. A title query almost always fits on page 0; walking further is a
        // safety net, capped so a very generic query can't turn into an unbounded crawl.
        for (var page = 0; page < 3; page++)
        {
            var root = await JsonRead.GetAsync(Client, $"manhwa/library?buscar={Uri.EscapeDataString(title)}&page={page}", ct);
            if (!root.TryGetArray("data", out var data))
            {
                break;
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("_tipo", out var tipoEl) &&
                    string.Equals(tipoEl.GetString(), "novela", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var realId = item.GetString("real_id");
                if (string.IsNullOrEmpty(realId))
                {
                    continue;
                }

                var cover = item.GetString("_imagen");
                results.Add(new SourceSeriesResult(realId, TitleOf(item, realId), $"{BaseUrl}/manhwa/{realId}", cover));
            }

            var hasNext = root.IsTrue("next");
            if (!hasNext)
            {
                break;
            }
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manhwa/see/{sourceSeriesId}", ct);
        var realId = root.GetString("real_id");
        var id = string.IsNullOrEmpty(realId) ? sourceSeriesId : realId;

        var cover = root.GetString("_imagen");
        var synopsis = root.GetString("_sinopsis");
        var status = root.GetString("_status");

        return new SourceSeriesDetail(id, TitleOf(root, id), $"{BaseUrl}/manhwa/{id}", cover, synopsis, status,
            SourceCredits.Of(SourceCredits.Names(root, "autor"), SourceCredits.Names(root, "artista")));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"manhwa/see/{sourceSeriesId}", ct);
        var realId = root.GetString("real_id");
        realId = string.IsNullOrEmpty(realId) ? sourceSeriesId : realId;
        var internalId = root.GetString("_id");
        internalId = string.IsNullOrEmpty(internalId) ? realId : internalId;

        if (!root.TryGetArray("chapters", out var rows))
        {
            throw new InvalidOperationException(
                $"ManhwaWeb manhwa/see/{sourceSeriesId} has a missing or non-array 'chapters'");
        }

        var chapters = new List<SourceChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("chapter", out var chapterEl))
            {
                continue;
            }

            if (TranslatedUpload(row) is not { } upload)
            {
                continue;
            }

            var rawNumber = chapterEl.ValueKind == JsonValueKind.Number ? chapterEl.GetRawText() : chapterEl.GetString();
            if (string.IsNullOrEmpty(rawNumber))
            {
                continue;
            }

            var (chapterId, url) = RebuildOnRealId(upload.Link, internalId, realId);
            var parsed = ChapterNumberParser.Parse(rawNumber);

            chapters.Add(new SourceChapter(
                Name,
                realId,
                chapterId,
                rawNumber,
                parsed.Number,
                Volume: null,
                // An unparseable number has nothing else to identify it by, so the raw label
                // keeps it distinct from every other null-number chapter instead of collapsing
                // them all into one row.
                Title: parsed.Number is null ? rawNumber : null,
                Language: "es",
                ReleaseDate: UnixTime.FromMilliseconds(upload.Create)?.UtcDateTime,
                Url: url,
                Group: upload.Group));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        // The page endpoint only accepts a chapterSlug built on real_id; a slug still carrying the
        // old _id answers the plain-text body "errorrgaarotosi" instead of JSON.
        var body = await Client.GetStringAsync($"chapters/see_new/{chapter.SourceChapterId}", ct);
        if (!body.TrimStart().StartsWith('{'))
        {
            throw new InvalidOperationException(
                $"ManhwaWeb pages endpoint returned a non-JSON response for chapter {chapter.SourceChapterId}: {BodyText.Snippet(body)}");
        }

        using var doc = JsonDocument.Parse(body);
        List<PageRequest> pages = doc.RootElement.TryGetArray("img", out var imgArray)
            ? imgArray.EnumerateArray()
                .Select(img => img.ValueKind == JsonValueKind.String ? img.GetString() : null)
                .Where(url => url is not null && url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                .ToPageRequests(BaseUrl)
            : [];

        // No paid chapters on this site, so an empty page list here means something is actually
        // wrong (not yet uploaded, or the "roto" flag marking it broken) rather than a locked
        // chapter that will open later on its own. The queue should still retry it quietly
        // instead of writing an empty CBZ or failing the chapter permanently.
        if (pages.Count == 0)
        {
            var roto = doc.RootElement.StringOrNull("roto");
            var reason = !string.IsNullOrEmpty(roto) && !string.Equals(roto, "no", StringComparison.OrdinalIgnoreCase)
                ? $"roto={roto}"
                : "no pages in the response";
            throw new ChapterLockedException($"ManhwaWeb chapter {chapter.SourceChapterId} has no pages ({reason})");
        }

        return new ChapterPages(pages);
    }

    private static string TitleOf(JsonElement element, string fallback)
    {
        var nameEsp = element.GetString("name_esp");
        if (!string.IsNullOrWhiteSpace(nameEsp))
        {
            return nameEsp;
        }

        var theRealName = element.GetString("the_real_name");
        return string.IsNullOrWhiteSpace(theRealName) ? fallback : theRealName;
    }

    /// <summary>
    /// The first upload of a chapters[] row that has a translated link and a timestamp, with its group.
    /// Uploads are in versions[]; the row repeats the first one's link and create, and an older row may
    /// carry only those. A row with nothing but link_raw (the untranslated original) is dropped by
    /// the caller, since the site never says what language that raw text is in.
    /// </summary>
    private static (string Link, long Create, string? Group)? TranslatedUpload(JsonElement row)
    {
        if (row.TryGetArray("versions", out var versions))
        {
            foreach (var version in versions.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.Object))
            {
                if (version.NonBlankOrNull("link") is { } link && version.Int64OrNull("create") is { } create)
                {
                    return (link, create, GroupOf(version));
                }
            }
        }

        return row.NonBlankOrNull("link") is { } rowLink && row.Int64OrNull("create") is { } rowCreate
            ? (rowLink, rowCreate, null)
            : null;
    }

    private static string? GroupOf(JsonElement version)
    {
        if (!version.TryGetArray("joint", out var joint))
        {
            return null;
        }

        var names = joint.EnumerateArray()
            .Select(member => JsonRead.Property(member, "name")?.Trim())
            .Where(name => !string.IsNullOrEmpty(name))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        return string.Join(", ", names) is { Length: > 0 } group ? group : null;
    }

    /// <summary>
    /// Rewrites a chapter link's last path segment (built on <paramref name="internalId"/>, the
    /// series' <c>_id</c>) to use <paramref name="realId"/> instead, since that is the only form
    /// the page endpoint accepts.
    /// </summary>
    private static (string ChapterId, string Url) RebuildOnRealId(string link, string internalId, string realId)
    {
        var lastSlash = link.LastIndexOf('/');
        var segment = lastSlash >= 0 ? link[(lastSlash + 1)..] : link;

        if (!string.Equals(internalId, realId, StringComparison.Ordinal) &&
            segment.StartsWith(internalId, StringComparison.Ordinal))
        {
            segment = realId + segment[internalId.Length..];
            link = lastSlash >= 0 ? string.Concat(link.AsSpan(0, lastSlash + 1), segment) : segment;
        }

        return (segment, link);
    }
}
