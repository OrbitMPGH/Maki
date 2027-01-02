using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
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
public partial class TapasSource(IHttpClientFactory httpClientFactory) : INoticeSource
{
    public const string HttpClientName = "source-tapas";

    /// <summary>The episodes endpoint answers an HTML error page for any page size above its default.</summary>
    private const int EpisodePageSize = 20;
    private const int MaxEpisodePages = 200;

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
            var doc = await Client.GetDocumentAsync($"series/{Uri.EscapeDataString(tail)}/info", ct);
            return SeriesIdFromMeta(doc);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var doc = await Client.GetDocumentAsync($"search?q={Uri.EscapeDataString(title.Trim())}&t=COMICS", ct);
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
                item.AttrOf(".item-thumb-wrap img", "src"),
                item.TextOf(".desc"),
                UserGenerated: string.Equals(
                    link.GetAttribute("data-series-type"), "COMMUNITY", StringComparison.OrdinalIgnoreCase),
                Author: authors.Length > 0 ? authors : null));
        }

        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        RequireNumeric(sourceSeriesId, "series");
        var doc = await Client.GetDocumentAsync($"series/{sourceSeriesId}/info", ct);
        var title = doc.TextOf(".info__right .title");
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
            doc.AttrOf(".thumb.js-thumbnail img", "src"),
            doc.TextOf(".description__body"),
            status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) =>
        (await ListWithNoticesAsync(sourceSeriesId, languageFilter, ct)).Chapters;

    public async Task<ChapterListing> ListWithNoticesAsync(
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
                !data.TryGetArray("episodes", out var rows))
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

        // An episode with a price is never a notice, and a series with one is licensed.
        var licensed = episodes.Any(e => e.Paid);
        var listed = episodes.Zip(Chapters(sourceSeriesId, episodes))
            .ToLookup(r => r.Second.Number is null && !r.First.Paid && IsNotice(r.First.Title, licensed), r => r.Second);
        return new ChapterListing(SourceChapterList.Normalize(listed[false]), Complete: true, Notices: [.. listed[true]]);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        RequireNumeric(chapter.SourceChapterId, "episode");
        var path = $"episode/{chapter.SourceChapterId}";
        var doc = await Client.GetDocumentAsync(path, ct);

        // The paywall is checked first: a locked episode may still show preview panels.
        if (doc.QuerySelector(".viewer__filter, .viewer--filtered") is not null)
        {
            throw new ChapterLockedException($"Tapas episode {chapter.SourceChapterId} is paid or waiting to unlock");
        }

        var article = doc.QuerySelector("article.viewer__body")
                      ?? throw new InvalidOperationException($"Tapas {path} has no episode viewer");
        return new ChapterPages(article.QuerySelectorAll("img.content__img").Select(ImageUrl).ToPageRequests(BaseUrl));
    }

    private sealed record Episode(string Id, string? Title, int Scene, DateTime? Published, bool Locked, bool Paid);

    private static Episode? EpisodeOf(JsonElement row)
    {
        var id = JsonRead.Property(row, "id");
        if (id is null || !IsNumeric(id) || id == "0" || row.IsTrue("scheduled") || row.IsTrue("book"))
        {
            return null;
        }

        var title = (JsonRead.Property(row, "title") ?? JsonRead.Property(row, "escape_title"))?.Trim();
        var scene = row.TryGetProperty("scene", out var s) ? JsonRead.Int(s) ?? 0 : 0;
        var published = UtcDate.Parse(JsonRead.Property(row, "publish_date"));
        var open = row.IsTrue("free") || row.IsTrue("unlocked") || row.IsTrue("free_access");
        return new Episode(id, string.IsNullOrEmpty(title) ? null : WebUtility.HtmlDecode(title), scene, published, !open,
            Paid: !open || row.IsTrue("must_pay"));
    }

    /// <summary>
    /// Chapter numbers come from the titles ("Episode 12") when the oldest episode that is not an
    /// extra ("Prologue", "Notice") carries one, since the site's <c>scene</c> sequence counts prologues
    /// and extras and so runs ahead of the real numbers (Solo Leveling's "Episode 1" is scene 2).
    /// A series whose deciding episode reads "1. Title" takes its numbers from <see cref="DottedNumbers"/>.
    /// Otherwise they come from <c>scene</c>, counted from that episode. Only that one episode decides
    /// and nothing later changes an earlier episode's number, so a growing series is never renumbered
    /// under the episodes already linked. Extras ahead of it stay unnumbered under either scheme, except that
    /// the first prologue is chapter 0, so it is read first (unless another episode has that number). A
    /// title that repeats an earlier number, a season restarting without saying so included, is left
    /// unnumbered under its title.
    /// </summary>
    private List<SourceChapter> Chapters(string sourceSeriesId, List<Episode> episodes)
    {
        var episodeTitles = episodes.Select(e => e.Title ?? string.Empty).ToList();
        var lead = episodes.FindIndex(e => !IsExtra(e.Title));
        var fromTitles = DottedNumbers(episodeTitles) is { } dotted
            ? dotted.Select(number => (Number: number, Season: (int?)null)).ToList()
            : EpisodeTitles.Numbers(episodeTitles);
        var useTitles = lead < 0 || fromTitles[lead].Number is not null;
        var leadScene = lead < 0 ? 0 : episodes[lead].Scene;

        var rows = episodes.Select((e, i) => useTitles
                ? (fromTitles[i].Number, Volume: fromTitles[i].Season, Title: e.Title ?? string.Empty)
                : (Number: i >= lead && leadScene > 0 && e.Scene >= leadScene ? e.Scene - leadScene + 1 : (decimal?)null,
                    Volume: (int?)null, Title: e.Title ?? string.Empty))
            .ToList();
        var titles = EpisodeTitles.DistinctUnnumbered(rows);
        var prologue = episodes.Take(lead < 0 ? episodes.Count : lead).ToList()
            .FindIndex(e => e.Title is { } t && PrologueTitle().IsMatch(t) && !PostTitle().IsMatch(t));
        if (prologue >= 0 && rows[prologue].Number is null && rows.All(r => r.Number != 0))
        {
            rows[prologue] = rows[prologue] with { Number = 0 };
        }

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

    /// <summary>
    /// The numbers of a series titled "1. The End of the Tunnel", oldest episode first, or null when its
    /// first episode that is not an extra is titled any other way. A later title may also open with
    /// "Episode 12", and any of them with a season marker. Anything else ("Side Story Ep. 3", "Season 2 Teaser") is
    /// an extra, since the dotted run counts on past it, and so is an episode that repeats a number. A run that
    /// starts over is a new season and counts on from the last one, as the site's own sequence does. A "0." or
    /// a notice in the middle of a run ("0. Hiatus") starts none, since every episode after it would move.
    /// </summary>
    public static List<decimal?>? DottedNumbers(IReadOnlyList<string> titles)
    {
        var lead = titles.TakeWhile(IsExtra).Count();
        if (lead == titles.Count || DottedNumber(titles[lead]) is not { } first ||
            ChapterNumberParser.Parse(titles[lead]).NumberWithPart is not null)
        {
            return null;
        }

        var numbers = new List<decimal?>(titles.Count);
        var seen = new HashSet<decimal>();
        decimal before = 0, highest = 0, inSeason = 0;
        for (var i = 0; i < titles.Count; i++)
        {
            var marker = SeasonMarker().Match(titles[i]);
            var title = titles[i][marker.Length..];
            var own = DottedNumber(title) ??
                      (EpisodeLabel().IsMatch(title) ? ChapterNumberParser.Parse(title).NumberWithPart : null);
            // "1. Prologue" ahead of "1. The Tunnel" must not take its number.
            if (own is not { } value || (i < lead && value >= first))
            {
                numbers.Add(null);
                continue;
            }

            if (value <= 1 && inSeason >= (marker.Success ? 2 : RestartAfter))
            {
                if (value < 1 || NoticeTitle().IsMatch(title))
                {
                    numbers.Add(null);
                    continue;
                }

                (before, inSeason) = (decimal.Floor(highest), 0);
            }

            inSeason = Math.Max(inSeason, value);
            highest = Math.Max(highest, before + value);
            numbers.Add(seen.Add(before + value) ? before + value : null);
        }

        return numbers;
    }

    /// <summary>
    /// How far a run has to be before another "1." without a season marker starts a new season. Below it, the title
    /// is taken for a repeat.
    /// </summary>
    private const int RestartAfter = 10;

    /// <summary>"S2 ", "[Season 2] " or "S2: " in front of an episode's own title.</summary>
    [GeneratedRegex(@"^\s*[\[(]?\s*(?:season\s*|s)[0-9]{1,2}\s*[\])]?[\s:,\p{Pd}]+", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonMarker();

    private static decimal? DottedNumber(string title) =>
        DottedTitle().Match(title) is { Success: true } match
            ? decimal.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : null;

    [GeneratedRegex(@"^\s*#?([0-9]{1,5}(?:\.[0-9]{1,2})?)\.(?![0-9.])")]
    private static partial Regex DottedTitle();

    [GeneratedRegex(@"^\s*(?:episode|ep|chapter|ch)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EpisodeLabel();

    /// <summary>A prologue, notice or teaser ahead of the first episode, which carries no number.</summary>
    public static bool IsExtra(string? title) =>
        title is not null && ExtraTitle().IsMatch(title) && ChapterNumberParser.Parse(title).NumberWithPart is null;

    [GeneratedRegex(@"\b(?:prologue|teaser|trailer|preview|intro|introduction|announcement|notice|hiatus|q\s*&\s*a)\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExtraTitle();

    /// <summary>Without "Prologue" and "Intro", which a new season may well open with.</summary>
    [GeneratedRegex(@"\b(?:teaser|trailer|preview|announcement|notice|hiatus|q\s*&\s*a)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoticeTitle();

    [GeneratedRegex(@"\bprologue\b", RegexOptions.IgnoreCase)]
    private static partial Regex PrologueTitle();

    /// <summary>
    /// Whether a free episode without a number is a notice and no chapter. A licensed series numbers its
    /// chapters, so there anything with no digit in its title is one too ("Seven seas collaboration"). A
    /// community comic often numbers none, or not its last, so there only the title's words count.
    /// </summary>
    private static bool IsNotice(string? title, bool licensed) =>
        title is not null && !StoryTitle().IsMatch(title) &&
        (PostTitle().IsMatch(title) ||
         (licensed && !title.Any(char.IsDigit) && !SpecialTitle().IsMatch(title)));

    [GeneratedRegex(@"\b(?:prologue|epilogue|side[\s-]*stor(?:y|ies)|extras?|bonus|interlude)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StoryTitle();

    /// <summary>Apart from <see cref="NoticeTitle"/>, which decides chapter numbers and so must not grow.</summary>
    [GeneratedRegex(@"\b(?:teaser|trailer|preview|announcements?|notice|hiatus|contest|q\s*&\s*a)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PostTitle();

    /// <summary>Not in <see cref="StoryTitle"/>: many notices are titled "Special Announcement".</summary>
    [GeneratedRegex(@"\b(?:specials?|finale?|episode|chapter)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SpecialTitle();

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
        var content = doc.AttrOf("meta[content^='tapastic://series/']", "content");
        var id = content?["tapastic://series/".Length..].Split('/')[0];
        return id is not null && IsNumeric(id) ? id : null;
    }

    private string SeriesUrl(string id) => $"{BaseUrl}/series/{id}/info";
}
