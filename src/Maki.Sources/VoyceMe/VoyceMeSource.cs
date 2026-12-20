namespace Maki.Sources.VoyceMe;

public partial class VoyceMeSource(IHttpClientFactory httpClientFactory, TimeProvider? clock = null) : HttpSourceBase(httpClientFactory, HttpClientName) {
    public const string HttpClientName = "source-voyceme";
    public const string StaticUrl = "https://dlkfxmdtxtzpb.cloudfront.net/";
    const string SeriesFilter = "publish: { _eq: 1 }, type: { id: { _in: [2, 4] } }";
    const string ChapterFields = "id title publish publish_date created_at is_deleted locks { is_active start_date end_date }";
    const string SearchQuery = "query($search: String!) { voyce_series(where: { " + SeriesFilter + ", title: { _ilike: $search } }, order_by: [{ views_counts: { count: desc_nulls_last } }], limit: 25) { slug title thumbnail description author { username } } }";
    const string DetailQuery = "query($slug: String!) { voyce_series(where: { " + SeriesFilter + ", slug: { _eq: $slug } }, limit: 1) { slug title thumbnail description status } }";
    const string ChaptersQuery = "query($slug: String!) { voyce_series(where: { " + SeriesFilter + ", slug: { _eq: $slug } }, limit: 1) { slug chapters(order_by: [{ order: asc }]) { " + ChapterFields + " } } }";
    const string PagesQuery = "query($chapterId: Int!) { voyce_chapters(where: { id: { _eq: $chapterId } }) { " + ChapterFields + " } voyce_chapter_images(where: { chapter_id: { _eq: $chapterId } }, order_by: { sort_order: asc }) { image } }";
    readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public override string Name => "voyceme";
    public override string DisplayName => "Voyce.me";
    public override string BaseUrl => "https://www.voyce.me";
    public override SourceCapabilities Capabilities => SourceCapabilities.ListsLockedChapters;
    public override SourceKind Kind => SourceKind.Official;
    public override SourceContent Content => SourceContent.Webtoon;
    public override IReadOnlyList<string> CoverHosts => ["dlkfxmdtxtzpb.cloudfront.net"];

    public override string? ResolveSeriesIdFromUrl(Uri url) => PathTail(url, "/series/", true);

