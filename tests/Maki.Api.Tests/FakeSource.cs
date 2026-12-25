using Maki.Core.Sources;

namespace Maki.Api.Tests;

/// <summary>A canned <see cref="ISource"/> — search hits and chapter lists are injected per test.</summary>
internal sealed class FakeSource : ISource, INextReleaseSource, IChapterVolumeSource, IPublisherNumberingSource,
    IWebReleaseSource
{
    public required string Name { get; init; }
    public string DisplayName => Name;
    public string BaseUrl => $"https://{Name}.test";
    public SourceCapabilities Capabilities { get; init; } = SourceCapabilities.None;
    public SourceKind Kind { get; init; } = SourceKind.Aggregator;
    public bool ReleaseDatesAreReliable { get; init; } = true;
    public bool ReplacesUploadsInPlace { get; init; }

    /// <summary>Which chapter ids are the publisher's web copies; unset means none.</summary>
    public Func<string, bool>? OnIsWebRelease { get; init; }

    public bool IsWebRelease(string sourceChapterId) => OnIsWebRelease?.Invoke(sourceChapterId) ?? false;

    /// <summary>What the source announces as its next release; null announces none.</summary>
    public DateTime? NextRelease { get; set; }

    public DateTime? AnnouncedNextRelease(string sourceSeriesId) => NextRelease;

    /// <summary>The publisher's chapter numbers the listing shows; null shows none.</summary>
    public IReadOnlyList<decimal>? Publisher { get; set; }

    public IReadOnlyList<decimal>? PublisherNumbers(string sourceSeriesId) => Publisher;

    public IReadOnlyList<string> SupportedLanguages { get; init; } = ["en"];

    /// <summary>Chapter number to volume by source series id; unset answers with no volume data.</summary>
    public Func<string, IReadOnlyDictionary<decimal, int>>? OnChapterVolumes { get; init; }

    public Task<IReadOnlyDictionary<decimal, int>> GetChapterVolumesAsync(string sourceSeriesId, CancellationToken ct = default) =>
        Task.FromResult(OnChapterVolumes?.Invoke(sourceSeriesId) ?? new Dictionary<decimal, int>());

    public Func<string, IReadOnlyList<SourceSeriesResult>>? OnSearch { get; init; }

    /// <summary>
    /// Search that can take its time — for tests that need one source's search still open while
    /// another one runs. Wins over <see cref="OnSearch"/> when both are set.
    /// </summary>
    public Func<string, CancellationToken, Task<IReadOnlyList<SourceSeriesResult>>>? OnSearchAsync { get; init; }
    public Func<string, IReadOnlyList<SourceChapter>>? OnListChapters { get; init; }

    /// <summary>Cross-site ids per source series id, as a source that publishes them would answer.</summary>
    public Func<string, IReadOnlyDictionary<string, string>?>? OnExternalIds { get; init; }

    /// <summary>Series detail by source series id; unset means the id resolves to nothing.</summary>
    public Func<string, SourceSeriesDetail>? OnGetSeries { get; init; }

    /// <summary>Series id a pasted URL resolves to; unset means no URL is recognised.</summary>
    public Func<Uri, string?>? OnResolveUrl { get; init; }

    public string? ResolveSeriesIdFromUrl(Uri url) => OnResolveUrl?.Invoke(url);

    /// <summary>How two spellings of one id are made comparable; unset compares ids as they are.</summary>
    public Func<string, string>? OnCanonical { get; init; }

    public string CanonicalSeriesId(string sourceSeriesId) => OnCanonical?.Invoke(sourceSeriesId) ?? sourceSeriesId;

    /// <summary>Whether discovery treats a search here as costly; unset reads as cheap.</summary>
    public bool Costly { get; init; }

    public bool SearchIsCostly => Costly;

    /// <summary>When set, <see cref="ListChaptersAsync"/> throws this instead of returning.</summary>
    public Exception? ListThrows { get; init; }

    // Interlocked, not ++: SourceMatchService searches the sources in parallel, so these are
    // incremented from tasks that can be running on different threads at the same time.
    private int _searchCalls;
    private int _listCalls;
    private int _externalIdCalls;
    private int _getSeriesCalls;

    public int SearchCalls => Volatile.Read(ref _searchCalls);
    public int ListCalls => Volatile.Read(ref _listCalls);
    public int ExternalIdCalls => Volatile.Read(ref _externalIdCalls);
    public int GetSeriesCalls => Volatile.Read(ref _getSeriesCalls);

    public Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _searchCalls);
        return OnSearchAsync is not null
            ? OnSearchAsync(title, ct)
            : Task.FromResult(OnSearch?.Invoke(title) ?? []);
    }

    public Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(
        string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _listCalls);
        if (ListThrows is not null)
        {
            throw ListThrows;
        }

        return Task.FromResult(OnListChapters?.Invoke(sourceSeriesId) ?? []);
    }

    public Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(
        string sourceSeriesId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _externalIdCalls);
        if (OnExternalIds is null)
        {
            return Task.FromResult<IReadOnlyDictionary<string, string>?>(null);
        }

        return Task.FromResult(OnExternalIds(sourceSeriesId));
    }

    public Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _getSeriesCalls);
        if (OnGetSeries is null)
        {
            throw new NotSupportedException();
        }

        return Task.FromResult(OnGetSeries(sourceSeriesId));
    }

    /// <summary>Page list per chapter; unset means the source cannot serve pages.</summary>
    public Func<SourceChapter, ChapterPages>? OnGetPages { get; init; }

    public Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default) =>
        OnGetPages is null ? throw new NotSupportedException() : Task.FromResult(OnGetPages(chapter));

    /// <summary>Builds a chapter for this source with the common fields defaulted.</summary>
    public SourceChapter Chapter(
        decimal? number, int? volume = null, string? title = null,
        string language = "en", DateTime? releaseDate = null) =>
        new(
            SourceName: Name,
            SourceSeriesId: "series",
            SourceChapterId: $"{number?.ToString() ?? title}-{language}",
            NumberRaw: number?.ToString(),
            Number: number,
            Volume: volume,
            Title: title,
            Language: language,
            ReleaseDate: releaseDate);
}
