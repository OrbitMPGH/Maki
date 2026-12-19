using Maki.Core.Mihon;

namespace Maki.Sources.Suwayomi;

public sealed record SuwayomiAbout(string Name, string Version, string? BuildType);
public sealed record SuwayomiSourceInfo(string Id, string Name, string DisplayName, string Lang, string? ContentWarning, bool IsNsfw);
public sealed record SuwayomiManga(
    int Id, string? SourceId, string Url, string Title, string? ThumbnailUrl,
    string? Author, string? Description, string? RealUrl, string? Status);
public sealed record SuwayomiChapter(
    int Id, string Url, string Name, double ChapterNumber, string? Scanlator,
    long UploadDate, int SourceOrder, string? RealUrl);
public sealed record SuwayomiRefresh(SuwayomiManga? Manga, IReadOnlyList<SuwayomiChapter>? Chapters);

public sealed class SuwayomiClient(IHttpClientFactory httpClientFactory, SuwayomiSettings settings, TimeProvider time)
{
    public const string HttpClientName = "suwayomi";
    public const string PagesHttpClientName = "suwayomi-pages";

    private static readonly TimeSpan InstalledRefetchFloor = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan InstalledTtl = TimeSpan.FromMinutes(10);
    private const string MangaFields = "id sourceId url title thumbnailUrl author description realUrl status";
    private const string ChapterFields = "id url name chapterNumber scanlator uploadDate sourceOrder realUrl";

    private sealed record InstalledSet(Uri For, HashSet<string> Ids, DateTimeOffset FetchedAt);

    private readonly SemaphoreSlim _installedGate = new(1, 1);
    private volatile InstalledSet? _installed;
    private volatile bool _legacyRefresh;
    private volatile bool _legacySourceFields;

    public async Task<SuwayomiConnection> ConnectionAsync(CancellationToken ct = default) =>
        await settings.GetAsync(ct) ?? throw new SourceErrorException("Suwayomi is not configured in Maki's settings");

    public async Task<SuwayomiAbout> AboutAsync(CancellationToken ct = default, bool anonymous = false)
    {
        var about = (await PostAsync("AboutServer", "query AboutServer { aboutServer { name version buildType } }", null, ct, anonymous))
            .GetProperty("aboutServer");
        return new SuwayomiAbout(JsonRead.Str(about, "name") ?? "Suwayomi", JsonRead.Str(about, "version") ?? "", JsonRead.Str(about, "buildType"));
    }

    public async Task<IReadOnlyList<SuwayomiSourceInfo>> ListSourcesAsync(CancellationToken ct = default, bool probe = false)
    {
        if (!_legacySourceFields)
        {
            try
            {
                return ParseSources(await PostAsync("Sources",
                    "query Sources { sources { nodes { id name lang displayName isNsfw contentWarning } } }", null, ct, skipLimit: probe));
            }
            catch (SuwayomiGraphQlException ex) when (ex.IsUndefinedField("contentWarning")) { _legacySourceFields = true; }
        }

        return ParseSources(await PostAsync("Sources",
            "query Sources { sources { nodes { id name lang displayName isNsfw } } }", null, ct, skipLimit: probe));
    }

    public async Task EnsureInstalledAsync(string sourceId, CancellationToken ct = default)
    {
        var connection = await ConnectionAsync(ct);
        var now = time.GetUtcNow();
        var known = _installed;
        if (known is not null && known.For == connection.BaseUri)
        {
            var present = known.Ids.Contains(sourceId);
            if (now - known.FetchedAt < (present ? InstalledTtl : InstalledRefetchFloor))
            {
                if (present) return;
                throw NotInstalled(sourceId);
            }
        }

        await _installedGate.WaitAsync(ct);
        try
        {
            known = _installed;
            if (known is null || known.For != connection.BaseUri || now - known.FetchedAt >= InstalledRefetchFloor)
            {
                var data = await PostAsync("InstalledSources", "query InstalledSources { sources { nodes { id } } }", null, ct);
                var ids = Nodes(data, "sources").Select(n => SuwayomiGraphQl.LongString(n, "id")).OfType<string>().ToHashSet(StringComparer.Ordinal);
                _installed = known = new InstalledSet(connection.BaseUri, ids, time.GetUtcNow());
            }
        }
        finally { _installedGate.Release(); }

        if (!known.Ids.Contains(sourceId)) throw NotInstalled(sourceId);
    }

