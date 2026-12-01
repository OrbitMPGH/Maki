using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.MangaTaro;

/// <summary>
/// MangaTaro (mangataro.org), an English aggregator on WordPress with its own JSON endpoints under
/// <c>/auth/</c>. The series id is the numeric WordPress post id, which the chapter list needs; the
/// chapter id is the site's chapter id, which the page endpoint takes. The chapter list is signed with
/// an hourly token, ported from the Keiyoushi MangaTaro extension and zzyil/AIO-Webtoon-Downloader
/// (both GPLv3).
/// </summary>
public partial class MangaTaroSource(IHttpClientFactory httpClientFactory, TimeProvider? clock = null) : ISource
{
    public const string HttpClientName = "source-mangataro";
    private const int ChapterPageSize = 500;
    private const int MaxChapterPages = 20;

    /// <summary>The long dash the site puts between chapter and group, which its group field sometimes keeps.</summary>
    private const char Dash = (char)0x2014;
    private static readonly string DashText = Dash.ToString();

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>How far the server's clock runs ahead of ours, in ticks; shared by concurrent listings.</summary>
    private long _serverOffsetTicks;

    public string Name => "mangataro";
    public string DisplayName => "MangaTaro";
    public string BaseUrl => "https://mangataro.org";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;

    /// <summary>The listing only says "3 days ago".</summary>
    public bool ReleaseDatesAreReliable => false;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public async ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default)
    {
        var marker = url.AbsolutePath.StartsWith("/manga/", StringComparison.OrdinalIgnoreCase) ? "/manga/"
            : url.AbsolutePath.StartsWith("/read/", StringComparison.OrdinalIgnoreCase) ? "/read/"
            : null;
        if (marker is null || SourceUrl.PathTail(url, BaseUrl, marker, firstSegmentOnly: true) is not { } slug)
        {
            return null;
        }

        try
        {
            var html = await Client.GetStringAsync($"manga/{Uri.EscapeDataString(slug)}", ct);
            var match = MangaIdAttribute().Match(html);
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        using var response = await Client.PostAsJsonAsync("auth/search", new { query = title.Trim(), limit = 25 }, ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!document.RootElement.TryGetProperty("results", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var results = new List<SourceSeriesResult>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = JsonRead.Property(row, "id");
            var slug = JsonRead.Property(row, "slug");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(slug) ||
                string.Equals(JsonRead.Property(row, "type"), "Novel", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var authors = row.TryGetProperty("authors", out var a) && a.ValueKind == JsonValueKind.Array
                ? string.Join(", ", a.EnumerateArray().Select(JsonRead.Text).Where(n => !string.IsNullOrWhiteSpace(n)))
                : null;
            results.Add(new SourceSeriesResult(
                id,
                Decode(JsonRead.Property(row, "title")) ?? slug,
                SeriesUrl(slug),
                JsonRead.Property(row, "thumbnail"),
                Decode(JsonRead.Property(row, "description")),
                Author: string.IsNullOrEmpty(authors) ? null : authors));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        RequireNumeric(sourceSeriesId, "series");
        var root = await JsonRead.GetAsync(Client, $"wp-json/wp/v2/manga/{sourceSeriesId}?_embed", ct);
        var slug = JsonRead.Property(root, "slug") ?? sourceSeriesId;
        var title = root.TryGetProperty("title", out var t) ? Decode(JsonRead.Property(t, "rendered")) : null;
        var content = root.TryGetProperty("content", out var c) ? JsonRead.Property(c, "rendered") : null;
        string? cover = null;
        if (root.TryGetProperty("_embedded", out var embedded) &&
            embedded.TryGetProperty("wp:featuredmedia", out var media) && media.ValueKind == JsonValueKind.Array)
        {
            cover = media.EnumerateArray().Select(m => JsonRead.Property(m, "source_url")).FirstOrDefault(u => u is not null);
        }

        return new SourceSeriesDetail(sourceSeriesId, title ?? slug, SeriesUrl(slug), cover, PlainText(content));
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        RequireNumeric(sourceSeriesId, "series");
        var chapters = new List<SourceChapter>();
        var rowCount = 0;
        for (var page = 0; ; page++)
        {
            if (page >= MaxChapterPages)
            {
                // A listing is taken as complete, so stopping early would drop every later chapter's link.
                throw new InvalidOperationException(
                    $"MangaTaro manga-chapters for {sourceSeriesId} still had more after {MaxChapterPages * ChapterPageSize} chapters");
            }

            var root = await ChapterPageAsync(sourceSeriesId, page * ChapterPageSize, ct);
            if (!root.TryGetProperty("chapters", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} has no chapter array");
            }

            if (!root.TryGetProperty("has_more", out var more) || more.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} has no has_more flag");
            }

            var count = 0;
            foreach (var row in rows.EnumerateArray())
            {
                count++;
                if (ChapterOf(sourceSeriesId, row) is { } chapter)
                {
                    chapters.Add(chapter);
                }
            }

            rowCount += count;

            // An empty page that still claims more has nothing further to give; the extension stops there too.
            if (more.ValueKind == JsonValueKind.False || count == 0)
            {
                break;
            }
        }

        if (rowCount > 0 && chapters.Count == 0)
        {
            throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} listed no usable chapter (id, number and language)");
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        RequireNumeric(chapter.SourceChapterId, "chapter");
        var path = $"auth/chapter-content?chapter_id={chapter.SourceChapterId}";
        var root = await JsonRead.GetAsync(Client, path, ct);
        if (!root.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"MangaTaro {path} has no image list");
        }

        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/" };
        var pages = images.EnumerateArray()
            .Select(JsonRead.Text)
            .Where(u => !string.IsNullOrWhiteSpace(u) && !IsSiteAsset(u!))
            .Select(u => new PageRequest(u!, headers))
            .ToList();
        return new ChapterPages(pages);
    }

    private SourceChapter? ChapterOf(string sourceSeriesId, JsonElement row)
    {
        var id = JsonRead.Property(row, "id");
        var raw = JsonRead.Property(row, "chapter")?.Trim();
        var language = JsonRead.Property(row, "language")?.Trim();

        // A row that does not say its language is left out rather than guessed as English.
        if (id is null || !IsNumeric(id) || string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(language))
        {
            return null;
        }

        var parsed = ChapterNumberParser.Parse(raw);
        var title = Decode(JsonRead.Property(row, "title"))?.Trim();
        var group = Decode(JsonRead.Property(row, "group_name"))?.Trim().Trim(Dash).Trim();
        return new SourceChapter(
            Name,
            sourceSeriesId,
            id,
            raw,
            parsed.Number,
            parsed.Volume,
            IsPlaceholder(title) ? null : title,
            language,
            RelativeDate.Parse(JsonRead.Property(row, "date")),
            JsonRead.Property(row, "url"),
            IsPlaceholder(group) ? null : group);
    }

    /// <summary>
    /// One page of the signed chapter list. The token is accepted only near the server's clock, so a
    /// 403 is retried once with the offset read from the server's Date header.
    /// </summary>
    private async Task<JsonElement> ChapterPageAsync(string mangaId, int offset, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var offsetNow = _clock.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _serverOffsetTicks));
            using var response = await Client.GetAsync(ChapterListPath(mangaId, offset, offsetNow), ct);
            if (response.StatusCode == HttpStatusCode.Forbidden && attempt == 0 && response.Headers.Date is { } serverNow)
            {
                Interlocked.Exchange(ref _serverOffsetTicks, (serverNow - _clock.GetUtcNow()).Ticks);
                continue;
            }

            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return document.RootElement.Clone();
        }
    }

    internal static string ChapterListPath(string mangaId, int offset, DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds();
        var secret = $"mng_ch_{now.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)}";
        var token = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{seconds}{secret}")))[..16];
        return $"auth/manga-chapters?manga_id={Uri.EscapeDataString(mangaId)}&offset={offset}&limit={ChapterPageSize}" +
               $"&order=DESC&_t={token}&_ts={seconds}";
    }

    /// <summary>Site artwork the reader page shows beside a chapter (group avatars, the mascot, banners).</summary>
    private static bool IsSiteAsset(string url) =>
        url.Contains("/group-avatars/", StringComparison.OrdinalIgnoreCase) ||
        url.Contains("tarop.png", StringComparison.OrdinalIgnoreCase);

    private string SeriesUrl(string slug) => $"{BaseUrl}/manga/{slug}";

    private static bool IsNumeric(string value) => value.Length is > 0 and <= 18 && value.All(char.IsAsciiDigit);

    private static void RequireNumeric(string id, string what)
    {
        if (!IsNumeric(id))
        {
            throw new ArgumentException($"MangaTaro {what} id must be numeric, got '{id}'");
        }
    }

    private static bool IsPlaceholder(string? value) => string.IsNullOrEmpty(value) || value is "N/A" or "-" || value == DashText;

    private static string? Decode(string? value) => value is null ? null : WebUtility.HtmlDecode(WebUtility.HtmlDecode(value));

    private static string? PlainText(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var text = Decode(HtmlTag().Replace(html, " "))!;
        return Whitespace().Replace(text, " ").Trim() is { Length: > 0 } clean ? clean : null;
    }

    [GeneratedRegex(@"data-manga-id=""(\d+)""")]
    private static partial Regex MangaIdAttribute();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex HtmlTag();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
