namespace Maki.Core.Download;

public static class GhostChapter {
    public const int MinPages = 5;
    public const int MinPagesSoleSource = 3;
    public const int MinFailures = 3;
    public const int MaxFailures = 8;
    public static int FailuresNeeded(int pageCount) => Math.Clamp(pageCount / 2, MinFailures, MaxFailures);
    public static int MinPagesFor(bool soleSource) => soleSource ? MinPagesSoleSource : MinPages;
    public static bool IsEligibleStatus(int status) => status is >= 400 and < 500 and not 404 and not 408 and not 429;
    public static bool Matches(int pagesOk, int pageCount, IReadOnlyCollection<PageFailure> failures, bool soleSource) {
        if (pagesOk != 0 || pageCount < MinPagesFor(soleSource) || failures.Count < FailuresNeeded(pageCount)) return false;
        var first = failures.First();
        return IsCandidate(first) && failures.All(f => f == first);
    }

    internal static bool IsCandidate(PageFailure failure) => IsEligibleStatus(failure.Status) && failure.BodySize is not null;
}

public readonly record struct PageFailure(int Status, long? BodySize);
public sealed record GhostChapterCheck(bool SoleSource);

public sealed class GhostChapterException(PageFailure signature, int failedPages, int pageCount, Exception inner)
    : Exception($"HTTP {signature.Status}, {signature.BodySize} B, {failedPages}/{pageCount}", inner) {
    public PageFailure Signature { get; } = signature;
}

public sealed class GhostProbeBudget(TimeProvider time, int requestsPerWindow = GhostProbeBudget.RequestsPerWindow, TimeSpan? window = null) {
    public const int RequestsPerWindow = 5 * GhostChapter.MaxFailures;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);
    private readonly TimeSpan _window = window ?? Window;
    private readonly Dictionary<string, (DateTimeOffset Start, int Used)> _spent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();
    public bool TryTake(string sourceName) {
        var now = time.GetUtcNow();
        lock (_lock) {
            if (!_spent.TryGetValue(sourceName, out var entry) || now - entry.Start >= _window) entry = (now, 0);
            if (entry.Used >= requestsPerWindow) {
                _spent[sourceName] = entry;
                return false;
            }
            _spent[sourceName] = (entry.Start, entry.Used + 1);
            return true;
        }
    }
}
