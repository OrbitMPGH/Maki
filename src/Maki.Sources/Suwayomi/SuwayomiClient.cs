using Maki.Core.Mihon;

namespace Maki.Sources.Suwayomi;

public sealed record SuwayomiAbout(string Name, string Version, string? BuildType);
public sealed record SuwayomiSourceInfo(string Id, string Name, string DisplayName, string Lang, string? ContentWarning, bool IsNsfw);
public sealed record SuwayomiManga(
    int Id, string? SourceId, string Url, string Title, string? ThumbnailUrl,
    string? Author, string? Description, string? RealUrl, string? Status);
public sealed record SuwayomiChapter(int Id, string Url, string Name, double ChapterNumber, string? Scanlator, long UploadDate, int SourceOrder, string? RealUrl);
public sealed record SuwayomiRefresh(SuwayomiManga? Manga, IReadOnlyList<SuwayomiChapter>? Chapters);

public sealed class SuwayomiClient(IHttpClientFactory httpClientFactory, SuwayomiSettings settings, TimeProvider time) {
    public const string HttpClientName = "suwayomi";
    public const string PagesHttpClientName = "suwayomi-pages";
    static readonly TimeSpan InstalledRefetchFloor = Mins(1);
    static readonly TimeSpan InstalledTtl = Mins(10);
    const string MangaFields = "id sourceId url title thumbnailUrl author description realUrl status";
    const string ChapterFields = "id url name chapterNumber scanlator uploadDate sourceOrder realUrl";
    record InstalledSet(Uri For, HashSet<string> Ids, DateTimeOffset FetchedAt);
    readonly SemaphoreSlim _installedGate = new(1, 1);
    volatile InstalledSet? _installed;
    volatile bool _legacyRefresh;
    volatile bool _legacySourceFields;
    public async Task<SuwayomiConnection> ConnectionAsync(CancellationToken ct = default) =>
        await settings.GetAsync(ct) ?? throw new SourceErrorException("Suwayomi is not configured in Maki's settings");
    public async Task<SuwayomiAbout> AboutAsync(CancellationToken ct = default, bool anonymous = false) {
        var about = (await PostAsync("AboutServer", "query AboutServer { aboutServer { name version buildType } }", null, ct, anonymous))
            .GetProperty("aboutServer");
        return new SuwayomiAbout(about.Str("name") ?? "Suwayomi", about.Str("version") ?? "", about.Str("buildType"));
    }

    public async Task<IReadOnlyList<SuwayomiSourceInfo>> ListSourcesAsync(CancellationToken ct = default, bool probe = false) {
        if (!_legacySourceFields)
            try {
                return ParseSources(await PostAsync("Sources",
                    "query Sources { sources { nodes { id name lang displayName isNsfw contentWarning } } }", null, ct, skipLimit: probe));
            } catch (SuwayomiGraphQlException ex) when (ex.IsUndefinedField("contentWarning")) { _legacySourceFields = true; }
        return ParseSources(await PostAsync("Sources", "query Sources { sources { nodes { id name lang displayName isNsfw } } }", null, ct, skipLimit: probe));
    }

    public async Task EnsureInstalledAsync(string sourceId, CancellationToken ct = default) {
        var connection = await ConnectionAsync(ct);
        var now = time.GetUtcNow();
        var known = _installed;
        if (known is not null && known.For == connection.BaseUri) {
            var present = known.Ids.Contains(sourceId);
            if (now - known.FetchedAt < (present ? InstalledTtl : InstalledRefetchFloor)) {
                if (present) return;
                throw NotInstalled(sourceId);
            }
        }
        await _installedGate.WaitAsync(ct);
        try {
            known = _installed;
            if (known is null || known.For != connection.BaseUri || now - known.FetchedAt >= InstalledRefetchFloor) {
                var data = await PostAsync("InstalledSources", "query InstalledSources { sources { nodes { id } } }", null, ct);
                var ids = Nodes(data, "sources").Select(n => SuwayomiGraphQl.LongString(n, "id")).OfType<string>().ToHashSet(Ord);
                _installed = known = new InstalledSet(connection.BaseUri, ids, time.GetUtcNow());
            }
        } finally { _installedGate.Release(); }
        if (!known.Ids.Contains(sourceId)) throw NotInstalled(sourceId);
    }

