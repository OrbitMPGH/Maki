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

    /// <summary>Failed pages needed: half the chapter, and never fewer than <see cref="MinFailures"/>.</summary>
    public static int FailuresNeeded(int pageCount) => Math.Max(MinFailures, pageCount / 2);

    public static int MinPagesFor(bool soleSource) => soleSource ? MinPagesSoleSource : MinPages;

    /// <summary>
    /// True when no page arrived, enough pages failed, and every failure is one 4xx status with one body
    /// size. A 5xx, a timeout or an unknown body size never matches, so a host that is down is not
    /// mistaken for a chapter that is missing.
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

    internal static bool IsCandidate(PageFailure failure) =>
        failure.Status is >= 400 and < 500 && failure.BodySize is not null;
}

/// <summary>An error answer to one page request: its status and the length of its body (null when unknown).</summary>
public readonly record struct PageFailure(int Status, long? BodySize);

/// <summary>Asks <see cref="PageDownloader"/> to check a failing chapter for the <see cref="GhostChapter"/> shape.</summary>
/// <param name="SoleSource">No other enabled source lists the chapter.</param>
public sealed record GhostChapterCheck(bool SoleSource);

/// <summary>Every page tried answered with the same 4xx error page (<see cref="GhostChapter"/>).</summary>
public sealed class GhostChapterException(PageFailure signature, int failedPages, int pageCount, Exception inner)
    : Exception($"HTTP {signature.Status}, {signature.BodySize} bytes, on {failedPages} of {pageCount} pages", inner)
{
    public PageFailure Signature { get; } = signature;
}
