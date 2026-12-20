namespace Maki.Sources.MangaTaro;

public partial class MangaTaroSource(IHttpClientFactory httpClientFactory, TimeProvider? clock = null) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-mangataro";
    const int ChapterPageSize = 500, MaxChapterPages = 20;
    const char Dash = (char)0x2014;
    static readonly string DashText = Dash.ToString();
    readonly TimeProvider _clock = clock ?? TimeProvider.System;
    long _serverOffsetTicks;

    public override string Name => "mangataro";
    public override string DisplayName => "MangaTaro";
    public override string BaseUrl => "https://mangataro.org";
    public override SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;
    public override bool ReleaseDatesAreReliable => false;

    public override async ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default) {
        var marker = url.AbsolutePath.StartsWith("/manga/", OrdinalIgnoreCase) ? "/manga/"
            : url.AbsolutePath.StartsWith("/read/", OrdinalIgnoreCase) ? "/read/" : null;
        if (marker is null || PathTail(url, marker, true) is not { } slug) return null;
        try {
            var m = MangaIdAttribute().Match(await Client.GetStringAsync($"manga/{Uri.EscapeDataString(slug)}", ct));
            return m.Success ? m.Groups[1].Value : null;
        } catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) {
        using var res = await Client.PostAsJsonAsync("auth/search", new { query = title.Trim(), limit = 25 }, ct);
        res.EnsureSuccessStatusCode();
        List<SourceSeriesResult> results = [];
        foreach (var row in JsonRead.Parse(await res.Content.ReadAsStringAsync(ct)).Items("results")) {
            var id = row.Property("id");
            var slug = row.Property("slug");
            if (Empty(id) || Empty(slug) || EqI(row.Property("type"), "Novel")) continue;
            var authors = string.Join(", ", row.Items("authors").Select(JsonRead.Text).Where(n => !Blank(n)));
            results.Add(new SourceSeriesResult(id, Decode(row.Property("title")) ?? slug, $"{BaseUrl}/manga/{slug}",
                row.Property("thumbnail"), Decode(row.Property("description")), Author: Empty(authors) ? null : authors));
        }
        return results;
    }

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        RequireNumeric(sourceSeriesId, "series");
        var root = await GetJsonAsync($"wp-json/wp/v2/manga/{sourceSeriesId}?_embed", ct);
        var slug = root.Property("slug") ?? sourceSeriesId;
        var cover = root.Obj("_embedded")?.Items("wp:featuredmedia").Select(m => m.Property("source_url")).FirstOrDefault(u => u is not null);
        return new SourceSeriesDetail(sourceSeriesId, Decode(root.Obj("title")?.Property("rendered")) ?? slug,
            $"{BaseUrl}/manga/{slug}", cover, PlainText(root.Obj("content")?.Property("rendered")));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        RequireNumeric(sourceSeriesId, "series");
        List<SourceChapter> chapters = [];
        var rowCount = 0;
        for (var page = 0; ; page++) {
            if (page >= MaxChapterPages)
                throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} still had more after {MaxChapterPages * ChapterPageSize} chapters");
            var root = await ChapterPageAsync(sourceSeriesId, page * ChapterPageSize, ct);
            var rows = root.Arr("chapters") ?? throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} has no chapter array");
            var hasMore = root.Bool("has_more") ?? throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} has no has_more flag");
            var count = 0;
            foreach (var row in rows.EnumerateArray()) {
                count++;
                if (ChapterOf(sourceSeriesId, row) is { } ch) chapters.Add(ch);
            }
            rowCount += count;
            if (!hasMore || count == 0) break;
        }
        if (rowCount > 0 && chapters.Count == 0)
            throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} listed no usable chapter (id, number and language)");
        return Normalize(chapters);
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        RequireNumeric(chapter.SourceChapterId, "chapter");
        var path = $"auth/chapter-content?chapter_id={chapter.SourceChapterId}";
        var images = (await GetJsonAsync(path, ct)).Arr("images") ?? throw new InvalidOperationException($"MangaTaro {path} has no image list");
        return SourceHelp.RefererPages(images.EnumerateArray().Select(JsonRead.Text).Where(u => !Blank(u) && !IsSiteAsset(u!)).Cast<string>(), BaseUrl);
    }

    SourceChapter? ChapterOf(string sourceSeriesId, JsonElement row) {
        var id = row.Property("id");
        var raw = row.Property("chapter")?.Trim();
        var lang = row.Property("language")?.Trim();
        if (id is null || !IsNumeric(id) || Empty(raw) || Empty(lang)) return null;
        var parsed = ChapterNumberParser.Parse(raw);
        var title = Decode(row.Property("title"))?.Trim();
        var group = Decode(row.Property("group_name"))?.Trim().Trim(Dash).Trim();
        return MakeChapter(sourceSeriesId, id, raw, parsed.Number, parsed.Volume, IsPlaceholder(title) ? null : title, lang,
            RelativeDate.Parse(row.Property("date")), row.Property("url"), IsPlaceholder(group) ? null : group);
    }

    async Task<JsonElement> ChapterPageAsync(string mangaId, int offset, CancellationToken ct) {
        for (var attempt = 0; ; attempt++) {
            var offsetNow = _clock.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _serverOffsetTicks));
            using var res = await Client.GetAsync(ChapterListPath(mangaId, offset, offsetNow), ct);
            if (res.StatusCode == HttpStatusCode.Forbidden && attempt == 0 && res.Headers.Date is { } serverNow) {
                Interlocked.Exchange(ref _serverOffsetTicks, (serverNow - _clock.GetUtcNow()).Ticks);
                continue;
            }
            res.EnsureSuccessStatusCode();
            return JsonRead.Parse(await res.Content.ReadAsStringAsync(ct));
        }
    }

    internal static string ChapterListPath(string mangaId, int offset, DateTimeOffset now) {
        var seconds = now.ToUnixTimeSeconds();
        var secret = $"mng_ch_{now.UtcDateTime.ToString("yyyyMMddHH", Inv)}";
        var token = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{seconds}{secret}")))[..16];
        return $"auth/manga-chapters?manga_id={Uri.EscapeDataString(mangaId)}&offset={offset}&limit={ChapterPageSize}&order=DESC&_t={token}&_ts={seconds}";
    }

    static bool IsSiteAsset(string url) => url.Contains("/group-avatars/", OrdinalIgnoreCase) || url.Contains("tarop.png", OrdinalIgnoreCase);
    static bool IsNumeric(string v) => v.Length is > 0 and <= 18 && v.All(char.IsAsciiDigit);
    static void RequireNumeric(string id, string what) { if (!IsNumeric(id)) throw new ArgumentException($"MangaTaro {what} id must be numeric, got '{id}'"); }
    static bool IsPlaceholder(string? v) => Empty(v) || v is "N/A" or "-" || v == DashText;
    static string? Decode(string? v) => v is null ? null : WebUtility.HtmlDecode(WebUtility.HtmlDecode(v));
    static string? PlainText(string? html) =>
        Blank(html) ? null : SourceHelp.NonEmpty(Whitespace().Replace(Decode(HtmlTag().Replace(html, " "))!, " "));

    [GeneratedRegex(@"data-manga-id=""(\d+)""")] private static partial Regex MangaIdAttribute();
    [GeneratedRegex("<[^>]+>")] private static partial Regex HtmlTag();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
}
