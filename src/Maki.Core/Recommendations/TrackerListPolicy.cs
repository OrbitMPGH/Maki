using Maki.Core.Entities;
using Maki.Core.Scrobbling;

namespace Maki.Core.Recommendations;

/// <summary>One title a reader's tracker lists hold, over all their trackers.</summary>
public sealed record TrackerTitle(
    long MangaBakaId, MangaListStatus Status, double? Score, int? ChaptersRead, int? TotalChapters, DateOnly? LastReadOn)
{
    public bool Dropped => Status == MangaListStatus.Dropped;

    /// <summary>
    /// The list says they read some of it. An entry marked as reading at chapter 0 was never opened, and
    /// a dropped one is no reason to recommend more like it.
    /// </summary>
    public bool Seeds => !Dropped && (Status == MangaListStatus.Completed || ChaptersRead is not 0);
}

/// <summary>What an entry on a tracker's manga list says about the reader.</summary>
public static class TrackerListPolicy
{
    /// <summary>The statuses that are read. Plan to read and custom lists say nothing about reading.</summary>
    public static readonly IReadOnlyList<ScrobbleStatus> Statuses =
        [ScrobbleStatus.Reading, ScrobbleStatus.Completed, ScrobbleStatus.Paused, ScrobbleStatus.Dropped];

    /// <summary>
    /// This many entries with the same date were filled in together, so the date is when the list was
    /// made and not when anything was read.
    /// </summary>
    public const int BulkDayEntries = 10;

    /// <summary>
    /// Titles outside the library that may seed at once. Tracker lists run to thousands, the page build
    /// grows with every seed, and the offline check never went past this many.
    /// </summary>
    public const int MaxSeeds = 300;

    /// <summary>
    /// With this many reads on a known day, titles without one stop seeding and are only kept off pages.
    /// Offline they started no more series for such a reader and crowded out new ones. A reader below it
    /// has little else to go on. See distribution/history/v14-tracker-lists.md.
    /// </summary>
    public const int EnoughDatedReads = 20;

    public static MangaListStatus? StatusOf(ScrobbleStatus status) => status switch
    {
        ScrobbleStatus.Reading => MangaListStatus.Reading,
        ScrobbleStatus.Completed => MangaListStatus.Completed,
        ScrobbleStatus.Paused => MangaListStatus.Paused,
        ScrobbleStatus.Dropped => MangaListStatus.Dropped,
        _ => null,
    };

    /// <summary>
    /// The last day each entry was read, by remote id, for the entries whose list gives a day worth trusting.
    /// <para>
    /// A finish date is the reader's own word. An edit only stands in for reading while the title is still
    /// being read or on hold: on a finished one it is as likely a new score years later.
    /// </para>
    /// </summary>
    public static IReadOnlyDictionary<string, DateOnly> LastReadDays(IReadOnlyCollection<RemoteListEntry> entries, DateOnly today)
    {
        var finished = Trusted(e => e.FinishedOn);
        var progressed = Trusted(e => Day(e.ProgressedAtUtc));
        var edited = Trusted(e => Day(e.EditedAtUtc));
        var started = Trusted(e => e.StartedOn);

        var days = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            var day = entry.Status switch
            {
                ScrobbleStatus.Completed => finished(entry) ?? progressed(entry),
                ScrobbleStatus.Reading or ScrobbleStatus.Paused => progressed(entry) ?? Later(edited(entry), started(entry)),
                _ => null,
            };
            if (day is { } known)
            {
                days[entry.RemoteId] = known;
            }
        }

        return days;

        // A day ahead of today is a typing mistake, except the one a later time zone is already in.
        Func<RemoteListEntry, DateOnly?> Trusted(Func<RemoteListEntry, DateOnly?> of)
        {
            var bulk = entries.Select(of).OfType<DateOnly>().GroupBy(d => d)
                .Where(g => g.Count() >= BulkDayEntries).Select(g => g.Key).ToHashSet();
            return e => of(e) is { } day && day <= today.AddDays(1) && !bulk.Contains(day) ? day : null;
        }
    }

    /// <summary>
    /// The lists of several trackers as one, so a title on three of them counts once: the furthest status,
    /// the most chapters, the latest day and the mean score.
    /// </summary>
    public static Dictionary<long, TrackerTitle> Collapse(IEnumerable<MangaListSignal> rows) => rows
        .Where(r => r.MangaBakaId is not null)
        .GroupBy(r => r.MangaBakaId!.Value)
        .ToDictionary(g => g.Key, g => new TrackerTitle(
            g.Key,
            g.Select(r => r.Status).MinBy(Rank),
            g.Average(r => r.Score),
            g.Max(r => r.ChaptersRead),
            g.Max(r => r.TotalChapters),
            g.Max(r => r.LastReadOn)));

    /// <summary>
    /// <paramref name="local"/> with what the list adds: whichever read further, and the later day. Null
    /// for a title that does not seed and was not read here.
    /// </summary>
    public static SeriesReadSignal? Merge(SeriesReadSignal? local, TrackerTitle title)
    {
        if (!title.Seeds)
        {
            return local;
        }

        // A list that gives no count still says it was opened.
        var chapters = title.ChaptersRead ?? (title.Status == MangaListStatus.Completed ? 0 : 1);
        var own = local ?? default;
        var read = Math.Max(own.Completed, chapters);
        var day = title.LastReadOn?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return own with
        {
            Completed = read,
            Downloaded = Math.Max(own.Downloaded, Math.Max(read, local is null ? title.TotalChapters ?? 0 : 0)),
            LastReadAt = own.LastReadAt is { } here && !(day > here) ? here : day,
            StatusCompleted = own.StatusCompleted || title.Status == MangaListStatus.Completed,
            KnownChapters = own.KnownChapters ?? title.TotalChapters,
        };
    }

    private static int Rank(MangaListStatus status) => status switch
    {
        MangaListStatus.Completed => 0,
        MangaListStatus.Reading => 1,
        MangaListStatus.Paused => 2,
        _ => 3,
    };

    private static DateOnly? Day(DateTime? at) => at is { } known ? DateOnly.FromDateTime(known) : null;

    private static DateOnly? Later(DateOnly? a, DateOnly? b) => a is null || b > a ? b : a;
}
