using System.Text;
using System.Text.Json;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Taiyo;

/// <summary>
/// Taiyo, Brazilian Portuguese. The site's own JSON API at api.taiyo.moe needs no key and answers plain
/// HTTP, while the website's series pages ask for a sign-in. Every answer is wrapped in
/// <c>{ success, data, meta }</c>. Series and chapter ids are UUIDs and are the same ones the site used
/// before it moved to this API, so older mappings keep working.
/// </summary>
public class TaiyoSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-taiyo";

    private const string ApiUrl = "https://api.taiyo.moe";
    private const int SearchPageSize = 24;

    /// <summary>The API refuses more.</summary>
    private const int ChapterPageSize = 100;

    /// <summary>Without this the API leaves out chapters above its default rating.</summary>
    private const string AllRatings = "NORMAL,SUGGESTIVE,NSFW,NSFL";

    internal const int MaxChapterPages = 200;

    public string Name => "taiyo";
    public string DisplayName => "Taiyō";
    public string BaseUrl => "https://taiyo.moe";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa;
    public IReadOnlyList<string> SupportedLanguages => ["pt-br"];
    public IReadOnlyList<string> CoverHosts => [];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/media/", firstSegmentOnly: true);
        return tail is not null && Guid.TryParse(tail, out _) ? tail : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        const string url = $"{ApiUrl}/medias/search";
        using var content = new StringContent(
            JsonSerializer.Serialize(new { q = title, page = 1, perPage = SearchPageSize }), Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(url, content, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!Unwrap(url, body).TryGetArray("data", out var hits))
        {
            throw BodyText.Unexpected(url, body);
        }

        var results = new List<SourceSeriesResult>();
        foreach (var hit in hits.EnumerateArray())
        {
            var id = hit.StringOrNull("id");
            if (string.IsNullOrEmpty(id))
            {
                continue;
            }

            var name = hit.TryGetProperty("mainTitle", out var main) ? JsonRead.Property(main, "title") : null;
            results.Add(new SourceSeriesResult(
                id,
                string.IsNullOrWhiteSpace(name) ? FirstTitle(hit) ?? id : name,
                SeriesUrl(id),
                hit.NonBlankOrNull("coverUrl"),
                Synopsis(hit)));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var media = await GetDataAsync($"medias/{sourceSeriesId}", ct);
        return new SourceSeriesDetail(
            sourceSeriesId,
            PickTitle(media) ?? sourceSeriesId,
            SeriesUrl(sourceSeriesId),
            CoverUrl(media),
            Synopsis(media),
            MapStatus(media.StringOrNull("status")));
    }

    private static string? MapStatus(string? raw) => raw switch
    {
        "RELEASING" => "Ongoing",
        "FINISHED" => "Completed",
        "HIATUS" => "Hiatus",
        "CANCELLED" => "Cancelled",
        _ => raw
    };

    public async Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        var media = await GetDataAsync($"medias/{sourceSeriesId}", ct);
        if (!media.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // Kitsu and MangaUpdates are stored as links, the others as bare ids.
        var map = SourceExternalIds.FromUrls(
            [JsonRead.Property(links, "kitsu"), JsonRead.Property(links, "mangaUpdates")]);
        SourceExternalIds.Set(map, ExternalIdService.AniList, JsonRead.Property(links, "anilist"));
        SourceExternalIds.Set(map, ExternalIdService.Mal, JsonRead.Property(links, "myAnimeList"));
        SourceExternalIds.Set(map, ExternalIdService.MangaDex, JsonRead.Property(links, "mangaDex"));
        return map.Count == 0 ? null : map;
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var chapters = new List<SourceChapter>();
        for (var page = 1; ; page++)
        {
            // A listing is taken as complete, so stopping early would drop every later chapter's link.
            if (page > MaxChapterPages)
            {
                throw new InvalidOperationException(
                    $"Taiyo medias/{sourceSeriesId}/chapters still had more pages after {MaxChapterPages}");
            }

            var url = $"{ApiUrl}/medias/{sourceSeriesId}/chapters?page={page}&perPage={ChapterPageSize}&contentRating={AllRatings}";
            var body = await Client.GetStringAsync(url, ct);
            var root = Unwrap(url, body);
            if (!root.TryGetArray("data", out var rows) ||
                !root.TryGetProperty("meta", out var meta) || meta.Int32OrNull("total") is not { } total)
            {
                throw BodyText.Unexpected(url, body);
            }

            chapters.AddRange(rows.EnumerateArray()
                .Select(row => ParseChapter(sourceSeriesId, row))
                .OfType<SourceChapter>());

            if (page * ChapterPageSize >= total)
            {
                return SourceChapterList.Normalize(chapters);
            }

            if (rows.GetArrayLength() == 0)
            {
                throw new InvalidOperationException(
                    $"Taiyo medias/{sourceSeriesId}/chapters was empty on page {page} of {total} chapters");
            }
        }
    }

    private SourceChapter? ParseChapter(string sourceSeriesId, JsonElement row)
    {
        // An external chapter is a link to another site with no pages here, and the source is Portuguese only.
        if (row.ValueKind != JsonValueKind.Object || row.IsTrue("isExternal") ||
            row.StringOrNull("language") is { } language && language != "pt_br")
        {
            return null;
        }

        var chapterId = row.StringOrNull("id");
        if (string.IsNullOrEmpty(chapterId) || !row.TryGetProperty("number", out var number))
        {
            return null;
        }

        var rawNumber = JsonRead.Text(number);
        var groups = row.TryGetArray("groups", out var groupRows)
            ? groupRows.EnumerateArray().Select(g => JsonRead.Property(g, "name")?.Trim()).Where(n => !string.IsNullOrEmpty(n))
            : [];

        return new SourceChapter(
            Name,
            sourceSeriesId,
            chapterId,
            rawNumber,
            ChapterNumberParser.Parse(rawNumber).Number,
            row.TryGetProperty("volume", out var volume) ? JsonRead.Int(volume) : null,
            row.NonBlankOrNull("title")?.Trim(),
            Language: "pt-br",
            ReleaseDate: row.UtcDateOrNull("createdAt"),
            Url: $"{BaseUrl}/chapter/{chapterId}/1",
            Group: string.Join(", ", groups) is { Length: > 0 } group ? group : null);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var data = await GetDataAsync($"chapters/{chapter.SourceChapterId}", ct);
        var pages = data.TryGetArray("pages", out var rows)
            ? rows.EnumerateArray().Select(page => page.StringOrNull("url")).ToPageRequests(BaseUrl)
            : [];

        if (pages.Count == 0)
        {
            throw new ChapterLockedException($"Chapter {chapter.SourceChapterId} has no pages on {DisplayName}");
        }

        return new ChapterPages(pages);
    }

    private string SeriesUrl(string id) => $"{BaseUrl}/media/{id}";

    private static string? CoverUrl(JsonElement media)
    {
        if (!media.TryGetArray("covers", out var covers))
        {
            return null;
        }

        var list = covers.EnumerateArray().ToList();
        return (list.Where(c => c.IsTrue("isMainCover")).Concat(list)).Select(c => c.NonBlankOrNull("url")).FirstOrDefault(u => u is not null);
    }

    /// <summary>The synopsis is keyed by language; Portuguese, or else whichever there is.</summary>
    private static string? Synopsis(JsonElement media)
    {
        if (!media.TryGetProperty("synopsis", out var synopsis) || synopsis.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return synopsis.NonBlankOrNull("pt_br")
               ?? synopsis.EnumerateObject().Select(p => JsonRead.Text(p.Value)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
    }

    private static string? FirstTitle(JsonElement hit) =>
        hit.TryGetArray("titles", out var titles)
            ? titles.EnumerateArray().Select(JsonRead.Text).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
            : null;

    /// <summary>
    /// The main title in English, falling back through main title in any language, highest-priority
    /// English title, romanized Japanese, then simply the first title on the series.
    /// </summary>
    private static string? PickTitle(JsonElement media)
    {
        if (!media.TryGetArray("titles", out var rows))
        {
            return null;
        }

        var titles = rows.EnumerateArray().Where(t => t.NonBlankOrNull("title") is not null).ToList();
        var mains = titles.Where(t => t.IsTrue("isMainTitle")).ToList();
        var picked = mains.Where(t => Language(t) == "en")
            .Concat(mains)
            .Concat(titles.Where(t => Language(t) == "en").OrderBy(t => t.Int32OrNull("priority") ?? int.MaxValue))
            .Concat(titles.Where(t => Language(t) == "ja_ro"))
            .Concat(titles)
            .ToList();
        return picked.Count == 0 ? null : picked[0].StringOrNull("title");
    }

    private static string? Language(JsonElement title) => title.StringOrNull("language");

    private async Task<JsonElement> GetDataAsync(string path, CancellationToken ct)
    {
        var url = $"{ApiUrl}/{path}";
        var body = await Client.GetStringAsync(url, ct);
        return Unwrap(url, body).TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
            ? data
            : throw BodyText.Unexpected(url, body);
    }

    private static JsonElement Unwrap(string url, string body)
    {
        var root = JsonRead.ParseOrThrow(body, url);
        return root.ValueKind == JsonValueKind.Object && root.IsTrue("success") ? root : throw BodyText.Unexpected(url, body);
    }
}