    public async Task<IReadOnlyList<SuwayomiManga>> SearchAsync(string sourceId, string query, CancellationToken ct = default) {
        var data = await PostAsync("Search",
            "mutation Search($source: LongString!, $query: String!) { fetchSourceManga(input: {source: $source, type: SEARCH, page: 1, query: $query}) { mangas { " + MangaFields + " } } }",
            new { source = sourceId, query }, ct);
        return JsonRead.Arr(data.GetProperty("fetchSourceManga"), "mangas") is { } mangas
            ? [.. mangas.EnumerateArray().Select(ParseManga)]
            : throw new InvalidOperationException("Suwayomi answered Search without a manga list");
    }

    public async Task<int?> FindMangaIdAsync(string sourceId, string url, CancellationToken ct = default) {
        var data = await PostAsync("MangaByUrl",
            "query MangaByUrl($sourceId: LongString!, $url: String!) { mangas(condition: {sourceId: $sourceId, url: $url}) { nodes { id } } }",
            new { sourceId, url }, ct);
        return Nodes(data, "mangas").Select(n => SuwayomiGraphQl.Int(n, "id")).Cast<int?>().FirstOrDefault(id => id > 0);
    }

    public async Task<string?> MangaSourceIdAsync(int mangaId, CancellationToken ct = default) {
        var data = await PostAsync("MangaSource", "query MangaSource($id: Int!) { manga(id: $id) { sourceId } }", new { id = mangaId }, ct);
        return data.Obj("manga") is { } m ? SuwayomiGraphQl.LongString(m, "sourceId") : null;
    }

    public async Task<SuwayomiRefresh> RefreshAsync(int mangaId, bool manga, bool chapters, CancellationToken ct = default) {
        if (!_legacyRefresh)
            try {
                var data = await PostAsync("Refresh",
                    "mutation Refresh($id: Int!, $fetchManga: Boolean!, $fetchChapters: Boolean!) { fetchMangaAndChapters(input: {id: $id, fetchManga: $fetchManga, fetchChapters: $fetchChapters}) { manga { " + MangaFields + " } chapters { " + ChapterFields + " } } }",
                    new { id = mangaId, fetchManga = manga, fetchChapters = chapters }, ct);
                var payload = data.GetProperty("fetchMangaAndChapters");
                return new SuwayomiRefresh(
        payload.Obj("manga") is { } m ? ParseManga(m) : manga ? throw new InvalidOperationException("Suwayomi answered Refresh without the manga") : null,
        chapters ? ParseChapters(payload) : null);
            } catch (SuwayomiGraphQlException ex) when (ex.IsUndefinedField("fetchMangaAndChapters")) { _legacyRefresh = true; }
        SuwayomiManga? refreshedManga;
        if (manga) {
            var data = await PostAsync("RefreshManga",
                "mutation RefreshManga($id: Int!) { fetchManga(input: {id: $id}) { manga { " + MangaFields + " } } }", new { id = mangaId }, ct);
            refreshedManga = ParseManga(data.GetProperty("fetchManga").GetProperty("manga"));
        } else {

            var data = await PostAsync("MangaById", "query MangaById($id: Int!) { manga(id: $id) { " + MangaFields + " } }", new { id = mangaId }, ct);
            refreshedManga = data.Obj("manga") is { } stored ? ParseManga(stored) : null;
        }
        IReadOnlyList<SuwayomiChapter>? refreshedChapters = chapters
            ? ParseChapters(
            (await PostAsync(
            "RefreshChapters",
            "mutation RefreshChapters($id: Int!) { fetchChapters(input: {mangaId: $id}) { chapters { " + ChapterFields + " } } }",
            new { id = mangaId }, ct)).GetProperty("fetchChapters"))
            : null;
        return new SuwayomiRefresh(refreshedManga, refreshedChapters);
    }