    public override async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) =>
        Series(await QueryAsync(SearchQuery, new { search = $"%{title.Trim()}%" }, ct))
            .Where(s => !Empty(s.Property("slug")))
            .Select(s => {
                var slug = s.Property("slug")!;
                return new SourceSeriesResult(slug, s.Property("title")?.Trim() ?? slug, SeriesUrl(slug),
                    Asset(s.Property("thumbnail")), PlainText(s.Property("description")), Author: s.Obj("author")?.Property("username"));
            }).ToList();

    public override async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        var series = await GetSeriesRowAsync(DetailQuery, sourceSeriesId, ct);
        return new SourceSeriesDetail(sourceSeriesId, series.Property("title")?.Trim() ?? sourceSeriesId, SeriesUrl(sourceSeriesId),
            Asset(series.Property("thumbnail")), PlainText(series.Property("description")), series.Property("status"));
    }

    public override async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        var rows = (await GetSeriesRowAsync(ChaptersQuery, sourceSeriesId, ct)).Arr("chapters")
            ?? throw new InvalidOperationException($"Voyce.me series {sourceSeriesId} has no chapter array");
        var now = _clock.GetUtcNow();
        var listed = new List<(string Id, string Title, DateTimeOffset? Released, DateTimeOffset? LockEnd, bool Locked)>();
        foreach (var row in rows.EnumerateArray()) {
            var id = row.Property("id");
            var title = row.Property("title")?.Trim();
            if (Empty(id) || Empty(title) || Unavailable(row, now) is not null) continue;
            var (locked, end) = ActiveLock(row, now);
            listed.Add((id, title, Released(row), end, locked));
        }
        var numbers = EpisodeTitles.Numbers(listed.Select(c => c.Title).ToList());
        var titles = EpisodeTitles.DistinctUnnumbered(listed.Select((c, i) => (numbers[i].Number, numbers[i].Season, c.Title)).ToList());
        return Normalize(listed.Select((c, i) => MakeChapter(sourceSeriesId, c.Id, c.Title, numbers[i].Number, numbers[i].Season,
            titles[i], releaseDate: c.Released?.UtcDateTime, url: $"{SeriesUrl(sourceSeriesId)}/{c.Id}", locked: c.Locked, unlockAt: c.LockEnd)));
    }

    public override async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) {
        if (!int.TryParse(chapter.SourceChapterId, NumberStyles.None, Inv, out var chapterId))
            throw new ArgumentException($"Voyce.me chapter id must be numeric, got '{chapter.SourceChapterId}'");
        var data = await QueryAsync(PagesQuery, new { chapterId }, ct);
        var rows = data.Arr("voyce_chapters") ?? throw new InvalidOperationException($"Voyce.me chapter {chapterId} answered without voyce_chapters");
        var row = rows.EnumerateArray().FirstOrDefault(r => r.Property("id") == chapterId.ToString(Inv));
        if (row.ValueKind != JsonValueKind.Object)
            throw new HttpRequestException($"Voyce.me has no chapter {chapterId}", null, HttpStatusCode.NotFound);
        if (row.Arr("locks") is null)
            throw new InvalidOperationException($"Voyce.me chapter {chapterId} answered without its locks");
        var now = _clock.GetUtcNow();
        switch (Unavailable(row, now)) {
            case Availability.Gone: throw new HttpRequestException($"Voyce.me chapter {chapterId} is unpublished or deleted", null, HttpStatusCode.NotFound);
            case Availability.Scheduled: throw new ChapterLockedException($"Voyce.me chapter {chapterId} is not out yet", Released(row));
        }
        var (locked, end) = ActiveLock(row, now);
        if (locked) throw new ChapterLockedException($"Voyce.me chapter {chapterId} is locked", end);
        var images = data.Arr("voyce_chapter_images") ?? throw new InvalidOperationException($"Voyce.me chapter {chapterId} answered without an image list");
        return SourceHelp.RefererPages(images.EnumerateArray().Select(i => Asset(i.Property("image"))).OfType<string>(), BaseUrl);
    }

    enum Availability { Gone, Scheduled }

    async Task<JsonElement> GetSeriesRowAsync(string query, string slug, CancellationToken ct) {
        var series = Series(await QueryAsync(query, new { slug }, ct)).FirstOrDefault();
        return series.ValueKind == JsonValueKind.Object ? series
            : throw new HttpRequestException($"Voyce.me has no series {slug}", null, HttpStatusCode.NotFound);
    }

    static Availability? Unavailable(JsonElement row, DateTimeOffset now) =>
        row.Property("publish") != "1" || row.Bool("is_deleted") == true ? Availability.Gone
        : Released(row) > now ? Availability.Scheduled : null;

    static DateTimeOffset? Released(JsonElement row) => Date(row.Property("publish_date")) ?? Date(row.Property("created_at"));

    static (bool Locked, DateTimeOffset? EndsAt) ActiveLock(JsonElement chapter, DateTimeOffset now) {
        foreach (var e in chapter.Items("locks")) {
            if (e.Bool("is_active") != true) continue;
            var start = Date(e.Property("start_date"));
            var end = Date(e.Property("end_date"));
            if ((start is null || start <= now) && (end is null || end > now)) return (true, end);
        }
        return (false, null);
    }

    async Task<JsonElement> QueryAsync(string query, object variables, CancellationToken ct) {
        using var res = await Client.PostAsJsonAsync("", new { query, variables }, ct);
        res.EnsureSuccessStatusCode();
        var root = JsonRead.Parse(await res.Content.ReadAsStringAsync(ct));
        if (root.Arr("errors") is { } errors && errors.GetArrayLength() > 0)
            throw new InvalidOperationException($"Voyce.me GraphQL error: {errors[0].Property("message")}");
        return root.Obj("data") ?? throw new InvalidOperationException("Voyce.me GraphQL answered without data");
    }

    static IEnumerable<JsonElement> Series(JsonElement data) =>
        data.Arr("voyce_series")?.EnumerateArray() ?? throw new InvalidOperationException("Voyce.me GraphQL answered without voyce_series");
    string SeriesUrl(string slug) => $"{BaseUrl}/series/{slug}";
    static string? Asset(string? path) =>
        Blank(path) ? null
        : path.StartsWith("https://", OrdinalIgnoreCase) || path.StartsWith("http://", OrdinalIgnoreCase) ? path
        : StaticUrl + string.Join('/', path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));
    static DateTimeOffset? Date(string? value) =>
        DateTimeOffset.TryParse(value, Inv, AssumeUniversal | AdjustToUniversal, out var parsed) ? parsed : null;
    static string? PlainText(string? html) =>
        Blank(html) ? null : SourceHelp.NonEmpty(Whitespace().Replace(WebUtility.HtmlDecode(HtmlTag().Replace(WebUtility.HtmlDecode(html), " ")), " "));

    [GeneratedRegex("<[^>]+>")] private static partial Regex HtmlTag();
    [GeneratedRegex(@"\s+")] private static partial Regex Whitespace();
}
