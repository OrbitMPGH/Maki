using System.Runtime.ExceptionServices;

namespace Maki.Sources.Webtoons;

public class WebtoonsSource(IHttpClientFactory httpClientFactory) : ISource
{
    public const string HttpClientName = "source-webtoons";
    private const int MaxListPages = 500;

    private static readonly IReadOnlyDictionary<string, string> LocaleLanguages =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["en"] = "en", ["id"] = "id", ["th"] = "th", ["es"] = "es",
            ["fr"] = "fr", ["zh-hant"] = "zh-Hant", ["de"] = "de",
        };

    // English first so equal-score auto-matching picks the English edition.
    private static readonly string[] SearchLocales = ["en", "id", "th", "es", "fr", "zh-hant", "de"];
    private static readonly JsonSerializerOptions ApiJsonOptions = new() { PropertyNameCaseInsensitive = true };

    public string Name => "webtoons";
    public string DisplayName => "WEBTOON";
    public string BaseUrl => "https://www.webtoons.com";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceKind Kind => SourceKind.Official;
    public SourceContent Content => SourceContent.Manhwa | SourceContent.Webtoon;
    public IReadOnlyList<string> SupportedLanguages => ["en", "id", "th", "es", "fr", "zh-Hant", "de"];
    public IReadOnlyList<string> CoverHosts => ["pstatic.net"];

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public string? ResolveSeriesIdFromUrl(Uri url)
    {
        var segments = url.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 3 || !LocaleLanguages.ContainsKey(segments[0])) return null;

        var locale = segments[0];
        var tail = SourceUrl.PathTail(url, BaseUrl, $"/{locale}/");
        var titleNo = UrlText.QueryValue(url.Query, "title_no");
        if (tail is null || titleNo is null) return null;

        var tailSegments = tail.Split('/');
        if (tailSegments.Length < 2 || tailSegments[0].Length == 0 || tailSegments[1].Length == 0) return null;

        // English omits the locale prefix for back-compat with stored ids.
        return locale == "en"
            ? $"{tailSegments[0]}/{tailSegments[1]}/{titleNo}"
            : $"{locale}/{tailSegments[0]}/{tailSegments[1]}/{titleNo}";
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        var perLocale = await Task.WhenAll(SearchLocales.Select(locale => SearchLocaleAsync(locale, title, ct)));
        if (perLocale.All(r => r.Failure is not null)) ExceptionDispatchInfo.Throw(perLocale[0].Failure!);
        return perLocale.SelectMany(r => r.Results).ToList();
    }

    private async Task<(IReadOnlyList<SourceSeriesResult> Results, Exception? Failure)> SearchLocaleAsync(
        string locale, string title, CancellationToken ct)
    {
        string html;
        try { html = await Client.GetStringAsync($"{locale}/search?keyword={Uri.EscapeDataString(title)}", ct); }
        catch (Exception ex) when (ex is HttpRequestException or RateLimitException) { return ([], ex); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return ([], new TimeoutException($"Webtoons {locale} search timed out", ex));
        }

        var doc = await SourceHelp.ParseHtmlAsync(html, ct);
        var results = new List<SourceSeriesResult>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var card in doc.QuerySelectorAll("a._card_item[href*='title_no=']"))
        {
            var href = card.GetAttribute("href")!;
            if (!Uri.TryCreate(href, UriKind.Absolute, out var url)) continue;

            var seriesId = ResolveSeriesIdFromUrl(url);
            var name = SourceHelp.Text(card.QuerySelector(".info_text .title"));
            if (seriesId is null || name is null || !seen.Add(seriesId)) continue;

            var cover = FullSizeImage(card.QuerySelector(".image_wrap img")?.GetAttribute("src"));
            var canvas = string.Equals(card.GetAttribute("data-webtoon-type"), "CHALLENGE", StringComparison.OrdinalIgnoreCase)
                || url.AbsolutePath.Contains("/canvas/", StringComparison.OrdinalIgnoreCase);
            results.Add(new SourceSeriesResult(
                seriesId, name, href, cover,
                UserGenerated: canvas,
                Author: SourceHelp.Text(card.QuerySelector(".info_text .author")),
                Language: LocaleLanguages[locale]));
        }

        return (results, null);
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        var (locale, path, titleNo) = SplitSeriesId(sourceSeriesId);
        var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync(ListUrl(locale, path, titleNo), ct), ct);
        var title = SourceHelp.Meta(doc, "og:title") ?? SourceHelp.Text(doc.QuerySelector("h1.subj")) ?? sourceSeriesId;
        var status = doc.QuerySelector(".day_info span.txt_ico_completed") is not null ? "Completed"
            : doc.QuerySelector(".day_info span.txt_ico_up") is not null ? "Ongoing"
            : null;

        return new SourceSeriesDetail(
            sourceSeriesId,
            title,
            SourceHelp.Meta(doc, "og:url") ?? $"{BaseUrl}/{ListUrl(locale, path, titleNo)}",
            FullSizeImage(SourceHelp.Meta(doc, "og:image")),
            SourceHelp.Meta(doc, "og:description"),
            status);
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var (locale, path, titleNo) = SplitSeriesId(sourceSeriesId);
        var language = LocaleLanguages[locale];
        return await ListChaptersFromApiAsync(sourceSeriesId, locale, path, titleNo, language, ct)
            ?? await ListChaptersFromHtmlAsync(sourceSeriesId, locale, path, titleNo, language, ct);
    }

    private async Task<List<SourceChapter>?> ListChaptersFromApiAsync(
        string sourceSeriesId, string locale, string path, string titleNo, string language, CancellationToken ct)
    {
        var type = path.Split('/')[0] == "canvas" ? "canvas" : "webtoon";
        var url = $"https://m.webtoons.com/api/v1/{type}/{titleNo}/episodes?pageSize=99999"
            + (type == "canvas" ? $"&readingLanguageCode={locale}" : string.Empty);

        // Retry intermittent SSL errors once; let RateLimitException propagate instead of hammering HTML fallback.
        EpisodeListResponse? response = null;
        for (var attempt = 0; attempt < 2 && response is null; attempt++)
        {
            try { response = JsonSerializer.Deserialize<EpisodeListResponse>(await Client.GetStringAsync(url, ct), ApiJsonOptions); }
            catch (HttpRequestException) { }
            catch (JsonException) { break; }
        }

        if (response is not { Success: true, Result.EpisodeList: { } episodes }) return null;

        return SourceChapterList.Normalize(episodes.Select(ep =>
        {
            var absoluteViewerUrl = ep.ViewerLink is null ? null : BaseUrl + ep.ViewerLink;
            return new SourceChapter(
                Name, sourceSeriesId,
                $"{ep.EpisodeNo}|{EpisodeSlug(absoluteViewerUrl)}",
                ep.EpisodeNo.ToString(CultureInfo.InvariantCulture),
                ep.EpisodeNo, Volume: null,
                Title: string.IsNullOrEmpty(ep.EpisodeTitle) ? null : WebUtility.HtmlDecode(ep.EpisodeTitle),
                Language: language,
                DateTimeOffset.FromUnixTimeMilliseconds(ep.ExposureDateMillis).UtcDateTime,
                Url: absoluteViewerUrl);
        }));
    }

    private async Task<List<SourceChapter>> ListChaptersFromHtmlAsync(
        string sourceSeriesId, string locale, string path, string titleNo, string language, CancellationToken ct)
    {
        var chapters = new List<SourceChapter>();
        var seen = new HashSet<int>();

        for (var page = 1; page <= MaxListPages; page++)
        {
            var doc = await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync($"{ListUrl(locale, path, titleNo)}&page={page}", ct), ct);
            var added = 0;
            foreach (var item in doc.QuerySelectorAll("li._episodeItem"))
            {
                if (!int.TryParse(item.GetAttribute("data-episode-no"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var episodeNo)
                    || !seen.Add(episodeNo))
                    continue;

                added++;
                var link = item.QuerySelector("a.detail_list_link")?.GetAttribute("href");
                chapters.Add(new SourceChapter(
                    Name, sourceSeriesId,
                    $"{episodeNo}|{EpisodeSlug(link)}",
                    episodeNo.ToString(CultureInfo.InvariantCulture),
                    episodeNo, Volume: null,
                    Title: SourceHelp.Text(item.QuerySelector(".subj")),
                    Language: language,
                    ParseDate(SourceHelp.Text(item.QuerySelector(".date"))),
                    Url: link));
            }
            if (added == 0) break;
        }

        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        var (locale, path, titleNo) = SplitSeriesId(chapter.SourceSeriesId);
        var (episodeNo, slug) = SplitChapterId(chapter.SourceChapterId);
        var doc = await SourceHelp.ParseHtmlAsync(
            await Client.GetStringAsync($"{locale}/{path}/{slug}/viewer?title_no={titleNo}&episode_no={episodeNo}", ct), ct);

        var urls = doc.QuerySelectorAll("#_imageList img[data-url]")
            .Select(img => FullSizeImage(img.GetAttribute("data-url")))
            .Where(u => !string.IsNullOrEmpty(u))
            .Select(u => u!)
            .ToList();

        if (urls.Count == 0) throw new ChapterLockedException($"No pages found for episode {episodeNo}");
        return SourceHelp.RefererPages(urls, BaseUrl);
    }

    private static string ListUrl(string locale, string path, string titleNo) => $"{locale}/{path}/list?title_no={titleNo}";

    private static (string Locale, string Path, string TitleNo) SplitSeriesId(string sourceSeriesId)
    {
        var segments = sourceSeriesId.Split('/');
        if (segments.Length >= 4 && segments[0] != "en" && LocaleLanguages.ContainsKey(segments[0]))
        {
            var (path, titleNo) = SplitPathAndTitleNo(string.Join('/', segments[1..]));
            return (segments[0], path, titleNo);
        }
        var (enPath, enTitleNo) = SplitPathAndTitleNo(sourceSeriesId);
        return ("en", enPath, enTitleNo);
    }

    private static (string Path, string TitleNo) SplitPathAndTitleNo(string id)
    {
        var cut = id.LastIndexOf('/');
        return cut < 0 ? ("webtoon/series", id) : (id[..cut], id[(cut + 1)..]);
    }

    private static (string EpisodeNo, string Slug) SplitChapterId(string sourceChapterId)
    {
        var cut = sourceChapterId.IndexOf('|');
        if (cut < 0) return (sourceChapterId, "episode");
        var slug = sourceChapterId[(cut + 1)..];
        return (sourceChapterId[..cut], slug.Length == 0 ? "episode" : slug);
    }

    private static string EpisodeSlug(string? viewerUrl)
    {
        if (viewerUrl is null || !Uri.TryCreate(viewerUrl, UriKind.Absolute, out var url)) return string.Empty;
        var segments = url.AbsolutePath.Trim('/').Split('/');
        var viewer = Array.LastIndexOf(segments, "viewer");
        return viewer > 0 ? segments[viewer - 1] : string.Empty;
    }

    // Strips "?type=q90" downscale query param.
    private static string? FullSizeImage(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var query = url.IndexOf('?');
        return query < 0 ? url : url[..query];
    }

    private static DateTime? ParseDate(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        DateTime.TryParse(text.Trim(), CultureInfo.GetCultureInfo("en-US"),
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date : null;

    private sealed record EpisodeListResponse(EpisodeListResult? Result, bool Success);
    private sealed record EpisodeListResult(List<ApiEpisode>? EpisodeList);
    private sealed record ApiEpisode(int EpisodeNo, string? EpisodeTitle, string? ViewerLink, long ExposureDateMillis);
}
