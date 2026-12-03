using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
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
public partial class TapasSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-tapas";

    /// <summary>The episodes endpoint answers an HTML error page for any page size above its default.</summary>
    private const int EpisodePageSize = 20;
    private const int MaxEpisodePages = 200;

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
        if (tail is null || !url.AbsolutePath.StartsWith("/series/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (IsNumeric(tail))
        {
            return tail;
        }

        try
        {
            var doc = await Parser.ParseDocumentAsync(await Client.GetStringAsync($"series/{Uri.EscapeDataString(tail)}/info", ct), ct);
            return SeriesIdFromMeta(doc);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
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
            if (link is null || id is null || !IsNumeric(id) || results.Any(r => r.SourceSeriesId == id))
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
        RequireNumeric(sourceSeriesId, "series");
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
        RequireNumeric(sourceSeriesId, "series");
        var episodes = new List<Episode>();
        for (var page = 1; ; page++)
        {
            if (page > MaxEpisodePages)
            {
                // A listing is taken as complete, so stopping early would drop every later episode's link.
                throw new InvalidOperationException(
                    $"Tapas series/{sourceSeriesId}/episodes still had more pages after {MaxEpisodePages}");
            }

            var root = await JsonRead.GetAsync(
                Client, $"series/{sourceSeriesId}/episodes?page={page}&sort=OLDEST&max_limit={EpisodePageSize}", ct);
            if (!root.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("episodes", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/episodes has no episode array");
            }

            if (!data.TryGetProperty("pagination", out var pagination) ||
                !pagination.TryGetProperty("has_next", out var next) ||
                next.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new InvalidOperationException($"Tapas series/{sourceSeriesId}/episodes page {page} has no pagination");
            }

            foreach (var row in rows.EnumerateArray())
            {
                if (EpisodeOf(row) is { } episode)
                {
                    episodes.Add(episode);
                }
            }

            if (next.ValueKind == JsonValueKind.False)
            {
                break;
            }
        }

        return SourceChapterList.Normalize(Chapters(sourceSeriesId, episodes));
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        RequireNumeric(chapter.SourceChapterId, "episode");
        var path = $"episode/{chapter.SourceChapterId}";
        var doc = await Parser.ParseDocumentAsync(await Client.GetStringAsync(path, ct), ct);

        // The paywall is checked first: a locked episode may still show preview panels.
        if (doc.QuerySelector(".viewer__filter, .viewer--filtered") is not null)
        {
            throw new ChapterLockedException($"Tapas episode {chapter.SourceChapterId} is paid or waiting to unlock");
        }

        var article = doc.QuerySelector("article.viewer__body")
                      ?? throw new InvalidOperationException($"Tapas {path} has no episode viewer");
        var headers = new Dictionary<string, string> { ["Referer"] = $"{BaseUrl}/" };
        var pages = article.QuerySelectorAll("img.content__img")
            .Select(ImageUrl)
            .Where(u => u is not null)
            .Select(u => new PageRequest(u!, headers))
            .ToList();
        return new ChapterPages(pages);
    }

    private sealed record Episode(string Id, string? Title, int Scene, DateTime? Published, bool Locked);

    private static Episode? EpisodeOf(JsonElement row)
    {
        var id = JsonRead.Property(row, "id");
        if (id is null || !IsNumeric(id) || id == "0" || Flag(row, "scheduled") || Flag(row, "book"))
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
        return new Episode(id, string.IsNullOrEmpty(title) ? null : WebUtility.HtmlDecode(title), scene, published, !open);
    }

    /// <summary>
    /// Chapter numbers come from the titles ("Episode 12") when the oldest episode that is not an
    /// extra ("Prologue", "Notice") carries one, since the site's <c>scene</c> sequence counts prologues
    /// and extras and so runs ahead of the real numbers (Solo Leveling's "Episode 1" is scene 2).
    /// Otherwise they come from <c>scene</c>, counted from that episode. Only that one episode decides
    /// and nothing later changes an earlier episode's number, so a growing series is never renumbered
    /// under the episodes already linked. Extras ahead of it stay unnumbered under either scheme. A
    /// title that repeats an earlier number, a season restarting without saying so included, is left
    /// unnumbered under its title.
    /// </summary>
    private List<SourceChapter> Chapters(string sourceSeriesId, List<Episode> episodes)
    {
        var fromTitles = EpisodeTitles.Numbers(episodes.Select(e => e.Title ?? string.Empty).ToList());
        var lead = episodes.FindIndex(e => !IsExtra(e.Title));
        var useTitles = lead < 0 || fromTitles[lead].Number is not null;
        var leadScene = lead < 0 ? 0 : episodes[lead].Scene;

        var rows = episodes.Select((e, i) => useTitles
                ? (fromTitles[i].Number, Volume: fromTitles[i].Season, Title: e.Title ?? string.Empty)
                : (Number: i >= lead && leadScene > 0 && e.Scene >= leadScene ? e.Scene - leadScene + 1 : (decimal?)null,
                    Volume: (int?)null, Title: e.Title ?? string.Empty))
            .ToList();
        var titles = EpisodeTitles.DistinctUnnumbered(rows);

        return episodes.Select((e, i) => new SourceChapter(
            Name,
            sourceSeriesId,
            e.Id,
            e.Title ?? e.Scene.ToString(CultureInfo.InvariantCulture),
            rows[i].Number,
            rows[i].Volume,
            e.Title is null ? null : titles[i],
            "en",
            e.Published,
            $"{BaseUrl}/episode/{e.Id}",
            Locked: e.Locked)).ToList();
    }

    /// <summary>A prologue, notice or teaser ahead of the first episode, which carries no number.</summary>
    private static bool IsExtra(string? title) =>
        title is not null && ExtraTitle().IsMatch(title) && ChapterNumberParser.Parse(title).NumberWithPart is null;

    [GeneratedRegex(@"\b(?:prologue|teaser|trailer|preview|intro|introduction|announcement|notice|hiatus|q\s*&\s*a)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExtraTitle();

    private static bool Flag(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static bool IsNumeric(string value) => value.Length is > 0 and <= 18 && value.All(char.IsAsciiDigit);

    private static void RequireNumeric(string id, string what)
    {
        if (!IsNumeric(id))
        {
            throw new ArgumentException($"Tapas {what} id must be numeric, got '{id}'");
        }
    }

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
        return id is not null && IsNumeric(id) ? id : null;
    }

    private string SeriesUrl(string id) => $"{BaseUrl}/series/{id}/info";
}
