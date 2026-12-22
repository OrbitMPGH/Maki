using System.Globalization;
using System.Net;
using System.Text.Json;
using Maki.Core.Http.Proxy;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaTube;

/// <summary>
/// Manga-Tube (manga-tube.me), German scanlations, plain JSON API. Every request, API included,
/// is first challenged by a home-grown arithmetic anti-bot check (see <see cref="MangaTubeSession"/>);
/// once solved, the resulting <c>__mtbpass</c> cookie is reused for the life of the process.
/// Series id is the slug ("one_piece"); chapter id is the numeric chapter id as a string.
/// Licensed titles either shorten their public chapter list (<c>limitChapters</c>) or 401 the
/// chapters call entirely (<c>{"error":["licence-check"]}</c>). The latter is a stable site
/// state and reads as zero chapters. A mapping that already has chapter links then fails its
/// sync with the generic "listed no chapters" error and keeps its previous list.
/// </summary>
public class MangaTubeSource(IHttpClientFactory httpClientFactory, ISourceProxyResolver? proxies = null) : ISource
{
    public const string HttpClientName = "source-mangatube";

    private readonly MangaTubeSession _session = new(httpClientFactory, HttpClientName, "mangatube", proxies);

    public string Name => "mangatube";
    public string DisplayName => "Manga-Tube";
    public string BaseUrl => "https://manga-tube.me";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public IReadOnlyList<string> SupportedLanguages => ["de"];
    public IReadOnlyList<string> CoverHosts => ["mtcdn.org"];

    /// <summary>For the live-harness report: whether the challenge was solved and the pass expiry.</summary>
    public (bool Solved, DateTimeOffset? ExpiresAt) ChallengeState => (_session.ChallengeSolved, _session.PassExpiresAt);

