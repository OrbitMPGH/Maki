namespace Maki.Core.Sources;

public interface ISource {
    string Name { get; }
    string DisplayName { get; }
    string BaseUrl { get; }
    SourceCapabilities Capabilities { get; }
    SourceKind Kind => SourceKind.Aggregator;

    bool ReleaseDatesAreReliable => true;
    SourceContent Content => SourceContent.Manga;
    SourceRating Rating => SourceRating.General;
    IReadOnlyList<string> SupportedLanguages => ["en"];
    Task<IReadOnlyList<SourceSeriesResult>> SearchAsync(string title, CancellationToken ct = default);
    Task<SourceSeriesDetail> GetSeriesAsync(string sourceSeriesId, CancellationToken ct = default);

    Task<IReadOnlyList<SourceChapter>> ListChaptersAsync(string sourceSeriesId, string? languageFilter = null, CancellationToken ct = default);

    Task<ChapterPages> GetPagesAsync(SourceChapter chapter, CancellationToken ct = default);
    string? ResolveSeriesIdFromUrl(Uri url) => null;
    ValueTask<string?> ResolveSeriesIdFromUrlAsync(Uri url, CancellationToken ct = default) =>
        ValueTask.FromResult(ResolveSeriesIdFromUrl(url));

    IReadOnlyList<string> CoverHosts => [];

    Task<IReadOnlyDictionary<string, string>?> GetExternalIdsAsync(string sourceSeriesId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>?>(null);
}

public static class SourceUrl {
    public static string? PathTail(Uri url, string baseUrl, string marker, bool firstSegmentOnly = false) {
        var baseHost = new Uri(baseUrl).Host;
        if (!url.Host.Equals(baseHost, OrdinalIgnoreCase) &&
            !url.Host.Equals($"www.{baseHost}", OrdinalIgnoreCase) &&
            !baseHost.Equals($"www.{url.Host}", OrdinalIgnoreCase))
            return null;
        var index = url.AbsolutePath.IndexOf(marker, OrdinalIgnoreCase);
        if (index < 0) return null;
        var tail = url.AbsolutePath[(index + marker.Length)..].Trim('/');
        return tail.Length == 0 ? null : firstSegmentOnly ? tail.Split('/')[0] : tail;
    }
}

public enum SourceKind { Official, Scanlator, Aggregator }
[Flags]
public enum SourceContent { None = 0, Manga = 1, Manhwa = 2, Manhua = 4, Webtoon = 8, Doujinshi = 16 }
public enum SourceRating { General, Mature, Adult }
[Flags]
public enum SourceCapabilities {
    None = 0, NeedsFlareSolverr = 1, SupportsLanguageFilter = 2, NeedsBrowser = 4, FreeWindowListing = 8, ListsLockedChapters = 16}
public record SourceSeriesResult(
    string SourceSeriesId, string Title, string Url, string? CoverUrl = null, string? Description = null,
    IReadOnlyDictionary<string, string>? ExternalIds = null, bool UserGenerated = false, string? Author = null,
    string? Language = null);

public record SourceSeriesDetail(string SourceSeriesId, string Title, string Url, string? CoverUrl = null, string? Description = null, string? Status = null);

public record SourceChapter(
    string SourceName, string SourceSeriesId, string SourceChapterId, string? NumberRaw, decimal? Number, int? Volume,
    string? Title, string Language, DateTime? ReleaseDate, string? Url = null, string? Group = null, bool Locked = false,
    int? PageCount = null, DateTimeOffset? UnlockAt = null);

public sealed record ChapterPages(IReadOnlyList<PageRequest> Pages) : IDisposable {
    Action? _onDispose;
    public ChapterPages(IReadOnlyList<PageRequest> Pages, Action? onDispose) : this(Pages) => _onDispose = onDispose;
    public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
}

public record PageRequest(
    string Url, IReadOnlyDictionary<string, string>? Headers = null, string? XorKeyHex = null, byte[]? Data = null,
    Func<CancellationToken, Task<byte[]>>? Fetch = null, bool SkipCooldown = false);
