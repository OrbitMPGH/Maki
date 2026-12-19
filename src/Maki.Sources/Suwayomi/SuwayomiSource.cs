namespace Maki.Sources.Suwayomi;

public sealed partial class SuwayomiSource(
    SuwayomiStoredSource stored, Uri baseUri, SuwayomiClient client, SuwayomiMangaIdCache cache) : ISource, IPageClientSource
{
    public const string NamePrefix = "suwayomi-";
    public const string ThumbnailPrefix = "/api/v1/suwayomi/thumbnail/";

    public string SourceId { get; } = stored.Id;
    public string Name { get; } = NamePrefix + stored.Id;
    public string DisplayName { get; } = string.IsNullOrWhiteSpace(stored.DisplayName) ? stored.Name : stored.DisplayName;
    public bool ReleaseDatesAreReliable => false;
    public string SiteName { get; } = string.IsNullOrWhiteSpace(stored.Name) ? stored.DisplayName : stored.Name;
    public string Lang { get; } = stored.Lang;
    public bool MixedLanguage { get; } = SuwayomiStoredSource.IsMixedLanguage(stored.Lang);
    public string? ChapterLanguage { get; } = stored.EffectiveChapterLanguage;
    public bool NeedsSetup => ChapterLanguage is null;
    public bool Missing { get; } = stored.Missing;
    public string BaseUrl { get; } = baseUri.GetLeftPart(UriPartial.Authority) + baseUri.AbsolutePath.TrimEnd('/');
    public SourceCapabilities Capabilities => SourceCapabilities.None;
    public SourceRating Rating { get; } = stored.ContentWarning?.ToUpperInvariant() switch
    {
        "NSFW" => SourceRating.Adult,
        "MIXED" => SourceRating.Mature,
        null when stored.IsNsfw => SourceRating.Adult,
        _ => SourceRating.General
    };
    public IReadOnlyList<string> SupportedLanguages { get; } = stored.EffectiveChapterLanguage is { } language ? [language] : [];
    public string PageHttpClientName => SuwayomiClient.PagesHttpClientName;

    public bool IsPageUrlAllowed(Uri url) =>
        url.IsAbsoluteUri &&
        string.Equals(url.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(url.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase) &&
        url.Port == baseUri.Port;

    public static string ThumbnailPath(string sourceId, int mangaId) =>
        $"{ThumbnailPrefix}{sourceId}/{mangaId.ToString(CultureInfo.InvariantCulture)}";

    public static bool IsThumbnailPath(string url) => ThumbnailPattern().IsMatch(url);

    [GeneratedRegex(@"^/api/v1/suwayomi/thumbnail/\d{1,20}/\d{1,10}$")]
    private static partial Regex ThumbnailPattern();

    public async Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        await client.EnsureInstalledAsync(SourceId, ct);
        var connection = await client.ConnectionAsync(ct);
        var results = await client.SearchAsync(SourceId, title, ct);
        foreach (var m in results.Where(m => m.Id > 0)) cache.SetOwner(connection.BaseUri, m.Id, SourceId);
        return [.. results.Where(m => m.Url.Length > 0)
            .Select(m => new SourceSeriesResult(m.Url, m.Title, SeriesUrl(m), CoverUrl(m), m.Description, Author: m.Author))];
    }

    public async Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        await client.EnsureInstalledAsync(SourceId, ct);
        var connection = await client.ConnectionAsync(ct);
        var (_, refresh) = await RefreshAsync(connection, sourceSeriesId, manga: true, chapters: false, ct);
        var manga = refresh.Manga!;
        cache.SetOwner(connection.BaseUri, manga.Id, SourceId);
        return new SourceSeriesDetail(sourceSeriesId, manga.Title, SeriesUrl(manga), CoverUrl(manga), manga.Description, manga.Status?.ToLowerInvariant());
    }

    public async Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        var language = ChapterLanguage ?? throw new SourceErrorException(
            $"{DisplayName} publishes several languages. Choose the one to file its chapters under in Manage sources.");
        await client.EnsureInstalledAsync(SourceId, ct);
        var connection = await client.ConnectionAsync(ct);
        var (mangaId, refresh) = await RefreshAsync(connection, sourceSeriesId, manga: false, chapters: true, ct);
        var chapters = refresh.Chapters!.Where(c => c.Url.Length > 0 && ChapterAccessReader.Of(c.Name) == ChapterAccess.Free).ToList();
        foreach (var c in chapters) cache.SetChapter(connection.BaseUri, mangaId, c.Url, c.Id);

        return SourceChapterList.Normalize(chapters, c => ToSourceChapter(c, sourceSeriesId, language),
            group => group.OrderByDescending(c => c.UploadDate).ThenBy(c => c.SourceOrder).First());
    }

    public async Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default)
    {
        await client.EnsureInstalledAsync(SourceId, ct);
        var connection = await client.ConnectionAsync(ct);
        var mangaWasCached = cache.Manga(connection.BaseUri, SourceId, chapter.SourceSeriesId) is not null;
        var mangaId = await MangaIdAsync(connection, chapter.SourceSeriesId, fresh: false, ct);
        var cachedChapterId = cache.Chapter(connection.BaseUri, mangaId, chapter.SourceChapterId);
        var chapterId = await ChapterIdAsync(connection, mangaId, chapter.SourceChapterId, ct);

        if (chapterId is null && mangaWasCached)
        {
            mangaId = await MangaIdAsync(connection, chapter.SourceSeriesId, fresh: true, ct);
            cachedChapterId = null;
            chapterId = await ChapterIdAsync(connection, mangaId, chapter.SourceChapterId, ct);
        }

        if (chapterId is null)
        {
            var (refreshedId, refresh) = await RefreshAsync(connection, chapter.SourceSeriesId, manga: false, chapters: true, ct);
            mangaId = refreshedId;
            cachedChapterId = null;
            foreach (var listed in refresh.Chapters!) cache.SetChapter(connection.BaseUri, mangaId, listed.Url, listed.Id);
            chapterId = refresh.Chapters!.FirstOrDefault(c => c.Url == chapter.SourceChapterId)?.Id;
        }

        if (chapterId is not { } id) throw NotListed(chapter);

        IReadOnlyList<string> pages;
        string? pagesFor;
        try { (pages, pagesFor) = await PagesAsync(id, ct); }
        catch (SuwayomiGraphQlException) when (cachedChapterId == id)
        {
            var current = await ReResolveChapterAsync();
            if (current == id) throw;
            (pages, pagesFor) = await PagesAsync(current, ct);
        }

        if (pagesFor is not null && pagesFor != chapter.SourceChapterId)
        {
            (pages, pagesFor) = await PagesAsync(await ReResolveChapterAsync(), ct);
            if (pagesFor is not null && pagesFor != chapter.SourceChapterId)
                throw new InvalidOperationException($"Suwayomi returned the pages of '{pagesFor}' for '{chapter.SourceChapterId}'");
        }

        async Task<int> ReResolveChapterAsync()
        {
            cache.ForgetChapter(connection.BaseUri, mangaId, chapter.SourceChapterId);
            var current = await client.FindChapterIdAsync(mangaId, chapter.SourceChapterId, ct) ?? throw NotListed(chapter);
            cache.SetChapter(connection.BaseUri, mangaId, chapter.SourceChapterId, current);
            return current;
        }

        return new ChapterPages([.. pages.Select(p => new PageRequest(connection.Resolve(p).ToString()))]);
    }

    private async Task<(int MangaId, SuwayomiRefresh Refresh)> RefreshAsync(
        SuwayomiConnection connection, string url, bool manga, bool chapters, CancellationToken ct)
    {
        var cachedId = cache.Manga(connection.BaseUri, SourceId, url);
        var mangaId = await MangaIdAsync(connection, url, fresh: false, ct);
        SuwayomiRefresh refresh;
        try { refresh = await client.RefreshAsync(mangaId, manga, chapters, ct); }
        catch (SuwayomiGraphQlException) when (cachedId == mangaId)
        {
            var resolved = await MangaIdAsync(connection, url, fresh: true, ct);
            if (resolved == mangaId) throw;
            mangaId = resolved;
            refresh = await client.RefreshAsync(mangaId, manga, chapters, ct);
        }

        if (refresh.Manga is null || refresh.Manga.Url == url) return (mangaId, refresh);
        mangaId = await MangaIdAsync(connection, url, fresh: true, ct);
        refresh = await client.RefreshAsync(mangaId, manga, chapters, ct);
        return refresh.Manga is null || refresh.Manga.Url == url
            ? (mangaId, refresh)
            : throw new InvalidOperationException($"Suwayomi returned '{refresh.Manga.Url}' for '{url}'");
    }

    private async Task<int> MangaIdAsync(SuwayomiConnection connection, string url, bool fresh, CancellationToken ct)
    {
        if (fresh) cache.ForgetManga(connection.BaseUri, SourceId, url);
        else if (cache.Manga(connection.BaseUri, SourceId, url) is { } cached) return cached;

        var id = await client.FindMangaIdAsync(SourceId, url, ct)
            ?? throw new SourceErrorException(
                $"Suwayomi has no record of '{url}' on {DisplayName}. Search for the title once in Suwayomi so it is added again; the next sync finds it by its URL.");
        cache.SetManga(connection.BaseUri, SourceId, url, id);
        return id;
    }

    private async Task<int?> ChapterIdAsync(SuwayomiConnection connection, int mangaId, string url, CancellationToken ct)
    {
        if (cache.Chapter(connection.BaseUri, mangaId, url) is { } cached) return cached;
        var id = await client.FindChapterIdAsync(mangaId, url, ct);
        if (id is { } found) cache.SetChapter(connection.BaseUri, mangaId, url, found);
        return id;
    }

    private async Task<(IReadOnlyList<string> Pages, string? PagesFor)> PagesAsync(int chapterId, CancellationToken ct)
    {
        try { return await client.FetchPagesAsync(chapterId, ct); }
        catch (SuwayomiGraphQlException ex) when (ex.Message.Contains("log in via webview", StringComparison.OrdinalIgnoreCase) || PurchaseNotice().IsMatch(ex.Message))
        {
            throw new ChapterRequiresPurchaseException(ex.Message);
        }
    }

    [GeneratedRegex(@"\bpurchase\b[^.]*\b(?:chapter|volume|episode)\b|\b(?:chapter|volume|episode)\b[^.]*\bpurchase\b", RegexOptions.IgnoreCase)]
    private static partial Regex PurchaseNotice();

    private SourceChapter ToSourceChapter(SuwayomiChapter chapter, string seriesUrl, string language)
    {
        var parsed = ChapterNumberParser.Parse(chapter.Name);
        var number = chapter.ChapterNumber < 0
            ? parsed.NumberWithPart
            : (decimal)chapter.ChapterNumber is var n && parsed.Part is not null && parsed.Number == n ? parsed.NumberWithPart : n;
        return new SourceChapter(Name, seriesUrl, chapter.Url, chapter.Name, number, parsed.Volume, TitleOf(chapter.Name), language,
            chapter.UploadDate > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(chapter.UploadDate).UtcDateTime : null,
            chapter.RealUrl, SourceHelp.NonEmpty(chapter.Scanlator));
    }

    internal static string? TitleOf(string name) => NamedChapter().Match(name) is { Success: true } m ? m.Groups[1].Value.Trim() : null;

    [GeneratedRegex(@"^\s*(?:vol(?:ume)?\.?\s*\d+\s*)?(?:ch(?:apter)?\.?\s*\d+(?:\.\d+)?)\s*[-:]\s*(.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex NamedChapter();

    private string? CoverUrl(SuwayomiManga manga) =>
        string.IsNullOrEmpty(manga.ThumbnailUrl) || manga.Id <= 0 ? null : ThumbnailPath(SourceId, manga.Id);

    // Never expose the admin's LAN Suwayomi web UI URL as a series link.
    private static string SeriesUrl(SuwayomiManga manga) => !string.IsNullOrWhiteSpace(manga.RealUrl) ? manga.RealUrl : string.Empty;

    private static HttpRequestException NotListed(SourceChapter chapter) =>
        new($"Suwayomi does not list chapter '{chapter.SourceChapterId}'", null, HttpStatusCode.NotFound);
}
