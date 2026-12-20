using System.Runtime.ExceptionServices;

namespace Maki.Sources.Webtoons;

public class WebtoonsSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-webtoons";
    const int MaxListPages = 500;
    static readonly IReadOnlyDictionary<string, string> LocaleLanguages =
        new Dictionary<string, string>(Ord) { ["en"] = "en", ["id"] = "id", ["th"] = "th", ["es"] = "es", ["fr"] = "fr", ["zh-hant"] = "zh-Hant", ["de"] = "de" };
    static readonly string[] SearchLocales = ["en", "id", "th", "es", "fr", "zh-hant", "de"];
    static readonly JsonSerializerOptions ApiJsonOptions = new() { PropertyNameCaseInsensitive = true };

    public override string Name => "webtoons";
    public override string DisplayName => "WEBTOON";
    public override string BaseUrl => "https://www.webtoons.com";
    public override SourceKind Kind => SourceKind.Official;
    public override SourceContent Content => SourceContent.Manhwa | SourceContent.Webtoon;
    public override IReadOnlyList<string> SupportedLanguages => ["en", "id", "th", "es", "fr", "zh-Hant", "de"];
    public override IReadOnlyList<string> CoverHosts => ["pstatic.net"];

    public override string? ResolveSeriesIdFromUrl(Uri url) {
        var segments = url.AbsolutePath.Trim('/').Split('/');
        if (segments.Length < 3 || !LocaleLanguages.ContainsKey(segments[0])) return null;
        var locale = segments[0];
        var tail = PathTail(url, $"/{locale}/");
        var titleNo = UrlText.QueryValue(url.Query, "title_no");
        if (tail is null || titleNo is null) return null;
        var tailSegments = tail.Split('/');
        if (tailSegments.Length < 2 || tailSegments[0].Length == 0 || tailSegments[1].Length == 0) return null;
        return locale == "en"
            ? $"{tailSegments[0]}/{tailSegments[1]}/{titleNo}"
            : $"{locale}/{tailSegments[0]}/{tailSegments[1]}/{titleNo}";
    }

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var perLocale = await Task.WhenAll(SearchLocales.Select(locale => SearchLocaleAsync(locale, title, ct)));
        if (perLocale.All(r => r.Failure is not null)) ExceptionDispatchInfo.Throw(perLocale[0].Failure!);
        return perLocale.SelectMany(r => r.Results).ToList();
    }

    async Task<(IReadOnlyList<SourceSeriesResult> Results, Exception? Failure)> SearchLocaleAsync(string locale, string title, CancellationToken ct) {
        string html;
        try { html = await Client.GetStringAsync($"{locale}/search?keyword={Uri.EscapeDataString(title)}", ct); } catch (Exception ex) when (ex is HttpRequestException or RateLimitException) { return ([], ex); } catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) { return ([], new TimeoutException($"Webtoons {locale} search timed out", ex)); }
        var doc = await SourceHelp.ParseHtmlAsync(html, ct);
        List<SourceSeriesResult> results = [];
        var seen = new HashSet<string>(Ord);
        foreach (var card in doc.QuerySelectorAll("a._card_item[href*='title_no=']")) {
            var href = card.GetAttribute("href")!;
            if (!Uri.TryCreate(href, UriKind.Absolute, out var url)) continue;
            var seriesId = ResolveSeriesIdFromUrl(url);
            var name = card.TextOf(".info_text .title");
            if (seriesId is null || name is null || !seen.Add(seriesId)) continue;
            var canvas = string.Equals(card.GetAttribute("data-webtoon-type"), "CHALLENGE", OrdinalIgnoreCase)
                || url.AbsolutePath.Contains("/canvas/", OrdinalIgnoreCase);
            results.Add(new SourceSeriesResult(
                seriesId, name, href, FullSizeImage(card.QuerySelector(".image_wrap img")?.GetAttribute("src")),
                UserGenerated: canvas, Author: card.TextOf(".info_text .author"), Language: LocaleLanguages[locale]));
        }
        return (results, null);
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var (locale, path, titleNo) = SplitSeriesId(sourceSeriesId);
        var doc = await GetHtmlAsync(ListUrl(locale, path, titleNo), ct);
        var status = doc.QuerySelector(".day_info span.txt_ico_completed") is not null ? "Completed"
            : doc.QuerySelector(".day_info span.txt_ico_up") is not null ? "Ongoing" : null;
        return new SourceSeriesDetail(
            sourceSeriesId, doc.Meta("og:title") ?? doc.TextOf("h1.subj") ?? sourceSeriesId,
            doc.Meta("og:url") ?? $"{BaseUrl}/{ListUrl(locale, path, titleNo)}",
            FullSizeImage(doc.Meta("og:image")), doc.Meta("og:description"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var (locale, path, titleNo) = SplitSeriesId(sourceSeriesId);
        var language = LocaleLanguages[locale];
        return await ListChaptersFromApiAsync(sourceSeriesId, locale, path, titleNo, language, ct)
            ?? await ListChaptersFromHtmlAsync(sourceSeriesId, locale, path, titleNo, language, ct);
    }

    async Task<List<SourceChapter>?> ListChaptersFromApiAsync(string sourceSeriesId, string locale, string path, string titleNo, string language, CancellationToken ct) {
        var type = path.Split('/')[0] == "canvas" ? "canvas" : "webtoon";
        var url = $"https://m.webtoons.com/api/v1/{type}/{titleNo}/episodes?pageSize=99999"
            + (type == "canvas" ? $"&readingLanguageCode={locale}" : "");
        EpisodeListResponse? response = null;
        for (var attempt = 0; attempt < 2 && response is null; attempt++)
            try { response = JsonSerializer.Deserialize<EpisodeListResponse>(await Client.GetStringAsync(url, ct), ApiJsonOptions); } catch (HttpRequestException) { } catch (JsonException) { break; }
        if (response is not { Success: true, Result.EpisodeList: { } episodes }) return null;
        return Normalize(episodes.Select(ep => {
            var viewerUrl = ep.ViewerLink is null ? null : BaseUrl + ep.ViewerLink;
            return MakeChapter(
                sourceSeriesId, $"{ep.EpisodeNo}|{EpisodeSlug(viewerUrl)}", ep.EpisodeNo.ToString(Inv),
                ep.EpisodeNo, title: Empty(ep.EpisodeTitle) ? null : WebUtility.HtmlDecode(ep.EpisodeTitle),
                lang: language, releaseDate: DateTimeOffset.FromUnixTimeMilliseconds(ep.ExposureDateMillis).UtcDateTime, url: viewerUrl);
        }));
    }

    async Task<List<SourceChapter>> ListChaptersFromHtmlAsync(string sourceSeriesId, string locale, string path, string titleNo, string language, CancellationToken ct) {
        List<SourceChapter> chapters = [];
        HashSet<int> seen = [];
        var us = CultureInfo.GetCultureInfo("en-US");
        for (var page = 1; page <= MaxListPages; page++) {
            var doc = await GetHtmlAsync($"{ListUrl(locale, path, titleNo)}&page={page}", ct);
            var added = 0;
            foreach (var item in doc.QuerySelectorAll("li._episodeItem")) {
                if (!int.TryParse(item.GetAttribute("data-episode-no"), Integer, Inv, out var epNo)
                    || !seen.Add(epNo)) continue;
                added++;
                var link = item.QuerySelector("a.detail_list_link")?.GetAttribute("href");
                chapters.Add(MakeChapter(
                    sourceSeriesId, $"{epNo}|{EpisodeSlug(link)}", epNo.ToString(Inv), epNo,
                    title: item.TextOf(".subj"), lang: language, releaseDate: SourceHelp.ParseUtc(item.TextOf(".date"), culture: us), url: link));
            }
            if (added == 0) break;
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        var (locale, path, titleNo) = SplitSeriesId(chapter.SourceSeriesId);
        var (episodeNo, slug) = SplitChapterId(chapter.SourceChapterId);
        var doc = await GetHtmlAsync($"{locale}/{path}/{slug}/viewer?title_no={titleNo}&episode_no={episodeNo}", ct);
        var urls = doc.QuerySelectorAll("#_imageList img[data-url]")
            .Select(img => FullSizeImage(img.GetAttribute("data-url"))).OfType<string>();
        return PagesOrThrow(urls, episodeNo, locked: true);
    }

    static string ListUrl(string locale, string path, string titleNo) => $"{locale}/{path}/list?title_no={titleNo}";

    static (string Locale, string Path, string TitleNo) SplitSeriesId(string id) {
        var parts = id.Split('/');
        if (parts.Length >= 4 && parts[0] != "en" && LocaleLanguages.ContainsKey(parts[0])) {
            var (path, titleNo) = SplitPathAndTitleNo(string.Join('/', parts[1..]));
            return (parts[0], path, titleNo);
        }
        var (enPath, enTitleNo) = SplitPathAndTitleNo(id);
        return ("en", enPath, enTitleNo);
    }

    static (string Path, string TitleNo) SplitPathAndTitleNo(string id) =>
        id.LastIndexOf('/') is var cut && cut < 0 ? ("webtoon/series", id) : (id[..cut], id[(cut + 1)..]);

    static (string EpisodeNo, string Slug) SplitChapterId(string id) =>
        id.IndexOf('|') is var cut && cut < 0 ? (id, "episode") : (id[..cut], id[(cut + 1)..] is { Length: > 0 } s ? s : "episode");

    static string EpisodeSlug(string? viewerUrl) {
        if (viewerUrl is null || !Uri.TryCreate(viewerUrl, UriKind.Absolute, out var url)) return "";
        var segments = url.AbsolutePath.Trim('/').Split('/');
        var viewer = Array.LastIndexOf(segments, "viewer");
        return viewer > 0 ? segments[viewer - 1] : "";
    }

    static string? FullSizeImage(string? url) =>
        Empty(url) ? null : url.IndexOf('?') is var q && q < 0 ? url : url[..q];

    record EpisodeListResponse(EpisodeListResult? Result, bool Success);
    record EpisodeListResult(List<ApiEpisode>? EpisodeList);
    record ApiEpisode(int EpisodeNo, string? EpisodeTitle, string? ViewerLink, long ExposureDateMillis);
}