    public async Task<IReadOnlyList<SuwayomiManga>> SearchAsync(string sourceId, string query, CancellationToken ct = default)
    {
        var data = await PostAsync("Search",
            "mutation Search($source: LongString!, $query: String!) { fetchSourceManga(input: {source: $source, type: SEARCH, page: 1, query: $query}) { mangas { " + MangaFields + " } } }",
            new { source = sourceId, query }, ct);
        return JsonRead.Arr(data.GetProperty("fetchSourceManga"), "mangas") is { } mangas
            ? [.. mangas.EnumerateArray().Select(ParseManga)]
            : throw new InvalidOperationException("Suwayomi answered Search without a manga list");
    }

    public async Task<int?> FindMangaIdAsync(string sourceId, string url, CancellationToken ct = default)
    {
        var data = await PostAsync("MangaByUrl",
            "query MangaByUrl($sourceId: LongString!, $url: String!) { mangas(condition: {sourceId: $sourceId, url: $url}) { nodes { id } } }",
            new { sourceId, url }, ct);
        return Nodes(data, "mangas").Select(n => SuwayomiGraphQl.Int(n, "id")).Cast<int?>().FirstOrDefault(id => id > 0);
    }

    public async Task<string?> MangaSourceIdAsync(int mangaId, CancellationToken ct = default)
    {
        var data = await PostAsync("MangaSource", "query MangaSource($id: Int!) { manga(id: $id) { sourceId } }", new { id = mangaId }, ct);
        return JsonRead.Obj(data, "manga") is { } m ? SuwayomiGraphQl.LongString(m, "sourceId") : null;
    }

    public async Task<SuwayomiRefresh> RefreshAsync(int mangaId, bool manga, bool chapters, CancellationToken ct = default)
    {
        if (!_legacyRefresh)
        {
            try
            {
                var data = await PostAsync("Refresh",
                    "mutation Refresh($id: Int!, $fetchManga: Boolean!, $fetchChapters: Boolean!) { fetchMangaAndChapters(input: {id: $id, fetchManga: $fetchManga, fetchChapters: $fetchChapters}) { manga { " + MangaFields + " } chapters { " + ChapterFields + " } } }",
                    new { id = mangaId, fetchManga = manga, fetchChapters = chapters }, ct);
                var payload = data.GetProperty("fetchMangaAndChapters");
                return new SuwayomiRefresh(
                    JsonRead.Obj(payload, "manga") is { } m ? ParseManga(m)
                    : manga ? throw new InvalidOperationException("Suwayomi answered Refresh without the manga")
                    : null,
                    chapters ? ParseChapters(payload) : null);
            }
            catch (SuwayomiGraphQlException ex) when (ex.IsUndefinedField("fetchMangaAndChapters")) { _legacyRefresh = true; }
        }

        SuwayomiManga? refreshedManga;
        if (manga)
        {
            var data = await PostAsync("RefreshManga",
                "mutation RefreshManga($id: Int!) { fetchManga(input: {id: $id}) { manga { " + MangaFields + " } } }", new { id = mangaId }, ct);
            refreshedManga = ParseManga(data.GetProperty("fetchManga").GetProperty("manga"));
        }
        else
        {
            // Read stored manga URL so caller can detect stale cached IDs after a DB recreate.
            var data = await PostAsync("MangaById", "query MangaById($id: Int!) { manga(id: $id) { " + MangaFields + " } }", new { id = mangaId }, ct);
            refreshedManga = JsonRead.Obj(data, "manga") is { } stored ? ParseManga(stored) : null;
        }

        IReadOnlyList<SuwayomiChapter>? refreshedChapters = chapters
            ? ParseChapters((await PostAsync("RefreshChapters",
                "mutation RefreshChapters($id: Int!) { fetchChapters(input: {mangaId: $id}) { chapters { " + ChapterFields + " } } }",
                new { id = mangaId }, ct)).GetProperty("fetchChapters"))
            : null;
        return new SuwayomiRefresh(refreshedManga, refreshedChapters);
    }

