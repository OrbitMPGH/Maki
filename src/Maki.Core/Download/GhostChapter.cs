namespace Maki.Core.Download;

/// <summary>
/// A chapter a source lists but cannot serve: every page tried answers with the same 4xx error page.
/// MangaFire's "chapter 0" placeholders return an identical 5051-byte 403 for every page. Retrying such a
/// chapter on the same source only repeats it, so it fails over at once like a 404.
/// Ported from <c>_is_ghost_chapter_signature</c> in zzyil/AIO-Webtoon-Downloader (GPLv3).
/// </summary>
public static class GhostChapter
{
    /// <summary>Smaller chapters are left alone: a one or two page placeholder can be real.</summary>
    public const int MinPages = 5;

    /// <summary>The page floor when no other source lists the chapter, which is evidence of its own.</summary>
    public const int MinPagesSoleSource = 3;

    public const int MinFailures = 3;

    /// <summary>
    /// AIO asks for half the chapter, but it fetches every page anyway. Here each failure past the first
    /// pass is a request made only to tell, so the count stops growing at this many identical answers.
    /// </summary>
    public const int MaxFailures = 8;

    /// <summary>Failed pages needed: half the chapter, at least <see cref="MinFailures"/> and at most <see cref="MaxFailures"/>.</summary>
    public static int FailuresNeeded(int pageCount) => Math.Clamp(pageCount / 2, MinFailures, MaxFailures);

    public static int MinPagesFor(bool soleSource) => soleSource ? MinPagesSoleSource : MinPages;

    /// <summary>
    /// A status a placeholder can answer with. A 404 has its own failover, 408 is a timeout and 429 a
    /// rate limit, and a 5xx is a host that is down; none of them say the chapter is missing.
    /// </summary>
    public static bool IsEligibleStatus(int status) => status is >= 400 and < 500 and not 404 and not 408 and not 429;

    /// <summary>
    /// True when no page arrived, enough pages failed, and every failure is one eligible status with one
    /// known body size.
    /// </summary>
    public static bool Matches(int pagesOk, int pageCount, IReadOnlyCollection<PageFailure> failures, bool soleSource)
    {
        if (pagesOk != 0 || pageCount < MinPagesFor(soleSource) || failures.Count < FailuresNeeded(pageCount))
        {
            return false;
        }

        var first = failures.First();
        return IsCandidate(first) && failures.All(f => f == first);
    }

    internal static bool IsCandidate(PageFailure failure) => IsEligibleStatus(failure.Status) && failure.BodySize is not null;
}

/// <summary>An error answer to one page request: its status and the length of its body (null when unknown or not read).</summary>
public readonly record struct PageFailure(int Status, long? BodySize);

/// <summary>Asks <see cref="PageDownloader"/> to check a failing chapter for the <see cref="GhostChapter"/> shape.</summary>
/// <param name="SoleSource">No other enabled source, apart from ones this download already left, lists the chapter.</param>
public sealed record GhostChapterCheck(bool SoleSource);

/// <summary>Every page tried answered with the same 4xx error page (<see cref="GhostChapter"/>).</summary>
public sealed class GhostChapterException(PageFailure signature, int failedPages, int pageCount, Exception inner)
    : Exception($"HTTP {signature.Status}, {signature.BodySize} B, {failedPages}/{pageCount}", inner)
{
    public PageFailure Signature { get; } = signature;
}

/// <summary>
/// How many extra page requests the ghost check may make per source. A source that blocks every image
/// (a Cloudflare 1020 page, a hotlink block) answers every page of every chapter with the same 4xx, so
/// each failing chapter would be probed in turn. Once a source has spent its budget, its chapters fail
/// the old way until the window passes.
/// </summary>
public sealed class GhostProbeBudget(TimeProvider time, int requestsPerWindow = GhostProbeBudget.RequestsPerWindow, TimeSpan? window = null)
{
    /// <summary>Five chapters' worth of full probes.</summary>
    public const int RequestsPerWindow = 5 * GhostChapter.MaxFailures;

    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly TimeSpan _window = window ?? Window;
    private readonly Dictionary<string, (DateTimeOffset Start, int Used)> _spent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    /// <summary>Takes one request from the source's budget, or false when it is spent for this window.</summary>
    public bool TryTake(string sourceName)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            if (!_spent.TryGetValue(sourceName, out var entry) || now - entry.Start >= _window)
            {
                entry = (now, 0);
            }

            if (entry.Used >= requestsPerWindow)
            {
                _spent[sourceName] = entry;
                return false;
            }

            _spent[sourceName] = (entry.Start, entry.Used + 1);
            return true;
        }
    }
}
