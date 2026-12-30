using Maki.Core.Entities;
using Maki.Core.Reading;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// A personal estimate of the active reading time left in a series. Scrolling and paged reading
/// use separate histories because a long-strip chapter and a page-turn chapter are not comparable
/// units even when both happen to contain the same number of images.
/// </summary>
public record ReadingTimeEstimate(
    int Seconds,
    int RemainingChapters,
    string Style,
    int SampleChapters,
    bool SeriesSpecific);

/// <summary>The reader's median active time for one chapter of a series, in the style they read it.</summary>
public record ReadingPace(double MedianSeconds, string Style, int SampleChapters, bool SeriesSpecific);

public class ReadingTimeEstimateService(MakiDbContext db)
{
    private const int MinimumSamples = 3;
    private const int MaximumSamples = 100;

    /// <summary>
    /// The reading style to take the pace from. A profile or series override is an explicit choice;
    /// with only the global default, the format's conventional style applies, so an unconfigured
    /// manhua or manhwa does not borrow a manga pace merely because the application default is paged.
    /// </summary>
    public static string ModeFor(string? seriesType, ResolvedReaderPrefs resolved) =>
        resolved.Source == ReaderPrefsSource.Global && seriesType is SeriesTypes.Manhua or SeriesTypes.Manhwa
            ? ReaderPrefsSpec.ModeVertical
            : resolved.Prefs.Mode;

    public async Task<ReadingTimeEstimate?> EstimateAsync(
        int seriesId,
        int totalChapters,
        int readChapters,
        string readerMode,
        CancellationToken ct = default)
    {
        var remaining = Math.Max(0, totalChapters - readChapters);
        if (remaining == 0)
        {
            return null;
        }

        if (await PaceAsync(seriesId, readerMode, ct) is not { } pace)
        {
            return null;
        }

        var seconds = (int)Math.Min(int.MaxValue, Math.Round(pace.MedianSeconds * remaining));
        return new ReadingTimeEstimate(seconds, remaining, pace.Style, pace.SampleChapters, pace.SeriesSpecific);
    }

    /// <summary>Null until three timed chapters exist, in the series or in comparable ones.</summary>
    public async Task<ReadingPace?> PaceAsync(int seriesId, string readerMode, CancellationToken ct = default)
    {
        var scrolling = readerMode == ReaderPrefsSpec.ModeVertical;
        var samples = await TimedChapters()
            .Where(x => x.SeriesId == seriesId)
            .OrderByDescending(x => x.UpdatedAt)
            .Select(x => x.ReadSeconds)
            .Take(MaximumSamples)
            .ToListAsync(ct);
        return PaceOf(samples, scrolling, seriesSpecific: true) ??
               PaceOf(await CohortAsync(scrolling, ct), scrolling, seriesSpecific: false);
    }

    /// <summary>
    /// <see cref="PaceAsync"/> for many series, each with the layout it is read in, in at most three queries.
    /// A series without a pace is left out.
    /// </summary>
    public async Task<Dictionary<int, ReadingPace>> PacesAsync(
        IReadOnlyDictionary<int, string> readerModes, CancellationToken ct = default)
    {
        if (readerModes.Count == 0)
        {
            return [];
        }

        var seriesIds = readerModes.Keys.ToList();
        var timed = TimedChapters();
        var own = (await db.Series
                .Where(s => seriesIds.Contains(s.Id))
                .SelectMany(s => timed.Where(x => x.SeriesId == s.Id).OrderByDescending(x => x.UpdatedAt).Take(MaximumSamples))
                .Select(x => new { x.SeriesId, x.ReadSeconds })
                .ToListAsync(ct))
            .ToLookup(x => x.SeriesId, x => x.ReadSeconds);
        var paces = new Dictionary<int, ReadingPace>();
        var general = new Dictionary<bool, ReadingPace?>();
        foreach (var (seriesId, mode) in readerModes)
        {
            var scrolling = mode == ReaderPrefsSpec.ModeVertical;
            if (PaceOf([.. own[seriesId]], scrolling, seriesSpecific: true) is not { } pace)
            {
                if (!general.TryGetValue(scrolling, out var shared))
                {
                    general[scrolling] = shared = PaceOf(await CohortAsync(scrolling, ct), scrolling, seriesSpecific: false);
                }

                if (shared is null)
                {
                    continue;
                }

                pace = shared;
            }

            paces[seriesId] = pace;
        }

        return paces;
    }

    // Reader mode was not stored with old progress rows. Series type is the durable signal
    // available for that history: manhua/manhwa are the long-strip cohort, while manga and
    // the default/unknown types are paged. A current series override still chooses which
    // cohort is used through the resolved reader mode.
    private Task<List<int>> CohortAsync(bool scrolling, CancellationToken ct) =>
        TimedChapters()
            .Join(db.Series.Where(s => s.Incognito != IncognitoMode.Full),
                progress => progress.SeriesId,
                series => series.Id,
                (progress, series) => new { progress.ReadSeconds, progress.UpdatedAt, series.Type })
            .Where(x => scrolling
                ? x.Type == SeriesTypes.Manhua || x.Type == SeriesTypes.Manhwa
                : x.Type != SeriesTypes.Manhua && x.Type != SeriesTypes.Manhwa)
            .OrderByDescending(x => x.UpdatedAt)
            .Select(x => x.ReadSeconds)
            .Take(MaximumSamples)
            .ToListAsync(ct);

    /// <summary>The median of the samples, or null with too few of them.</summary>
    private static ReadingPace? PaceOf(List<int> samples, bool scrolling, bool seriesSpecific)
    {
        if (samples.Count < MinimumSamples)
        {
            return null;
        }

        samples.Sort();
        var middle = samples.Count / 2;
        var median = samples.Count % 2 == 0
            ? (samples[middle - 1] + samples[middle]) / 2d
            : samples[middle];
        return new ReadingPace(median, scrolling ? "scrolling" : "paged", samples.Count, seriesSpecific);
    }

    private IQueryable<ChapterProgress> TimedChapters() =>
        db.ChapterProgress.OwnedByScopeUser(db).Where(progress =>
            progress.Completed &&
            !progress.Watched &&
            progress.ReadSeconds > 0);
}