    public async Task<int?> FindChapterIdAsync(int mangaId, string url, CancellationToken ct = default) {
        var data = await PostAsync("ChapterByUrl",
            "query ChapterByUrl($mangaId: Int!, $url: String!) { chapters(condition: {mangaId: $mangaId, url: $url}) { nodes { id } } }",
            new { mangaId, url }, ct);
        return Nodes(data, "chapters").Select(n => SuwayomiGraphQl.Int(n, "id")).Cast<int?>().FirstOrDefault(id => id > 0);
    }

    public async Task<(IReadOnlyList<string> Pages, string? ChapterUrl)> FetchPagesAsync(int chapterId, CancellationToken ct = default) {
        var data = await PostAsync("Pages",
            "mutation Pages($chapterId: Int!) { fetchChapterPages(input: {chapterId: $chapterId}) { pages chapter { url } } }",
            new { chapterId }, ct);
        var payload = data.GetProperty("fetchChapterPages");
        if (payload.Arr("pages") is not { } pages)
            throw new InvalidOperationException("Suwayomi answered Pages without a page list");
        var chapterUrl = payload.Obj("chapter") is { } ch ? ch.Str("url") : null;
        return ([.. pages.EnumerateArray().Select(p => p.GetString()).OfType<string>()], chapterUrl);
    }

    async Task<JsonElement> PostAsync(string operation, string query, object? variables, CancellationToken ct, bool skipAuth = false, bool skipLimit = false) =>
        await SuwayomiGraphQl.PostAsync(httpClientFactory.CreateClient(HttpClientName), (await ConnectionAsync(ct)).GraphQlUri,
            operation, query, variables, ct, skipAuth, skipLimit);
    static SourceErrorException NotInstalled(string sourceId) =>
        new($"The Suwayomi extension for source {sourceId} is no longer installed. Reinstall it in Suwayomi, or remove the source in Maki's Suwayomi settings.");
    static IEnumerable<JsonElement> Nodes(JsonElement data, string field) =>
        data.Obj(field) is { } conn && conn.Arr("nodes") is { } nodes
            ? nodes.EnumerateArray()
            : throw new InvalidOperationException($"Suwayomi answered without a {field} list");
    static List<SuwayomiSourceInfo> ParseSources(JsonElement data) =>
        [.. Nodes(data, "sources").Select(
        n => new SuwayomiSourceInfo(
        SuwayomiGraphQl.LongString(n, "id") ?? "", n.Str("name") ?? "", n.Str("displayName", "name") ?? "",
        n.Str("lang") ?? "", n.Str("contentWarning"), n.Bool("isNsfw") == true))
            .Where(s => s.Id.Length > 0)];
    static SuwayomiManga ParseManga(JsonElement m) =>
        m.ValueKind != JsonValueKind.Object ? throw new InvalidOperationException("Suwayomi answered without the manga")
        : new SuwayomiManga(SuwayomiGraphQl.Int(m, "id"), SuwayomiGraphQl.LongString(m, "sourceId"),
            m.Str("url") ?? "", m.Str("title") ?? "", m.Str("thumbnailUrl"),
            m.Str("author"), m.Str("description"), m.Str("realUrl"), m.Str("status"));
    static List<SuwayomiChapter> ParseChapters(JsonElement payload) =>
        payload.Arr("chapters") is { } chapters
            ? [.. chapters.EnumerateArray().Select(
        c => new SuwayomiChapter(
        SuwayomiGraphQl.Int(c, "id"), c.Str("url") ?? "", c.Str("name") ?? "",
        c.TryGetProperty("chapterNumber", out var n) && n.ValueKind == JsonValueKind.Number ? MihonFloat.Narrow((float)n.GetDouble()) : -1,
        c.Str("scanlator"), SuwayomiGraphQl.Long(c, "uploadDate"), SuwayomiGraphQl.Int(c, "sourceOrder"),
        c.Str("realUrl")))]
            : throw new InvalidOperationException("Suwayomi answered without a chapter list");
}
