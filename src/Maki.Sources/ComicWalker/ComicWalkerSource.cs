using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.ComicWalker;

/// <summary>
/// KadoComi (formerly Comic Walker): Kadokawa's official free-manga site. A private,
/// unversioned JSON API behind CloudFront; a plain browser-UA client is enough, no
/// challenge. Search only matches Japanese text (romaji gets zero hits), so auto-match
/// works only for series whose stored title is Japanese.
///
/// Most episodes are inactive at any moment (paid until a later free campaign), so the
/// chapter list only ever shows the free window: the first couple plus the newest few.
/// That is correct behaviour, not a bug.
///
/// Pages are served XOR-encrypted per page (drmHash), the same scheme MANGA Plus uses,
/// so they ride PageRequest.XorKeyHex and are decrypted by the downloader.
/// </summary>
public partial class ComicWalkerSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-comicwalker";

    [GeneratedRegex(@"^KC_\d+_S$")]
    private static partial Regex SeriesIdPattern();

    public string Name => "comicwalker";
    public string DisplayName => "KadoComi (Comic Walker)";
    public string BaseUrl => "https://comic-walker.com";
    public SourceCapabilities Capabilities => SourceCapabilities.FreeWindowListing;
    public SourceKind Kind => SourceKind.Official;
    /// <summary>The API gives the episode's <c>updateDate</c>, not its publication.</summary>
    public bool ReleaseDatesAreReliable => false;
    public IReadOnlyList<string> SupportedLanguages => ["ja"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var tail = UrlText.OnlySegmentAfter(url, BaseUrl, "/detail/");
        return tail is not null && SeriesIdPattern().IsMatch(tail) ? tail : null;
    }

    private const int SearchPageSize = 30;
    private const int SearchResultCap = 500;
    // The 500-result cap limits how far this walks (a query the server ignores offset for, or a
    // wildly over-broad keyword, must not page forever), not how many results a single page holds.
    private const int MaxPages = SearchResultCap / SearchPageSize;

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var results = new List<SourceSeriesResult>();
        var seenCodes = new HashSet<string>();
        var encodedTitle = Uri.EscapeDataString(title);
        var offset = 0;

        for (var page = 0; page < MaxPages; page++)
        {
            var url = $"api/search/keywords?keywords={encodedTitle}&limit={SearchPageSize}&offset={offset}";
            var (body, root) = await GetJsonAsync(url, ct);
            if (!root.TryGetArray("result", out var result))
            {
                throw BodyText.Unexpected(url, body);
            }

            var pageCount = 0;
            var added = 0;
            foreach (var item in result.EnumerateArray())
            {
                pageCount++;
                var code = item.GetString("code");
                if (string.IsNullOrEmpty(code) || !seenCodes.Add(code))
                {
                    continue;
                }

                added++;
                var seriesTitle = item.GetString("title");
                results.Add(new SourceSeriesResult(code, seriesTitle ?? code, $"{BaseUrl}/detail/{code}", Cover(item)));
            }

            // A short page means the server has nothing left; a page that adds nothing new means
            // the server is ignoring offset (or looping back around) and repeating itself, so
            // walking further would only re-fetch what's already in results.
            if (pageCount < SearchPageSize || added == 0)
            {
                break;
            }

            offset += pageCount;
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var (_, _, root) = await GetWorkAsync(sourceSeriesId, ct);
        var work = root.GetProperty("work");

        var title = work.GetString("title");
        var summary = work.GetString("summary");
        var status = work.GetString("serializationStatus");

        return new SourceSeriesDetail(
            sourceSeriesId,
            title ?? sourceSeriesId,
            $"{BaseUrl}/detail/{sourceSeriesId}",
            Cover(work),
            summary,
            status switch
            {
                "ongoing" => "Ongoing",
                "finished" => "Completed",
                _ => null
            });
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var (url, body, root) = await GetWorkAsync(sourceSeriesId, ct);
        var work = root.GetProperty("work");
        var language = work.GetString("language");
        language = string.IsNullOrEmpty(language) ? "ja" : language;

        // A present but empty "result" is a real zero-chapter answer and must still return [].
        // Anything else (no latestEpisodes, or result missing/not an array) is an unexpected
        // shape: returning [] here would read to ChapterSyncService as a successful sync and
        // silently clear the mapping's chapter snapshot.
        if (!root.TryGetProperty("latestEpisodes", out var latestEpisodes) ||
            !latestEpisodes.TryGetArray("result", out var episodes))
        {
            throw BodyText.Unexpected(url, body);
        }

        var sections = SectionNumbers(episodes);

        var chapters = new List<SourceChapter>();
        foreach (var episode in episodes.EnumerateArray())
        {
            // Only free-to-read regular episodes. "pr" is site announcements, and an
            // inactive episode is paid until a later campaign frees it; the next sync
            // picks those up once isActive flips.
            var type = episode.GetString("type");
            var isActive = episode.IsTrue("isActive");
            if (type != "normal" || !isActive)
            {
                continue;
            }

            var id = episode.GetString("id");
            var code = episode.GetString("code");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(code))
            {
                // Passed the type == "normal" && isActive gate, so this episode is eligible and
                // should be downloadable. A missing id/code here is a broken response, not
                // something to silently drop.
                throw BodyText.Unexpected(url, body);
            }

            var episodeTitle = episode.GetString("title");
            if (string.IsNullOrEmpty(episodeTitle))
            {
                // An empty title is a real (if rare) shape, unlike a missing id/code - fall back to
                // something displayable instead of stopping the whole series sync over it.
                episodeTitle = EpisodeNo(episode)?.ToString(CultureInfo.InvariantCulture) ?? code;
            }

            var subTitle = episode.GetString("subTitle");
            var displayTitle = string.IsNullOrEmpty(subTitle) ? episodeTitle : $"{episodeTitle} - {subTitle}";

            DateTime? releaseDate = episode.UtcDateOrNull("updateDate");

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                id,
                episodeTitle,
                ChapterNumberParser.Parse(episodeTitle).NumberWithPart ??
                    (sections.TryGetValue(id, out var section) ? section : null),
                Volume: null,
                Title: displayTitle,
                Language: language,
                ReleaseDate: releaseDate,
                Url: $"{BaseUrl}/detail/{sourceSeriesId}/episodes/{code}"));
        }

        return SourceChapterList.Normalize(chapters);
    }

    private static int? EpisodeNo(JsonElement episode) =>
        episode.TryGetProperty("internal", out var internalEl) &&
        internalEl.TryGetProperty("episodeNo", out var no) && no.ValueKind == JsonValueKind.Number
            ? no.GetInt32()
            : null;

    /// <summary>
    /// The numbers of episodes labelled by section, by episode id. The oldest episode of a section has it and
    /// the others stay unnumbered, since all but one of several under one number would be dropped. Paid
    /// episodes count, so no number changes when an episode comes out or its free window closes.
    /// </summary>
    private static Dictionary<string, decimal> SectionNumbers(JsonElement episodes)
    {
        var numbers = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var normal = episodes.EnumerateArray().Where(e => e.GetString("type") == "normal").ToList();
        var taken = normal
            .Select(e => ChapterNumberParser.Parse(e.GetString("title")).NumberWithPart)
            .OfType<decimal>()
            .ToHashSet();

        // The site lists the newest first.
        foreach (var episode in Enumerable.Reverse(normal).OrderBy(e => EpisodeNo(e) ?? 0))
        {
            if (episode.GetString("id") is { Length: > 0 } id &&
                ChapterNumberParser.ParseSection(episode.GetString("title")).NumberWithPart is { } section && taken.Add(section))
            {
                numbers[id] = section;
            }
        }

        return numbers;
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var url = $"api/contents/viewer?episodeId={Uri.EscapeDataString(chapter.SourceChapterId)}&imageSizeType=width:1284";
        var (body, root) = await GetJsonAsync(url, ct);
        if (!root.TryGetArray("manuscripts", out var manuscripts))
        {
            throw BodyText.Unexpected(url, body);
        }

        if (manuscripts.GetArrayLength() == 0)
        {
            throw new ChapterLockedException(
                $"Episode {chapter.SourceChapterId} has no free pages (its free window closed)");
        }

        var pages = new List<(int Page, PageRequest Request)>();
        foreach (var manuscript in manuscripts.EnumerateArray())
        {
            var drmMode = manuscript.GetString("drmMode");
            if (drmMode != "xor")
            {
                throw new NotSupportedException(
                    $"Unsupported drmMode '{drmMode}' on episode {chapter.SourceChapterId}");
            }

            var page = manuscript.TryGetProperty("page", out var pageEl) ? JsonRead.Int(pageEl) ?? 0 : 0;
            var imageUrl = manuscript.GetString("drmImageUrl");
            var drmHash = manuscript.GetString("drmHash");
            if (string.IsNullOrEmpty(imageUrl) || string.IsNullOrEmpty(drmHash))
            {
                throw BodyText.Unexpected(url, body);
            }

            pages.Add((page, new PageRequest(imageUrl, Headers: null, XorKeyHex: drmHash)));
        }

        return new ChapterPages(pages.OrderBy(p => p.Page).Select(p => p.Request).ToList());
    }

    private static string? Cover(JsonElement item)
    {
        if (item.TryGetProperty("bookCover", out var bookCover) && bookCover.GetString() is { Length: > 0 } cover)
        {
            return cover;
        }

        return item.GetString("originalThumbnail");
    }

    private async Task<(string Url, string Body, JsonElement Root)> GetWorkAsync(string workCode, CancellationToken ct)
    {
        var url = $"api/contents/details/work?workCode={Uri.EscapeDataString(workCode)}";
        var (body, root) = await GetJsonAsync(url, ct);
        if (!root.TryGetProperty("work", out _))
        {
            throw BodyText.Unexpected(url, body);
        }

        return (url, body, root);
    }

    private async Task<(string Body, JsonElement Root)> GetJsonAsync(string url, CancellationToken ct)
    {
        var body = await Client.GetStringAsync(url, ct);
        return (body, JsonRead.ParseOrThrow(body, url));
    }
}
