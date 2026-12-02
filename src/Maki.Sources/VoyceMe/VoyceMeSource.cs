using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.VoyceMe;

/// <summary>
/// Voyce.me, an official English webcomic platform with a public Hasura GraphQL endpoint. The series
/// id is the slug and the chapter id is the numeric chapter id. Queries follow the Keiyoushi VoyceMe
/// extension and zzyil/AIO-Webtoon-Downloader (both GPLv3). A chapter behind an active coin lock is
/// listed as locked, since the API hands out its images anyway.
/// </summary>
public partial class VoyceMeSource(IHttpClientFactory httpClientFactory, TimeProvider? clock = null) : ISource
{
    public const string HttpClientName = "source-voyceme";
    public const string StaticUrl = "https://dlkfxmdtxtzpb.cloudfront.net/";

    private const string SeriesFilter = "publish: { _eq: 1 }, type: { id: { _in: [2, 4] } }";

    private const string ChapterFields = "id title publish publish_date created_at is_deleted locks { is_active start_date end_date }";

    private const string SearchQuery =
        "query($search: String!) { voyce_series(where: { " + SeriesFilter + ", title: { _ilike: $search } }, " +
        "order_by: [{ views_counts: { count: desc_nulls_last } }], limit: 25) " +
        "{ slug title thumbnail description author { username } } }";

    private const string DetailQuery =
        "query($slug: String!) { voyce_series(where: { " + SeriesFilter + ", slug: { _eq: $slug } }, limit: 1) " +
        "{ slug title thumbnail description status } }";

    private const string ChaptersQuery =
        "query($slug: String!) { voyce_series(where: { " + SeriesFilter + ", slug: { _eq: $slug } }, limit: 1) " +
        "{ slug chapters(order_by: [{ order: asc }]) { " + ChapterFields + " } } }";

