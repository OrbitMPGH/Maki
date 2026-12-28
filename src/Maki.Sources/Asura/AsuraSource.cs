using System.Globalization;
using System.Text.Json;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Asura;

/// <summary>
/// Asura Scans source. Asura is an Astro site backed by a JSON API
/// (api.asurascans.com); we use the API for search, chapter list, and page images.
/// It is manhwa/manhua-focused (Korean/Chinese webtoons), not Japanese manga.
/// The series id is the hashed public slug ("{slug}-{hash}"); the chapter id packs
/// the series slug and raw chapter number as "{slug}|{number}" so GetPagesAsync can
/// rebuild the per-chapter endpoint. Premium chapters whose early-access window
/// hasn't opened serve no pages: they stay listed, and GetPagesAsync raises
/// <see cref="ChapterLockedException"/> with the unlock time so the download retries later.
/// </summary>
public class AsuraSource(IHttpClientFactory httpClientFactory, TimeProvider? clock = null) : ISource
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public const string HttpClientName = "source-asura";

    public string Name => "asura";
    public string DisplayName => "Asura Scans";
    public string BaseUrl => "https://asurascans.com";
    public SourceCapabilities Capabilities => SourceCapabilities.ListsLockedChapters;
    public SourceKind Kind => SourceKind.Scanlator;
    public SourceContent Content => SourceContent.Manhwa | SourceContent.Manhua;

    /// <summary>The site rotates between asurascans.com and asuracomic.net; images sit on the latter.</summary>
    public IReadOnlyList<string> CoverHosts => ["asuracomic.net"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url) =>
        // https://asurascans.com/comics/{slug}-{hash}
        SourceUrl.PathTail(url, BaseUrl, "/comics/", firstSegmentOnly: true);

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"api/series?search={Uri.EscapeDataString(title)}", ct);
        if (!root.TryGetArray("data", out var data))
        {
            return [];
        }

        var results = new List<SourceSeriesResult>();
        foreach (var item in data.EnumerateArray())
        {
            var slug = PublicSlug(item);
            if (string.IsNullOrEmpty(slug))
            {
                continue;
            }

            var name = item.GetString("title");
            var cover = item.TryGetProperty("cover", out var c) ? c.GetString()
                : item.GetString("thumbnail");
            results.Add(new SourceSeriesResult(slug, name ?? "Unknown", $"{BaseUrl}/comics/{slug}", cover));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"api/series/{sourceSeriesId}", ct);
        var data = root.TryGetProperty("series", out var s) ? s
            : root.TryGetProperty("data", out var d) ? d
            : root;

        var title = data.TryGetProperty("title", out var t) ? t.GetString() ?? sourceSeriesId : sourceSeriesId;
        var cover = data.GetString("cover");
        var description = data.TryGetProperty("description", out var desc) ? desc.GetString()
            : data.GetString("summary");
        var status = data.GetString("status");

        return new SourceSeriesDetail(sourceSeriesId, title, $"{BaseUrl}/comics/{sourceSeriesId}", cover, BodyText.Plain(description), status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var root = await JsonRead.GetAsync(Client, $"api/series/{sourceSeriesId}/chapters", ct);
        var rows = root.TryGetArray("data", out var d) ? d
            : root.ValueKind == JsonValueKind.Array ? root
            : default;
        if (rows.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException(
                $"Asura Scans series/{sourceSeriesId}/chapters has no chapter array");
        }

        var chapters = new List<SourceChapter>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("number", out var numberEl))
            {
                continue;
            }

            // Premium chapters are locked until their early-access window passes and serve no
            // pages yet, but still list them: excluding them here would make ChapterSourceResolver
            // report "chapter not listed" at enqueue time and fail the queue item permanently,
            // instead of letting the lock park it until it unlocks.

            var rawNumber = numberEl.ValueKind == JsonValueKind.Number ? numberEl.GetRawText() : numberEl.GetString();
            if (string.IsNullOrEmpty(rawNumber))
            {
                continue;
            }

            var parsed = ChapterNumberParser.Parse(rawNumber);
            if (parsed.Number is null)
            {
                continue;
            }

            var chapterTitle = row.GetString("title");
            // Only a window still open counts: a premium row without one is left to GetPagesAsync, which
            // sees whether the chapter has pages.
            var unlockAt = row.IsTrue("is_premium") && EarlyAccessUntil(row) is { } until && until > _clock.GetUtcNow()
                ? until
                : (DateTimeOffset?)null;

            chapters.Add(new SourceChapter(
                Name,
                sourceSeriesId,
                // GetPagesAsync needs both the series slug and the raw chapter number
                $"{sourceSeriesId}|{rawNumber}",
                rawNumber,
                parsed.Number,
                parsed.Volume,
                Title: string.IsNullOrWhiteSpace(chapterTitle) ? null : chapterTitle,
                Language: "en",
                ReleaseDate: row.UtcDateOrNull("published_at") ?? row.UtcDateOrNull("created_at"),
                Url: $"{BaseUrl}/comics/{sourceSeriesId}/chapter/{rawNumber}",
                Locked: unlockAt is not null,
                UnlockAt: unlockAt));
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        // SourceChapterId is "{series_slug}|{chapter_number}"
        var separator = chapter.SourceChapterId.LastIndexOf('|');
        var seriesSlug = separator >= 0 ? chapter.SourceChapterId[..separator] : chapter.SourceChapterId;
        var number = separator >= 0 ? chapter.SourceChapterId[(separator + 1)..] : chapter.SourceChapterId;

        var root = await JsonRead.GetAsync(Client, $"api/series/{seriesSlug}/chapters/{number}", ct);
        JsonElement ch = default;
        var hasChapter = root.TryGetProperty("data", out var data) && data.TryGetProperty("chapter", out ch);
        if (!hasChapter)
        {
            throw new InvalidOperationException($"Asura Scans series/{seriesSlug}/chapters/{number} has no chapter payload");
        }

        List<PageRequest> pages = ch.TryGetArray("pages", out var pageArray)
            ? pageArray.EnumerateArray()
                .Select(page => page.ValueKind == JsonValueKind.String ? page.GetString() : page.GetString("url"))
                .ToPageRequests(BaseUrl)
            : [];

        // The chapter list endpoint's page_count can go stale before the early-access window
        // actually opens, so a chapter that looked unlocked at sync time can still come back
        // premium-locked with zero pages here. Flag it distinctly so the pipeline retries
        // quietly instead of burning it down to a permanent failure.
        if (pages.Count == 0 &&
            ch.IsTrue("is_premium"))
        {
            throw new ChapterLockedException(
                $"Chapter {number} of {seriesSlug} is still in its early-access window", EarlyAccessUntil(ch));
        }

        return new ChapterPages(pages);
    }

    private static DateTimeOffset? EarlyAccessUntil(JsonElement chapter) =>
        DateTimeOffset.TryParse(
            chapter.StringOrNull("early_access_until"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until)
            ? until
            : null;

    private static string PublicSlug(JsonElement item)
    {
        // public_url is "/comics/{slug}-{hash}"; the hashed slug is what the chapter
        // endpoints expect. Fall back to the bare slug.
        var url = item.GetString("public_url");
        if (url is not null && url.StartsWith("/comics/", StringComparison.Ordinal))
        {
            return url["/comics/".Length..].Trim('/');
        }

        return item.TryGetProperty("slug", out var s) ? s.GetString() ?? string.Empty : string.Empty;
    }
}
