namespace Maki.Sources.NaverWebtoon;

public class NaverWebtoonSource(IHttpClientFactory httpClientFactory) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-naverwebtoon";
    const int MaxListPages = 500;
    static readonly TimeSpan KstOffset = Hours(9);

    public override string Name => "naverwebtoon";
    public override string DisplayName => "Naver Webtoon";
    public override string BaseUrl => "https://comic.naver.com";
    public override SourceKind Kind => SourceKind.Official;
    public override SourceContent Content => SourceContent.Manhwa | SourceContent.Webtoon;
    public override IReadOnlyList<string> SupportedLanguages => ["ko"];
    public override IReadOnlyList<string> CoverHosts => ["pstatic.net"];

    public override string? ResolveSeriesIdFromUrl(Uri url) {
        if ((!EqI(url.Host, "comic.naver.com") && !EqI(url.Host, "m.comic.naver.com"))
            || !EqI(url.AbsolutePath, "/webtoon/list")) return null;
        var titleId = UrlText.QueryValue(url.Query, "titleId");
        return !Empty(titleId) && titleId.All(char.IsAsciiDigit) ? titleId : null;
    }

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        var root = await GetJsonAsync($"api/search/webtoon?keyword={Uri.EscapeDataString(title)}&page=1", ct);
        List<SourceSeriesResult> results = [];
        foreach (var item in root.Items("searchList")) {
            if (item.Bool("adult") == true || item.Property("titleId") is not { } id) continue;
            results.Add(new SourceSeriesResult(id, item.NonEmpty("titleName") ?? id, $"{BaseUrl}/webtoon/list?titleId={id}",
                item.Str("thumbnailUrl"), item.Str("synopsis")));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var root = await GetJsonAsync($"api/article/list/info?titleId={sourceSeriesId}", ct);
        var status = root.Bool("rest") == true ? "Hiatus" : root.Bool("finished") == true ? "Completed" : "Ongoing";
        return new SourceSeriesDetail(sourceSeriesId, root.Str("titleName") ?? sourceSeriesId,
            $"{BaseUrl}/webtoon/list?titleId={sourceSeriesId}", root.Str("thumbnailUrl"), root.Str("synopsis"), status);
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        List<SourceChapter> chapters = [];
        var seen = new HashSet<string>(Ord);
        var page = 1;
        for (var i = 0; i < MaxListPages && page != 0; i++) {
            JsonElement root;
            try { root = await GetJsonAsync($"api/article/list?titleId={sourceSeriesId}&page={page}", ct); }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized) {
                throw new InvalidOperationException($"Naver Webtoon title {sourceSeriesId} is adult-restricted and requires a login");
            }
            int parsed = 0, added = 0;
            foreach (var item in root.Items("articleList"))
                if (ParseChapter(sourceSeriesId, item) is { } ch) {
                    chapters.Add(ch);
                    parsed++;
                    if (seen.Add(ch.SourceChapterId)) added++;
                }
            if (parsed > 0 && added == 0) break;
            page = root.Obj("pageInfo")?.Int("nextPage") ?? 0;
        }
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        using var res = await Client.GetAsync($"webtoon/detail?titleId={chapter.SourceSeriesId}&no={chapter.SourceChapterId}", ct);
        res.EnsureSuccessStatusCode();
        var finalUri = res.RequestMessage?.RequestUri;
        if (finalUri is not null && EqI(finalUri.Host, "nid.naver.com"))
            throw new InvalidOperationException($"Naver Webtoon chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId} redirected to a login wall");
        if (finalUri is not null && EqI(finalUri.AbsolutePath, "/webtoon/list"))
            throw new ChapterLockedException($"Naver Webtoon chapter {chapter.SourceChapterId} of {chapter.SourceSeriesId} is not free");
        var doc = await SourceHelp.ParseHtmlAsync(await res.Content.ReadAsStringAsync(ct), ct);
        var urls = doc.QuerySelectorAll(".wt_viewer img[id^='content_image_']").Select(i => i.Src()).OfType<string>();
        return PagesOrThrow(urls, chapter.SourceChapterId, locked: true);
    }

    SourceChapter? ParseChapter(string sourceSeriesId, JsonElement item) {
        if (item.ValueKind != JsonValueKind.Object || item.Int("no") is not { } no
            || item.Bool("charge") == true || item.Bool("thumbnailLock") == true) return null;
        var raw = no.ToString(Inv);
        return MakeChapter(sourceSeriesId, raw, raw, no, title: item.NonEmpty("subtitle"),
            releaseDate: ParseServiceDate(item.Str("serviceDateDescription")),
            url: $"{BaseUrl}/webtoon/detail?titleId={sourceSeriesId}&no={no}");
    }

    static DateTime? ParseServiceDate(string? text) {
        if (Blank(text)) return null;
        var s = text.Trim();
        if (s.Contains(':')) {
            var nowKst = DateTimeOffset.UtcNow.ToOffset(KstOffset);
            return new DateTimeOffset(nowKst.Year, nowKst.Month, nowKst.Day, 0, 0, 0, KstOffset).UtcDateTime;
        }
        return DateTime.TryParseExact(s, "yy.MM.dd", Inv, DateTimeStyles.None, out var d)
            ? new DateTimeOffset(d.Year, d.Month, d.Day, 0, 0, 0, KstOffset).UtcDateTime : null;
    }
}
