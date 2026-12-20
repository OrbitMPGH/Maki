namespace Maki.Api.Tests;
internal sealed class FakeSource : ISource, INextReleaseSource, IChapterVolumeSource, IPublisherNumberingSource {
    public required string Name { get; init; }
    public string DisplayName => Name;
    public string BaseUrl => $"https://{Name}.test";
    public SourceCapabilities Capabilities { get; init; } = SourceCapabilities.None;
    public SourceKind Kind { get; init; } = SourceKind.Aggregator;
    public bool ReleaseDatesAreReliable { get; init; } = true;
    public DateTime? NextRelease { get; set; }
    public DateTime? AnnouncedNextRelease(string sourceSeriesId) => NextRelease;
    public IReadOnlyList<decimal>? Publisher { get; set; }
    public IReadOnlyList<decimal>? PublisherNumbers(string sourceSeriesId) => Publisher;
    public IReadOnlyList<string> SupportedLanguages { get; init; } = ["en"];
    public Func<string, IReadOnlyDictionary<decimal, int>>? OnChapterVolumes { get; init; }
    public Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, CancellationToken ct = default) => Task.FromResult(OnChapterVolumes?.Invoke(sourceSeriesId) ?? new Dictionary<decimal, int>());
    public Func<string, IReadOnlyList<SourceSeriesResult>>? OnSearch { get; init; }
    public Func<string, CancellationToken, Task<IReadOnlyList<SourceSeriesResult>>>? OnSearchAsync { get; init; }
    public Func<string, IReadOnlyList<SourceChapter>>? OnListChapters { get; init; }
    public Func<string, IReadOnlyDictionary<string, string>?>? OnExternalIds { get; init; }
    public Func<string, SourceSeriesDetail>? OnGetSeries { get; init; }
    public Func<Uri, string?>? OnResolveUrl { get; init; }
    public string? ResolveSeriesIdFromUrl(Uri url) => OnResolveUrl?.Invoke(url);
    public Exception? ListThrows { get; init; }
    private int _searchCalls;
    private int _listCalls;
    private int _externalIdCalls;
    private int _getSeriesCalls;
    public int SearchCalls => Volatile.Read(ref _searchCalls);
    public int ListCalls => Volatile.Read(ref _listCalls);
    public int ExternalIdCalls => Volatile.Read(ref _externalIdCalls);
    public int GetSeriesCalls => Volatile.Read(ref _getSeriesCalls);
    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default) { Interlocked.Increment(ref _searchCalls); return OnSearchAsync is not null ? OnSearchAsync(title, ct) : Task.FromResult(OnSearch?.Invoke(title) ?? []); }
    public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default) {
        Interlocked.Increment(ref _listCalls);
        if (ListThrows is not null) { throw ListThrows; }
        return Task.FromResult(OnListChapters?.Invoke(sourceSeriesId) ?? []);
    }
    public Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default) {
        Interlocked.Increment(ref _externalIdCalls);
        if (OnExternalIds is null) { return Task.FromResult<IReadOnlyDictionary<string, string>?>(null); }
        return Task.FromResult(OnExternalIds(sourceSeriesId));
    }
    public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default) {
        Interlocked.Increment(ref _getSeriesCalls);
        if (OnGetSeries is null) { throw new NotSupportedException(); }
        return Task.FromResult(OnGetSeries(sourceSeriesId));
    }
    public Func<SourceChapter, ChapterPages>? OnGetPages { get; init; }
    public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) => OnGetPages is null ? throw new NotSupportedException() : Task.FromResult(OnGetPages(chapter));
    public SourceChapter Chapter(decimal? number, int? volume = null, string? title = null, string language = "en", DateTime? releaseDate = null) =>
        new(SourceName: Name, SourceSeriesId: "series", SourceChapterId: $"{number?.ToString() ?? title}-{language}", NumberRaw: number?.ToString(), Number: number, Volume: volume, Title: title, Language: language, ReleaseDate: releaseDate);
}
