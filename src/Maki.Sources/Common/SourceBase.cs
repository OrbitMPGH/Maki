namespace Maki.Sources.Common;

public abstract class SourceBase : ISource {
    public abstract string Name { get; }
    public abstract string DisplayName { get; }
    public abstract string BaseUrl { get; }
    public virtual SourceCapabilities Capabilities => SourceCapabilities.None;
    public virtual SourceKind Kind => SourceKind.Aggregator;
    public virtual bool ReleaseDatesAreReliable => true;
    public virtual SourceContent Content => SourceContent.Manga;
    public virtual SourceRating Rating => SourceRating.General;
    public virtual IReadOnlyList<string> SupportedLanguages => ["en"];
    public virtual IReadOnlyList<string> CoverHosts => [];

    public virtual string? ResolveSeriesIdFromUrl(Uri url) => null;
    public virtual ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default) =>
        ValueTask.FromResult(ResolveSeriesIdFromUrl(url));
    public virtual Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>?>(null);

    public abstract Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default);
    public abstract Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default);
    public abstract Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default);
    public abstract Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default);

    protected string? PathTail(Uri url, string marker, bool firstSegmentOnly = false) =>
        SourceUrl.PathTail(url, BaseUrl, marker, firstSegmentOnly);

    protected string? SingleSegmentTail(Uri url, string marker) =>
        PathTail(url, marker) is { } tail && !tail.Contains('/') ? tail : null;

    protected Uri? ResolveHref(string? href, bool requireSiteHost = true) =>
        UrlText.ResolveHref(BaseUrl, href, requireSiteHost);

    protected SourceChapter MakeChapter(
        string seriesId, string chapterId, string? raw, decimal? number = null, int? volume = null,
        string? title = null, string? lang = null, DateTime? releaseDate = null, string? url = null,
        string? group = null, bool locked = false, int? pageCount = null, DateTimeOffset? unlockAt = null) =>
        new(Name, seriesId, chapterId, raw, number, volume, title, lang ?? SupportedLanguages[0], releaseDate, url, group, locked, pageCount, unlockAt);

    protected SourceChapter ParsedChapter(
        string seriesId, string chapterId, string label, string? slug = null, string? volumeRaw = null,
        string? lang = null, DateTime? releaseDate = null, string? url = null, string? group = null, bool locked = false) {
        var parsed = ChapterNumberParser.Parse(label, volumeRaw);
        var title = parsed.Number is null && label.Length > 0 ? label : null;
        if (slug is not null) parsed = parsed.OrSlugNumber(slug);
        return MakeChapter(seriesId, chapterId, label, parsed.Number, parsed.Volume, title, lang, releaseDate, url, group, locked);
    }

    protected ChapterPages PagesOrThrow(
        IEnumerable<string> urls, string chapterId, bool referer = true, bool locked = false, string? refererUrl = null) {
        var list = urls as IReadOnlyList<string> ?? urls.ToList();
        if (list.Count == 0)
            throw locked
                ? new ChapterLockedException($"{DisplayName} chapter {chapterId} has no pages")
                : new InvalidOperationException($"No page images found for {DisplayName} chapter {chapterId}");
        return referer ? SourceHelp.RefererPages(list, refererUrl ?? BaseUrl) : new ChapterPages(list.Select(u => new PageRequest(u)).ToList());
    }

    protected static List<SourceChapter> Normalize(IEnumerable<SourceChapter> chapters) =>
        SourceChapterList.Normalize(chapters);
}

public abstract class HttpSourceBase(IHttpClientFactory httpClientFactory, string clientName) : SourceBase {
    protected HttpClient Client => httpClientFactory.CreateClient(clientName);
    protected HttpClient CreateClient(string name) => httpClientFactory.CreateClient(name);
    protected async Task<IDocument> GetHtmlAsync(string path, CancellationToken ct) =>
        await SourceHelp.ParseHtmlAsync(await Client.GetStringAsync(path, ct), ct);
    protected Task<JsonElement> GetJsonAsync(string path, CancellationToken ct) =>
        JsonRead.GetAsync(Client, path, ct);
}

public abstract class FetcherSourceBase(IHtmlFetcher htmlFetcher, string key) : SourceBase {
    protected IHtmlFetcher Fetcher { get; } = htmlFetcher.For(key);
    protected async Task<IDocument> GetHtmlAsync(string url, CancellationToken ct) =>
        await SourceHelp.ParseHtmlAsync(await Fetcher.GetHtmlAsync(url, ct), ct);
    protected async Task<JsonElement> GetJsonAsync(string url, CancellationToken ct) =>
        JsonRead.Parse(await PreUnwrap.UnwrapAsync(await Fetcher.GetHtmlAsync(url, ct), url, ct));
}
