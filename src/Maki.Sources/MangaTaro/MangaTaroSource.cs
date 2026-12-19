using System.Security.Cryptography;

namespace Maki.Sources.MangaTaro;

// Series id is WordPress post id; chapter list uses an hourly MD5 token synced against server Date.
public partial class MangaTaroSource(IHttpClientFactory httpClientFactory, TimeProvider? clock = null) : ISource
{
    public const string HttpClientName = "source-mangataro";
    private const int ChapterPageSize = 500, MaxChapterPages = 20;
    private const char Dash = (char)0x2014;
    private static readonly string DashText = Dash.ToString();

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private long _serverOffsetTicks;

    public string Name => "mangataro";
    public string DisplayName => "MangaTaro";
    public string BaseUrl => "https://mangataro.org";
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceContent Content => SourceContent.Manga | SourceContent.Manhwa | SourceContent.Manhua;
    public bool ReleaseDatesAreReliable => false;

    private HttpClient Client => httpClientFactory.CreateClient(HttpClientName);

    public async ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default)
    {
        var marker = url.AbsolutePath.StartsWith("/manga/", StringComparison.OrdinalIgnoreCase) ? "/manga/"
            : url.AbsolutePath.StartsWith("/read/", StringComparison.OrdinalIgnoreCase) ? "/read/" : null;
        if (marker is null || SourceUrl.PathTail(url, BaseUrl, marker, firstSegmentOnly: true) is not { } slug) return null;

        try
        {
            var match = MangaIdAttribute().Match(await Client.GetStringAsync($"manga/{Uri.EscapeDataString(slug)}", ct));
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        using var response = await Client.PostAsJsonAsync("auth/search", new { query = title.Trim(), limit = 25 }, ct);
        response.EnsureSuccessStatusCode();
        if (JsonRead.Arr(JsonRead.Parse(await response.Content.ReadAsStringAsync(ct)), "results") is not { } rows) return [];

        var results = new List<SourceSeriesResult>();
        foreach (var row in rows.EnumerateArray())
        {
            var id = JsonRead.Property(row, "id");
            var slug = JsonRead.Property(row, "slug");
            if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(slug) ||
                string.Equals(JsonRead.Property(row, "type"), "Novel", StringComparison.OrdinalIgnoreCase)) continue;

            var authors = JsonRead.Arr(row, "authors") is { } a
                ? string.Join(", ", a.EnumerateArray().Select(JsonRead.Text).Where(n => !string.IsNullOrWhiteSpace(n)))
                : null;
            results.Add(new SourceSeriesResult(
                id, Decode(JsonRead.Property(row, "title")) ?? slug, SeriesUrl(slug),
                JsonRead.Property(row, "thumbnail"), Decode(JsonRead.Property(row, "description")),
                Author: string.IsNullOrEmpty(authors) ? null : authors));
        }
        return results;
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        RequireNumeric(sourceSeriesId, "series");
        var root = await JsonRead.GetAsync(Client, $"wp-json/wp/v2/manga/{sourceSeriesId}?_embed", ct);
        var slug = JsonRead.Property(root, "slug") ?? sourceSeriesId;
        var title = JsonRead.Obj(root, "title") is { } t ? Decode(JsonRead.Property(t, "rendered")) : null;
        var content = JsonRead.Obj(root, "content") is { } c ? JsonRead.Property(c, "rendered") : null;
        var cover = JsonRead.Obj(root, "_embedded") is { } emb && JsonRead.Arr(emb, "wp:featuredmedia") is { } media
            ? media.EnumerateArray().Select(m => JsonRead.Property(m, "source_url")).FirstOrDefault(u => u is not null)
            : null;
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
                throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} still had more after {MaxChapterPages * ChapterPageSize} chapters");

            var root = await ChapterPageAsync(sourceSeriesId, page * ChapterPageSize, ct);
            if (JsonRead.Arr(root, "chapters") is not { } rows)
                throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} has no chapter array");
            if (JsonRead.Bool(root, "has_more") is not { } hasMore)
                throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} has no has_more flag");

            var count = 0;
            foreach (var row in rows.EnumerateArray())
            {
                count++;
                if (ChapterOf(sourceSeriesId, row) is { } ch) chapters.Add(ch);
            }
            rowCount += count;
            if (!hasMore || count == 0) break;
        }

        if (rowCount > 0 && chapters.Count == 0)
            throw new InvalidOperationException($"MangaTaro manga-chapters for {sourceSeriesId} listed no usable chapter (id, number and language)");
        return SourceChapterList.Normalize(chapters);
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        RequireNumeric(chapter.SourceChapterId, "chapter");
        var path = $"auth/chapter-content?chapter_id={chapter.SourceChapterId}";
        if (JsonRead.Arr(await JsonRead.GetAsync(Client, path, ct), "images") is not { } images)
            throw new InvalidOperationException($"MangaTaro {path} has no image list");

        return SourceHelp.RefererPages(
            images.EnumerateArray().Select(JsonRead.Text).Where(u => !string.IsNullOrWhiteSpace(u) && !IsSiteAsset(u!)).Select(u => u!),
            BaseUrl);
    }

    private SourceChapter? ChapterOf(string sourceSeriesId, JsonElement row)
    {
        var id = JsonRead.Property(row, "id");
        var raw = JsonRead.Property(row, "chapter")?.Trim();
        var language = JsonRead.Property(row, "language")?.Trim();
        if (id is null || !IsNumeric(id) || string.IsNullOrEmpty(raw) || string.IsNullOrEmpty(language)) return null;

        var parsed = ChapterNumberParser.Parse(raw);
        var title = Decode(JsonRead.Property(row, "title"))?.Trim();
        var group = Decode(JsonRead.Property(row, "group_name"))?.Trim().Trim(Dash).Trim();
        return new SourceChapter(
            Name, sourceSeriesId, id, raw, parsed.Number, parsed.Volume,
            IsPlaceholder(title) ? null : title, language,
            RelativeDate.Parse(JsonRead.Property(row, "date")),
            JsonRead.Property(row, "url"), IsPlaceholder(group) ? null : group);
    }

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
            return JsonRead.Parse(await response.Content.ReadAsStringAsync(ct));
        }
    }

    internal static string ChapterListPath(string mangaId, int offset, DateTimeOffset now)
    {
        var seconds = now.ToUnixTimeSeconds();
        var secret = $"mng_ch_{now.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)}";
        var token = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes($"{seconds}{secret}")))[..16];
        return $"auth/manga-chapters?manga_id={Uri.EscapeDataString(mangaId)}&offset={offset}&limit={ChapterPageSize}&order=DESC&_t={token}&_ts={seconds}";
    }

    private static bool IsSiteAsset(string url) =>
        url.Contains("/group-avatars/", StringComparison.OrdinalIgnoreCase) || url.Contains("tarop.png", StringComparison.OrdinalIgnoreCase);

    private string SeriesUrl(string slug) => $"{BaseUrl}/manga/{slug}";
    private static bool IsNumeric(string value) => value.Length is > 0 and <= 18 && value.All(char.IsAsciiDigit);
    private static void RequireNumeric(string id, string what) { if (!IsNumeric(id)) throw new ArgumentException($"MangaTaro {what} id must be numeric, got '{id}'"); }
    private static bool IsPlaceholder(string? value) => string.IsNullOrEmpty(value) || value is "N/A" or "-" || value == DashText;
    private static string? Decode(string? value) => value is null ? null : WebUtility.HtmlDecode(WebUtility.HtmlDecode(value));

    private static string? PlainText(string? html) =>
        string.IsNullOrWhiteSpace(html) ? null
            : Whitespace().Replace(Decode(HtmlTag().Replace(html, " "))!, " ").Trim() is { Length: > 0 } clean ? clean : null;

    [GeneratedRegex(@"data-manga-id=""(\d+)""")] private static partial Regex MangaIdAttribute();
    [GeneratedRegex("<[^>]+>")] private static partial Regex HtmlTag();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
}
