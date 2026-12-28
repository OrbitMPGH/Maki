using System.Globalization;
using System.Text.Json;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Shinigami;

/// <summary>
/// Shinigami source, Indonesian translations of manhwa/manhua/manga. The website
/// (numbered subdomain, e.g. s2.shinigami.mx) is Cloudflare-challenged, but its JSON API at
/// api.shinigami.io answers plain HTTP with no challenge, so this source never touches the website.
/// Every response is wrapped in <c>{ retcode, message, meta, data }</c>; a non-zero retcode
/// is treated as an error. The website's numbered subdomain rotates, so <see cref="BaseUrl"/>
/// (used only for links and URL resolution) and the API host are separate env-overridable values.
/// </summary>
public class ShinigamiSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-shinigami";
    private const int MaxListPages = 100;
    private const int ChapterPageSize = 1000;

    /// <summary>The site's own domains, today's first: every numbered subdomain of them is the same site.</summary>
    private static readonly string[] SiteDomains = ["shinigami.mx", "shinigami.asia"];

    public string Name => "shinigami";
    public string DisplayName => "Shinigami";

    public string BaseUrl =>
        Environment.GetEnvironmentVariable("MAKI_SOURCE_SHINIGAMI_BASEURL")?.TrimEnd('/') ?? "https://s2.shinigami.mx";

    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["id"];
    public IReadOnlyList<string> CoverHosts => ["shinigami.gg"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var host = url.Host;
        if (!SiteDomains.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
                                       host.EndsWith($".{domain}", StringComparison.OrdinalIgnoreCase)) &&
            !StripWww(host).Equals(StripWww(new Uri(BaseUrl).Host), StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tail = UrlText.PathAfter(url.AbsoluteUri, "/series/")?.Split('/')[0];
        return Guid.TryParse(tail, out _) ? tail : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var root = await GetAsync($"v1/manga/list?offset=0&limit=30&q={Uri.EscapeDataString(title)}", ct);
        if (!root.TryGetArray("data", out var data))
        {
            return [];
        }

        var results = new List<SourceSeriesResult>();
        foreach (var item in data.EnumerateArray())
        {
            if (!item.TryGetProperty("manga_id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var id = idEl.GetString()!;
            var name = item.GetString("title");
            var cover = CoverUrl(item);
            var description = item.GetString("description");

            results.Add(new SourceSeriesResult(id, name ?? id, $"{BaseUrl}/series/{id}", cover, description));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await GetAsync($"v1/manga/detail/{sourceSeriesId}", ct);
        var data = root.TryGetProperty("data", out var d) ? d : root;

        var title = data.TryGetProperty("title", out var t) ? t.GetString() ?? sourceSeriesId : sourceSeriesId;
        var cover = CoverUrl(data);
        var description = data.GetString("description");
        var status = data.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Number
            ? StatusName(s.GetInt32())
            : null;

        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/series/{sourceSeriesId}", cover, description, status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var chapters = new List<SourceChapter>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 1; ; page++)
        {
            // A listing is taken as complete, so stopping early would drop every later chapter's link.
            if (page > MaxListPages)
            {
                throw new InvalidOperationException(
                    $"Shinigami v1/chapter/{sourceSeriesId}/list still had more pages after {MaxListPages}");
            }

            var after = cursor is null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}";
            var root = await GetAsync($"v1/chapter/{sourceSeriesId}/list?limit={ChapterPageSize}{after}", ct);
            if (!root.TryGetProperty("data", out var rows) ||
                rows.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            {
                throw new InvalidOperationException(
                    $"Shinigami v1/chapter/{sourceSeriesId}/list has a missing or non-array 'data'");
            }

            var newOnPage = 0;
            if (rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray())
                {
                    var chapter = ParseChapter(row, sourceSeriesId);
                    if (chapter is not null && seen.Add(chapter.SourceChapterId))
                    {
                        chapters.Add(chapter);
                        newOnPage++;
                    }
                }
            }

            if (!root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
                !meta.IsTrue("has_next"))
            {
                break;
            }

            if (newOnPage == 0 || JsonRead.Property(meta, "next_cursor") is not { Length: > 0 } next)
            {
                throw new InvalidOperationException(
                    $"Shinigami v1/chapter/{sourceSeriesId}/list says it has more pages but does not lead to them");
            }

            cursor = next;
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var root = await GetAsync($"v1/chapter/detail/{chapter.SourceChapterId}", ct);
        var data = root.TryGetProperty("data", out var d) ? d : root;

        var baseUrl = data.TryGetProperty("base_url", out var bu) ? bu.GetString()?.TrimEnd('/') : null;

        List<PageRequest> pages = [];
        if (!string.IsNullOrEmpty(baseUrl) &&
            data.TryGetProperty("chapter", out var ch) &&
            ch.TryGetProperty("path", out var pathEl) &&
            ch.TryGetArray("data", out var filesEl))
        {
            // Trimmed on both sides and rejoined with explicit slashes: base_url has none today and
            // path is wrapped in them, but neither is guaranteed to stay that way.
            var path = pathEl.GetString()?.Trim('/');
            if (!string.IsNullOrEmpty(path))
            {
                pages = filesEl.EnumerateArray()
                    .Select(file => file.GetString())
                    .Where(name => !string.IsNullOrEmpty(name))
                    .Select(name => $"{baseUrl}/{path}/{name}")
                    .ToPageRequests(BaseUrl);
            }
        }

        if (pages.Count == 0)
        {
            throw new ChapterLockedException($"Chapter {chapter.NumberRaw} of {chapter.SourceSeriesId} served no pages");
        }

        return new ChapterPages(pages);
    }

    private SourceChapter? ParseChapter(JsonElement row, string sourceSeriesId)
    {
        if (row.ValueKind != JsonValueKind.Object ||
            !row.TryGetProperty("chapter_id", out var idEl) || idEl.ValueKind != JsonValueKind.String ||
            !row.TryGetProperty("chapter_number", out var numberEl))
        {
            return null;
        }

        var chapterId = idEl.GetString()!;
        var rawNumber = numberEl.ValueKind == JsonValueKind.Number ? numberEl.GetRawText() : numberEl.GetString();
        var parsed = ChapterNumberParser.Parse(rawNumber);

        var chapterTitle = row.GetString("chapter_title");

        // SourceChapterList.Normalize and ChapterIdentity key an unnumbered chapter on its Title, so
        // blank titles would all collapse into one row. A numbered chapter keeps a null Title; an
        // unparseable one gets a synthetic label from its raw number to stay distinct.
        string? title;
        if (!string.IsNullOrWhiteSpace(chapterTitle))
        {
            title = chapterTitle;
        }
        else if (parsed.Number is null)
        {
            title = string.IsNullOrEmpty(rawNumber) ? "Extra" : $"Chapter {rawNumber}";
        }
        else
        {
            title = null;
        }

        return new SourceChapter(
            Name,
            sourceSeriesId,
            chapterId,
            rawNumber,
            parsed.Number,
            parsed.Volume,
            Title: title,
            Language: "id",
            ReleaseDate: row.UtcDateOrNull("release_date"),
            Url: $"{BaseUrl}/chapter/{chapterId}");
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    private static string? CoverUrl(JsonElement item) =>
        item.NonBlankOrNull("cover_portrait_url") ?? item.NonBlankOrNull("cover_image_url");

    private static string StatusName(int status) => status switch
    {
        1 => "Ongoing",
        2 => "Completed",
        3 => "Hiatus",
        _ => status.ToString(CultureInfo.InvariantCulture)
    };

    private async Task<JsonElement> GetAsync(string path, CancellationToken ct)
    {
        // Accept: application/json is set as a default header on the named client (Program.cs);
        // the API otherwise answers the same body regardless, but Keiyoushi always sends it.
        var root = await JsonRead.GetAsync(Client, path, ct);

        if (root.TryGetProperty("retcode", out var retcode) && retcode.ValueKind == JsonValueKind.Number &&
            retcode.GetInt32() != 0)
        {
            var message = root.TryGetProperty("message", out var m) ? m.GetString() : "unknown error";
            throw new InvalidOperationException($"Shinigami API error: {message}");
        }

        return root;
    }
}
