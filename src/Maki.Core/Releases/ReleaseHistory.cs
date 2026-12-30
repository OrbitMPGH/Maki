namespace Maki.Core.Releases;

/// <summary>One mapping's view of one chapter, as far as release timing goes.</summary>
/// <param name="Reliable">Whether the source's <see cref="ReleaseDate"/> is a real release time (<c>ISource.ReleaseDatesAreReliable</c>).</param>
public readonly record struct ChapterSighting(int ChapterId, DateTime? ReleaseDate, bool Reliable, DateTime? FirstSeenAt);

/// <summary>Turns per-mapping sightings into the times the schedule and the cadence work from.</summary>
public static class ReleaseHistory
{
    /// <summary>Some sources date a chapter a little ahead of when it opens; anything later than this is ignored.</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromDays(1);

    /// <summary>
    /// When each chapter came out, as best known: the earliest of a trustworthy source date and the
    /// moment a refresh first saw it. Chapters with neither are left out.
    /// </summary>
    public static List<DateTime> ReleaseTimes(IEnumerable<ChapterSighting> sightings, DateTime now)
    {
        var earliest = ReleaseTimesByChapter(sightings, now);
        if (earliest.Count == 0)
        {
            return [];
        }

        var result = new List<DateTime>(earliest.Count);
        foreach (var at in earliest.Values)
        {
            result.Add(at);
        }

        result.Sort();
        return result;
    }

    /// <summary><see cref="ReleaseTimes"/> with the chapter each time belongs to.</summary>
    public static Dictionary<int, DateTime> ReleaseTimesByChapter(IEnumerable<ChapterSighting> sightings, DateTime now)
    {
        var limit = now + FutureTolerance;
        var earliest = new Dictionary<int, DateTime>();
        foreach (var s in sightings)
        {
            if (s.Reliable && s.ReleaseDate is { } releaseAt && releaseAt <= limit &&
                (!earliest.TryGetValue(s.ChapterId, out var known) || releaseAt < known))
            {
                earliest[s.ChapterId] = releaseAt;
            }

            if (s.FirstSeenAt is { } seenAt && seenAt <= limit &&
                (!earliest.TryGetValue(s.ChapterId, out var knownSeen) || seenAt < knownSeen))
            {
                earliest[s.ChapterId] = seenAt;
            }
        }

        return earliest;
    }

    /// <summary>
    /// The newest chapter's time, for <see cref="RefreshSchedule"/>. Falls back to dates a source
    /// re-stamps when nothing better exists: a re-upload only ever makes such a date newer, so an
    /// old one still says the series has been quiet.
    /// </summary>
    public static DateTime? LastNewChapter(IReadOnlyCollection<ChapterSighting> sightings, DateTime now) =>
        LastNewChapter(ReleaseTimes(sightings, now), sightings, now);

    /// <summary>Overload reusing precomputed <see cref="ReleaseTimes"/> so callers do not compute them twice.</summary>
    public static DateTime? LastNewChapter(
        IReadOnlyList<DateTime> trusted, IReadOnlyCollection<ChapterSighting> sightings, DateTime now)
    {
        if (trusted.Count > 0)
        {
            return Min(trusted[^1], now);
        }

        var limit = now + FutureTolerance;
        var hasFallback = false;
        DateTime max = default;
        foreach (var s in sightings)
        {
            if (s.ReleaseDate is { } at && at <= limit && (!hasFallback || at > max))
            {
                max = at;
                hasFallback = true;
            }
        }

        return hasFallback ? Min(max, now) : null;
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;
}