    private static readonly TimeZoneInfo BerlinTimeZone = ResolveBerlinTimeZone();

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/series/");
        return tail is not null && !tail.Contains('/') ? tail : null;
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"api/manga/quick-search?query={Uri.EscapeDataString(title)}", null, ct);
        if (!root.TryGetArray("data", out var data))
        {
            return [];
        }

        var results = new List<SourceSeriesResult>();
        foreach (var item in data.EnumerateArray())
        {
            var slug = item.GetString("slug");
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            var name = item.GetString("title");
            var cover = item.GetString("cover");
            var url = item.GetString("url");

            results.Add(new SourceSeriesResult(
                slug,
                string.IsNullOrWhiteSpace(name) ? slug : name,
                string.IsNullOrEmpty(url) ? $"{BaseUrl}/series/{slug}" : $"{BaseUrl}{url}",
                cover));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await GetJsonAsync($"api/manga/{sourceSeriesId}", SeriesHeaders(sourceSeriesId), ct);
        var manga = root.TryGetProperty("data", out var d) && d.TryGetProperty("manga", out var m) ? m : root;

        var title = manga.GetString("title");
        var cover = manga.GetString("cover");
        var description = manga.GetString("description");
        var status = manga.TryGetProperty("status", out var s) ? MapStatus(s) : null;

        return new SourceSeriesDetail(
            sourceSeriesId,
            string.IsNullOrWhiteSpace(title) ? sourceSeriesId : title,
            $"{BaseUrl}/series/{sourceSeriesId}",
            cover,
            string.IsNullOrWhiteSpace(description) ? null : description,
            status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var path = $"api/manga/{sourceSeriesId}/chapters";
        var response = await _session.SendAsync(HttpMethod.Get, path, SeriesHeaders(sourceSeriesId), ct);

        // A fully licensed-out title 401s here rather than 200ing an empty list. That is a
        // stable site state (the title lost its public chapters, not a broken request), so it
        // reads as zero chapters. ChapterSyncService keeps the previous links when a mapping
        // that has some lists nothing, which is the intended result here too.
        if (response.Status == HttpStatusCode.Unauthorized)
        {
            return [];
        }

        response.EnsureSuccess(path);
        var root = response.AsJson();
        var rows = root.TryGetProperty("data", out var d) && d.TryGetArray("chapters", out var c)
            ? c
            : default;
        if (rows.ValueKind != JsonValueKind.Array)
        {
            // An empty list here would wipe every stored chapter link for the series.
            throw new InvalidOperationException($"Manga-Tube response for {path} has no data.chapters array.");
        }

        var chapters = new List<SourceChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var idEl))
            {
                continue;
            }

            var hidden = row.IsTrue("hidden");
            var published = !row.TryGetProperty("published", out var publishedEl) || publishedEl.ValueKind != JsonValueKind.False;
            if (hidden || !published)
            {
                continue;
            }

            var chapterId = idEl.ValueKind == JsonValueKind.Number
                ? idEl.GetInt64().ToString(CultureInfo.InvariantCulture)
                : idEl.GetString();
            if (string.IsNullOrEmpty(chapterId))
            {
                continue;
            }

            var number = row.Int32OrNull("number") ?? 0;
            var subNumber = row.Int32OrNull("subNumber") ?? 0;
            var volume = row.Int32OrNull("volume") ?? 0;
            var name = row.GetString("name");
            var publishedAt = row.GetString("publishedAt");

            // Keiyoushi's convention: a non-zero subNumber is appended as a decimal ("12.1").
            var numberRaw = subNumber == 0
                ? number.ToString(CultureInfo.InvariantCulture)
                : $"{number}.{subNumber}";

            var parsed = ChapterNumberParser.Parse(numberRaw, volume > 0 ? volume.ToString(CultureInfo.InvariantCulture) : null);

            var chapterTitle = string.IsNullOrWhiteSpace(name) ? null : name;
            if (parsed.Number is null && chapterTitle is null)
            {
                // ChapterIdentity dedupes null-number chapters by Title; a null Title here
                // would collapse every unparseable chapter of this series into one row.
                chapterTitle = $"Chapter {numberRaw}";
            }

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                chapterId,
                numberRaw,
                parsed.Number,
                parsed.Volume,
                Title: chapterTitle,
                Language: "de",
                ReleaseDate: ParseReleaseDate(publishedAt),
                Url: $"{BaseUrl}/series/{sourceSeriesId}/read/{chapterId}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var path = $"api/manga/{chapter.SourceSeriesId}/chapter/{chapter.SourceChapterId}";
        var response = await _session.SendAsync(HttpMethod.Get, path, SeriesHeaders(chapter.SourceSeriesId), ct);

        if (response.Status == HttpStatusCode.Unauthorized)
        {
            throw new ChapterLockedException(
                $"Chapter {chapter.NumberRaw} of {chapter.SourceSeriesId} is licence-restricted on Manga-Tube.");
        }

        response.EnsureSuccess(path);
        var root = response.AsJson();
        var pageArray = root.TryGetProperty("data", out var d) &&
                        d.TryGetProperty("chapter", out var ch) &&
                        ch.TryGetArray("pages", out var p)
            ? p
            : default;

        var ordered = new List<(int Page, string Url)>();
        if (pageArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var page in pageArray.EnumerateArray())
            {
                var pageNumber = page.Int32OrNull("page") ?? int.MaxValue;

                var url = page.GetString("url");
                if (string.IsNullOrEmpty(url))
                {
                    url = page.GetString("alt_source");
                }

                if (!string.IsNullOrEmpty(url))
                {
                    ordered.Add((pageNumber, url));
                }
            }
        }

        var headers = PageRequests.RefererHeader(BaseUrl);
        var pages = ordered
            .OrderBy(page => page.Page)
            .Select(page => new PageRequest(page.Url, headers))
            .ToList();

        if (pages.Count == 0)
        {
            throw new ChapterLockedException(
                $"Chapter {chapter.NumberRaw} of {chapter.SourceSeriesId} has no pages on Manga-Tube.");
        }

        return new ChapterPages(pages);
    }

    private static Dictionary<string, string> SeriesHeaders(string sourceSeriesId) => new()
    {
        ["Referer"] = $"https://manga-tube.me/series/{sourceSeriesId}",
        ["Use-Parameter"] = "manga_slug",
    };

    private async Task<JsonElement> GetJsonAsync(string path, IReadOnlyDictionary<string, string>? headers, CancellationToken ct)
    {
        var response = await _session.SendAsync(HttpMethod.Get, path, headers, ct);
        response.EnsureSuccess(path);
        return response.AsJson();
    }

    private static string? MapStatus(JsonElement statusEl)
    {
        if (statusEl.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return statusEl.GetInt32() switch
        {
            1 => "Ongoing",
            2 => "Completed",
            _ => null,
        };
    }

    /// <summary>publishedAt carries no timezone; the site is German, so treated as Europe/Berlin
    /// and converted to UTC. Falls back to UTC itself if the host has no timezone database.</summary>
    internal static DateTime? ParseReleaseDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!DateTime.TryParseExact(
                raw, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return null;
        }

        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        // A time in the hour the clocks skip in spring does not exist in Berlin, and converting it throws,
        // which failed the whole listing; read it as the hour after.
        if (BerlinTimeZone.IsInvalidTime(unspecified))
        {
            unspecified = unspecified.AddHours(1);
        }

        return TimeZoneInfo.ConvertTimeToUtc(unspecified, BerlinTimeZone);
    }

    private static TimeZoneInfo ResolveBerlinTimeZone()
    {
        foreach (var id in new[] { "Europe/Berlin", "W. Europe Standard Time" })
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(id);
            }
            catch (TimeZoneNotFoundException)
            {
            }
            catch (InvalidTimeZoneException)
            {
            }
        }

        return TimeZoneInfo.Utc;
    }
}