    private const string PagesQuery =
        "query($chapterId: Int!) { voyce_chapters(where: { id: { _eq: $chapterId } }) { " + ChapterFields + " } " +
        "voyce_chapter_images(where: { chapter_id: { _eq: $chapterId } }, order_by: { sort_order: asc }) { image } }";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public string Name => "voyceme";
    public string DisplayName => "Voyce.me";
    public string BaseUrl => "https://www.voyce.me";
    public SourceCapabilities Capabilities => SourceCapabilities.ListsLockedChapters;
    public SourceKind Kind => SourceKind.Official;
    public SourceContent Content => SourceContent.Webtoon;
    public IReadOnlyList<string> CoverHosts => ["dlkfxmdtxtzpb.cloudfront.net"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var data = await QueryAsync(SearchQuery, new { search = $"%{title.Trim()}%" }, ct);
        return Series(data)
            .Select(s => (Slug: JsonRead.Property(s, "slug"), Row: s))
            .Where(s => !string.IsNullOrEmpty(s.Slug))
            .Select(s => new SourceSeriesResult(
                s.Slug!,
                JsonRead.Property(s.Row, "title")?.Trim() ?? s.Slug!,
                SeriesUrl(s.Slug!),
                Asset(JsonRead.Property(s.Row, "thumbnail")),
                PlainText(JsonRead.Property(s.Row, "description")),
                Author: s.Row.TryGetProperty("author", out var a) ? JsonRead.Property(a, "username") : null))
            .ToList();
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var data = await QueryAsync(DetailQuery, new { slug = sourceSeriesId }, ct);
        var series = Series(data).FirstOrDefault();
        if (series.ValueKind != JsonValueKind.Object)
        {
            throw new HttpRequestException($"Voyce.me has no series {sourceSeriesId}", null, HttpStatusCode.NotFound);
        }

        return new SourceSeriesDetail(
            sourceSeriesId,
            JsonRead.Property(series, "title")?.Trim() ?? sourceSeriesId,
            SeriesUrl(sourceSeriesId),
            Asset(JsonRead.Property(series, "thumbnail")),
            PlainText(JsonRead.Property(series, "description")),
            JsonRead.Property(series, "status"));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var data = await QueryAsync(ChaptersQuery, new { slug = sourceSeriesId }, ct);
        var series = Series(data).FirstOrDefault();
        if (series.ValueKind != JsonValueKind.Object)
        {
            throw new HttpRequestException($"Voyce.me has no series {sourceSeriesId}", null, HttpStatusCode.NotFound);
        }

        if (!series.TryGetProperty("chapters", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"Voyce.me series {sourceSeriesId} has no chapter array");
        }

        var now = _clock.GetUtcNow();
        var listed = new List<(string Id, string Title, DateTimeOffset? Released, LockWindow? Lock)>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = JsonRead.Property(row, "id");
            var title = JsonRead.Property(row, "title")?.Trim();
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title) || Unavailable(row, now) is not null)
            {
                continue;
            }

            listed.Add((id, title, Released(row), ActiveLock(row, now)));
        }

        // Numbers come from the titles in the site's own order; a repeat is listed unnumbered under its
        // title, and "S2 Episode 1" keeps its season as the volume.
        var numbers = EpisodeTitles.Numbers(listed.Select(c => c.Title).ToList());
        var titles = EpisodeTitles.DistinctUnnumbered(
            listed.Select((c, i) => (numbers[i].Number, Volume: numbers[i].Season, c.Title)).ToList());

        var chapters = listed.Select((c, i) => new SourceChapter(
            Name,
            sourceSeriesId,
            c.Id,
            c.Title,
            numbers[i].Number,
            numbers[i].Season,
            titles[i],
            "en",
            c.Released?.UtcDateTime,
            $"{SeriesUrl(sourceSeriesId)}/{c.Id}",
            Locked: c.Lock is not null,
            UnlockAt: c.Lock?.EndsAt));
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        if (!int.TryParse(chapter.SourceChapterId, NumberStyles.None, CultureInfo.InvariantCulture, out var chapterId))
        {
            throw new ArgumentException($"Voyce.me chapter id must be numeric, got '{chapter.SourceChapterId}'");
        }

        var data = await QueryAsync(PagesQuery, new { chapterId }, ct);
        if (!data.TryGetProperty("voyce_chapters", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"Voyce.me chapter {chapterId} answered without voyce_chapters");
        }

        var row = rows.EnumerateArray().FirstOrDefault(r => JsonRead.Property(r, "id") == chapterId.ToString(CultureInfo.InvariantCulture));
        if (row.ValueKind != JsonValueKind.Object)
        {
            throw new HttpRequestException($"Voyce.me has no chapter {chapterId}", null, HttpStatusCode.NotFound);
        }

        // The pages are only handed out once the chapter is known to be published and free: the API
        // serves a locked chapter's images too, so missing lock data is a failure, not a pass.
        if (!row.TryGetProperty("locks", out var locks) || locks.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"Voyce.me chapter {chapterId} answered without its locks");
        }

        var now = _clock.GetUtcNow();
        switch (Unavailable(row, now))
        {
            case Availability.Gone:
                throw new HttpRequestException($"Voyce.me chapter {chapterId} is unpublished or deleted", null, HttpStatusCode.NotFound);
            case Availability.Scheduled:
                throw new ChapterLockedException($"Voyce.me chapter {chapterId} is not out yet", Released(row));
        }

        if (ActiveLock(row, now) is { } lockInfo)
        {
            throw new ChapterLockedException($"Voyce.me chapter {chapterId} is locked", lockInfo.EndsAt);
        }

        if (!data.TryGetProperty("voyce_chapter_images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"Voyce.me chapter {chapterId} answered without an image list");
        }

        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/" };
        var pages = images.EnumerateArray()
            .Select(i => Asset(JsonRead.Property(i, "image")))
            .Where(u => u is not null)
            .Select(u => new PageRequest(u!, headers))
            .ToList();
        return new ChapterPages(pages);
    }

    private enum Availability
    {
        Gone,
        Scheduled
    }

    /// <summary>Why a chapter row cannot be read now, or null when it is published and out.</summary>
    private static Availability? Unavailable(JsonElement row, DateTimeOffset now)
    {
        if (JsonRead.Property(row, "publish") != "1" ||
            (row.TryGetProperty("is_deleted", out var deleted) && deleted.ValueKind == JsonValueKind.True))
        {
            return Availability.Gone;
        }

        return Released(row) > now ? Availability.Scheduled : null;
    }

    private static DateTimeOffset? Released(JsonElement row) =>
        Date(JsonRead.Property(row, "publish_date")) ?? Date(JsonRead.Property(row, "created_at"));

    private sealed record LockWindow(DateTimeOffset? EndsAt);

    /// <summary>
    /// A lock that is switched on and whose window covers now. One with no end is a paywall that a
    /// logged-out client never gets past, so its chapter stays locked.
    /// </summary>
    private static LockWindow? ActiveLock(JsonElement chapter, DateTimeOffset now)
    {
        if (!chapter.TryGetProperty("locks", out var locks) || locks.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in locks.EnumerateArray())
        {
            if (!entry.TryGetProperty("is_active", out var active) || active.ValueKind != JsonValueKind.True)
            {
                continue;
            }

            var start = Date(JsonRead.Property(entry, "start_date"));
            var end = Date(JsonRead.Property(entry, "end_date"));
            if ((start is null || start <= now) && (end is null || end > now))
            {
                return new LockWindow(end);
            }
        }

        return null;
    }

    private async Task<JsonElement> QueryAsync(string query, object variables, CancellationToken ct)
    {
        using var response = await Client.PostAsJsonAsync(string.Empty, new { query, variables }, ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = document.RootElement;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            throw new InvalidOperationException($"Voyce.me GraphQL error: {JsonRead.Property(errors[0], "message")}");
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("Voyce.me GraphQL answered without data");
        }

        return data.Clone();
    }

    private static IEnumerable<JsonElement> Series(JsonElement data) =>
        data.TryGetProperty("voyce_series", out var series) && series.ValueKind == JsonValueKind.Array
            ? series.EnumerateArray()
            : throw new InvalidOperationException("Voyce.me GraphQL answered without voyce_series");

    private string SeriesUrl(string slug) => $"{BaseUrl}/series/{slug}";

    private static string? Asset(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null
        : path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
          path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? path
        : StaticUrl + string.Join('/', path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));

    /// <summary>Hasura sends timestamptz with an offset and timestamp without one, which is UTC.</summary>
    private static DateTimeOffset? Date(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;

    private static string? PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        // The API sends the description's markup entity-encoded ("&#x3C;p&#x3E;").
        var text = WebUtility.HtmlDecode(HtmlTag().Replace(WebUtility.HtmlDecode(html), " "));
        return Whitespace().Replace(text, " ").Trim() is { Length: > 0 } clean ? clean : null;
    }

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
