using System.Globalization;
using System.Net;
using System.Text.Json;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;

namespace Maki.Sources.Tapas;

/// <summary>
/// Tapas (tapas.io), official English webcomics. The series id is the numeric series id; the chapter
/// id is the episode id. The episodes JSON says per episode whether it is free or unlocked, so a paid
/// or wait-until-free episode is listed as locked. Page URLs carry a signed token that expires in
/// about an hour and are read from the episode page at download time. Follows the Keiyoushi Tapastic
/// extension and zzyil/AIO-Webtoon-Downloader (both GPLv3).
/// </summary>
public class TapasSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-tapas";

    /// <summary>The episodes endpoint answers an HTML error page for any page size above its default.</summary>
    private const int EpisodePageSize = 20;
    private const int MaxEpisodePages = 200;

    /// <summary>Share of episodes whose title must carry a number before titles are trusted over the sequence.</summary>
    private const double NumberedTitleShare = 0.8;

    private static readonly HtmlParser Parser = new();

    public string Name => "tapas";
    public string DisplayName => "Tapas";
    public string BaseUrl => "https://tapas.io";
    public SourceCapabilities Capabilities => SourceCapabilities.ListsLockedChapters;
    public SourceKind Kind => SourceKind.Official;
    public SourceContent Content => SourceContent.Webtoon;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public async ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default)
    {
        var tail = SourceUrl.PathTail(url, BaseUrl, "/series/", firstSegmentOnly: true);
        if (tail is null)
        {
            return null;
        }

        if (tail.All(char.IsAsciiDigit))
        {
            return tail;
        }

        var doc = await Parser.ParseDocumentAsync(await Client.GetStringAsync($"series/{Uri.EscapeDataString(tail)}/info", ct), ct);
        return SeriesIdFromMeta(doc);
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var html = await Client.GetStringAsync($"search?q={Uri.EscapeDataString(title.Trim())}&t=COMICS", ct);
        var doc = await Parser.ParseDocumentAsync(html, ct);
        var results = new List<SourceSeriesResult>();
        foreach (var item in doc.QuerySelectorAll("li.search-item-wrap"))
        {
            var link = item.QuerySelector(".title-section .title a[data-series-id]");
            var id = link?.GetAttribute("data-series-id");
            if (link is null || string.IsNullOrEmpty(id) || results.Any(r => r.SourceSeriesId == id))
            {
                continue;
            }

            var authors = string.Join(", ", item.QuerySelectorAll(".sub-title a").Select(a => a.TextContent.Trim()).Where(a => a.Length > 0));
            results.Add(new SourceSeriesResult(
                id,
                link.TextContent.Trim(),
                SeriesUrl(id),
                item.QuerySelector(".item-thumb-wrap img")?.GetAttribute("src"),
                item.QuerySelector(".desc")?.TextContent.Trim(),
                Author: authors.Length > 0 ? authors : null));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var doc = await Parser.ParseDocumentAsync(await Client.GetStringAsync($"series/{sourceSeriesId}/info", ct), ct);
        var title = doc.QuerySelector(".info__right .title")?.TextContent.Trim();
        if (string.IsNullOrEmpty(title))
        {
            throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/info has no title");
        }

        var schedule = doc.QuerySelectorAll(".schedule-label").Select(s => s.TextContent.Trim()).ToList();
        var status = schedule.Any(s => s.Contains("completed", StringComparison.OrdinalIgnoreCase)) ? "Completed"
            : schedule.Any(s => s.Contains("updates", StringComparison.OrdinalIgnoreCase)) ? "Ongoing"
            : null;
        return new SourceSeriesDetail(
            sourceSeriesId,
            title,
            SeriesUrl(sourceSeriesId),
            doc.QuerySelector(".thumb.js-thumbnail img")?.GetAttribute("src"),
            doc.QuerySelector(".description__body")?.TextContent.Trim(),
            status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var episodes = new List<Episode>();
        for (var page = 1; page <= MaxEpisodePages; page++)
        {
            var root = await JsonRead.GetAsync(
                Client, $"series/{sourceSeriesId}/episodes?page={page}&sort=OLDEST&max_limit={EpisodePageSize}", ct);
            if (!root.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("episodes", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/episodes has no episode array");
            }

            foreach (var row in rows.EnumerateArray())
            {
                if (EpisodeOf(row) is { } episode)
                {
                    episodes.Add(episode);
                }
            }

            if (!(data.TryGetProperty("pagination", out var pagination) &&
                  pagination.TryGetProperty("has_next", out var next) && next.ValueKind == JsonValueKind.True))
            {
                break;
            }
        }

        var numbers = Numbers(episodes);
        var chapters = episodes.Select((e, i) => new SourceChapter(
            Name,
            sourceSeriesId,
            e.Id,
            e.Title,
            numbers[i],
            null,
            e.Title,
            "en",
            e.Published,
            $"{BaseUrl}/episode/{e.Id}",
            Locked: e.Locked));
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var path = $"episode/{chapter.SourceChapterId}";
        var doc = await Parser.ParseDocumentAsync(await Client.GetStringAsync(path, ct), ct);
        var article = doc.QuerySelector("article.viewer__body");
        if (article is null)
        {
            if (doc.QuerySelector(".viewer__filter, .viewer--filtered") is not null)
            {
                throw new ChapterLockedException($"Tapas episode {chapter.SourceChapterId} is paid or waiting to unlock");
            }

            throw new InvalidOperationException($"Tapas {path} has no episode viewer");
        }

        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/" };
        var pages = article.QuerySelectorAll("img.content__img")
            .Select(ImageUrl)
            .Where(u => u is not null)
            .Select(u => new PageRequest(u!, headers))
            .ToList();
        return new ChapterPages(pages);
    }

    private sealed record Episode(string Id, string Title, int Scene, DateTime? Published, bool Locked);

    private static Episode? EpisodeOf(JsonElement row)
    {
        var id = JsonRead.Property(row, "id");
        if (string.IsNullOrEmpty(id) || id == "0" || Flag(row, "scheduled") || Flag(row, "book"))
        {
            return null;
        }

        var title = (JsonRead.Property(row, "title") ?? JsonRead.Property(row, "escape_title"))?.Trim();
        var scene = row.TryGetProperty("scene", out var s) ? JsonRead.Int(s) ?? 0 : 0;
        DateTime? published = DateTime.TryParse(JsonRead.Property(row, "publish_date"), CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;
        var open = Flag(row, "free") || Flag(row, "unlocked") || Flag(row, "free_access");
        return new Episode(id, string.IsNullOrEmpty(title) ? $"Episode {scene}" : WebUtility.HtmlDecode(title), scene, published, !open);
    }

    /// <summary>
    /// Chapter numbers come from the titles ("Episode 12") when nearly every title has one, since the
    /// site's <c>scene</c> sequence counts prologues and extras and so runs ahead of the real numbers.
    /// A title that repeats an earlier number ("Special Episode 20" after "Episode 20") is left
    /// unnumbered. A series whose titles mostly carry no number falls back to <c>scene</c>.
    /// </summary>
    private static List<decimal?> Numbers(List<Episode> episodes)
    {
        var parsed = episodes.Select(e => ChapterNumberParser.Parse(e.Title).Number).ToList();
        if (episodes.Count > 0 && parsed.Count(n => n is not null) >= episodes.Count * NumberedTitleShare)
        {
            var seen = new HashSet<decimal>();
            return parsed.Select(n => n is { } value && seen.Add(value) ? n : null).ToList();
        }

        return episodes.Select(e => e.Scene > 0 ? (decimal?)e.Scene : null).ToList();
    }

    private static bool Flag(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? ImageUrl(IElement img)
    {
        var url = img.GetAttribute("data-src");
        if (string.IsNullOrWhiteSpace(url))
        {
            url = img.GetAttribute("src");
        }

        return string.IsNullOrWhiteSpace(url) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? null
            : url.Trim();
    }

    private static string? SeriesIdFromMeta(IDocument doc)
    {
        var content = doc.QuerySelector("meta[content^='tapastic://series/']")?.GetAttribute("content");
        var id = content?["tapastic://series/".Length..].Split('/')[0];
        return !string.IsNullOrEmpty(id) && id.All(char.IsAsciiDigit) ? id : null;
    }

    private string SeriesUrl(string id) => $"{BaseUrl}/series/{id}/info";
}
