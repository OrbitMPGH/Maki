namespace Maki.Api.Services;

public record ReadingTimeEstimate(int Seconds, int RemainingChapters, string Style, int SampleChapters, bool SeriesSpecific);
public record ReadingPace(double MedianSeconds, string Style, int SampleChapters, bool SeriesSpecific);

public class ReadingTimeEstimateService(MakiDbContext db) {
    const int MinimumSamples = 3;
    const int MaximumSamples = 100;
    public static string ModeFor(string? seriesType, ResolvedReaderPrefs resolved) =>
        resolved.Source == ReaderPrefsSource.Global && seriesType is SeriesTypes.Manhua or SeriesTypes.Manhwa
            ? ReaderPrefsSpec.ModeVertical
            : resolved.Prefs.Mode;
    public async Task<ReadingTimeEstimate?> EstimateAsync(int seriesId, int totalChapters, int readChapters, string readerMode, CancellationToken ct = default) {
        var remaining = Max(0, totalChapters - readChapters);
        if (remaining == 0) return null;
        if (await PaceAsync(seriesId, readerMode, ct) is not { } pace) return null;
        var seconds = (int)Min(int.MaxValue, Round(pace.MedianSeconds * remaining));
        return new ReadingTimeEstimate(seconds, remaining, pace.Style, pace.SampleChapters, pace.SeriesSpecific);
    }

    public async Task<ReadingPace?> PaceAsync(int seriesId, string readerMode, CancellationToken ct = default) {
        var scrolling = readerMode == ReaderPrefsSpec.ModeVertical;
        var samples = await TimedChapters().Where(x => x.SeriesId == seriesId).OrderByDescending(x => x.UpdatedAt)
            .Select(x => x.ReadSeconds)
            .Take(MaximumSamples)
            .ToListAsync(ct);
        var seriesSpecific = samples.Count >= MinimumSamples;
        if (!seriesSpecific) {

            samples = await TimedChapters()
                .Join(
                db.Series.Where(s => s.Incognito != IncognitoMode.Full), progress => progress.SeriesId, series => series.Id,
                (progress, series) => new { progress.ReadSeconds, progress.UpdatedAt, series.Type })
                .Where(
                x => scrolling ? x.Type == SeriesTypes.Manhua || x.Type == SeriesTypes.Manhwa : x.Type != SeriesTypes.Manhua && x.Type != SeriesTypes.Manhwa)
                .OrderByDescending(x => x.UpdatedAt)
                .Select(x => x.ReadSeconds)
                .Take(MaximumSamples)
                .ToListAsync(ct);
        }
        if (samples.Count < MinimumSamples) return null;
        samples.Sort();
        var middle = samples.Count / 2;
        var median = samples.Count % 2 == 0 ? (samples[middle - 1] + samples[middle]) / 2d : samples[middle];
        return new ReadingPace(median, scrolling ? "scrolling" : "paged", samples.Count, seriesSpecific);
    }

    IQueryable<ChapterProgress> TimedChapters() =>
        db.ChapterProgress.OwnedByScopeUser(db).Where(progress => progress.Completed && !progress.Watched && progress.ReadSeconds > 0);
}