    public async Task<int?> FindChapterIdAsync(int mangaId, string url, CancellationToken ct = default)
    {
        var data = await PostAsync("ChapterByUrl",
            "query ChapterByUrl($mangaId: Int!, $url: String!) { chapters(condition: {mangaId: $mangaId, url: $url}) { nodes { id } } }",
            new { mangaId, url }, ct);
        return Nodes(data, "chapters").Select(n => SuwayomiGraphQl.Int(n, "id")).Cast<int?>().FirstOrDefault(id => id > 0);
    }

    public async Task<(IReadOnlyList<string> Pages, string? ChapterUrl)> FetchPagesAsync(int chapterId, CancellationToken ct = default)
    {
        var data = await PostAsync("Pages",
            "mutation Pages($chapterId: Int!) { fetchChapterPages(input: {chapterId: $chapterId}) { pages chapter { url } } }",
            new { chapterId }, ct);
        var payload = data.GetProperty("fetchChapterPages");
        if (JsonRead.Arr(payload, "pages") is not { } pages)
            throw new InvalidOperationException("Suwayomi answered Pages without a page list");
        var chapterUrl = JsonRead.Obj(payload, "chapter") is { } ch ? JsonRead.Str(ch, "url") : null;
        return ([.. pages.EnumerateArray().Select(p => p.GetString()).OfType<string>()], chapterUrl);
    }

    private async Task<JsonElement> PostAsync(
        string operation, string query, object? variables, CancellationToken ct, bool skipAuth = false, bool skipLimit = false) =>
        await SuwayomiGraphQl.PostAsync(httpClientFactory.CreateClient(HttpClientName), (await ConnectionAsync(ct)).GraphQlUri,
            operation, query, variables, ct, skipAuth, skipLimit);

    private static SourceErrorException NotInstalled(string sourceId) =>
        new($"The Suwayomi extension for source {sourceId} is no longer installed. Reinstall it in Suwayomi, or remove the source in Maki's Suwayomi settings.");

    private static IEnumerable<JsonElement> Nodes(JsonElement data, string field) =>
        JsonRead.Obj(data, field) is { } conn && JsonRead.Arr(conn, "nodes") is { } nodes
            ? nodes.EnumerateArray()
            : throw new InvalidOperationException($"Suwayomi answered without a {field} list");

    private static List<SuwayomiSourceInfo> ParseSources(JsonElement data) =>
        [.. Nodes(data, "sources").Select(n => new SuwayomiSourceInfo(
            SuwayomiGraphQl.LongString(n, "id") ?? "", JsonRead.Str(n, "name") ?? "",
            JsonRead.Str(n, "displayName", "name") ?? "", JsonRead.Str(n, "lang") ?? "",
            JsonRead.Str(n, "contentWarning"), JsonRead.Bool(n, "isNsfw") == true))
            .Where(s => s.Id.Length > 0)];

    private static SuwayomiManga ParseManga(JsonElement m) =>
        m.ValueKind != JsonValueKind.Object ? throw new InvalidOperationException("Suwayomi answered without the manga")
        : new SuwayomiManga(SuwayomiGraphQl.Int(m, "id"), SuwayomiGraphQl.LongString(m, "sourceId"),
            JsonRead.Str(m, "url") ?? "", JsonRead.Str(m, "title") ?? "", JsonRead.Str(m, "thumbnailUrl"),
            JsonRead.Str(m, "author"), JsonRead.Str(m, "description"), JsonRead.Str(m, "realUrl"), JsonRead.Str(m, "status"));

    private static List<SuwayomiChapter> ParseChapters(JsonElement payload) =>
        JsonRead.Arr(payload, "chapters") is { } chapters
            ? [.. chapters.EnumerateArray().Select(c => new SuwayomiChapter(
                SuwayomiGraphQl.Int(c, "id"), JsonRead.Str(c, "url") ?? "", JsonRead.Str(c, "name") ?? "",
                c.TryGetProperty("chapterNumber", out var n) && n.ValueKind == JsonValueKind.Number ? MihonFloat.Narrow((float)n.GetDouble()) : -1,
                JsonRead.Str(c, "scanlator"), SuwayomiGraphQl.Long(c, "uploadDate"), SuwayomiGraphQl.Int(c, "sourceOrder"), JsonRead.Str(c, "realUrl")))]
            : throw new InvalidOperationException("Suwayomi answered without a chapter list");
}
