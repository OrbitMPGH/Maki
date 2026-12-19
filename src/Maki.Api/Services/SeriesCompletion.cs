using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

public static class SeriesCompletion
{
    public static async Task<bool> ReadThroughAsync(
        MakiDbContext db, int userId, Series series, bool unmonitorSpecials, CancellationToken ct) =>
        series.Status == SeriesStatus.Completed &&
        await TotalsAsync(db, userId, series, unmonitorSpecials, null, ct) is { Total: > 0 } t && t.Read >= t.Total;

    public static async Task<int?> AskAsync(
        MakiDbContext db, int userId, Series series, Func<Task<bool>> expectsMore, bool unmonitorSpecials,
        CancellationToken ct, Chapter? reading = null)
    {
        if (series.Status != SeriesStatus.Completed) return null;

        var state = await db.UserSeriesStates.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.UserId == userId && s.SeriesId == series.Id)
            .Select(s => new { s.Status, s.CompleteHintDismissedAt })
            .FirstOrDefaultAsync(ct);
        if (state is { CompleteHintDismissedAt: not null } ||
            state?.Status is not (null or ReadingStatus.PlanToRead or ReadingStatus.Reading))
            return null;

        var chapters = db.Chapters.IgnoreQueryFilters().Where(c => c.SeriesId == series.Id);
        var seen = ReadCounts.SeenFor(db, userId);
        var counts = await chapters
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Kept = g.Count(c => c.ChapterFileId != null || c.FileRemovedAt != null),
                Waiting = g.Count(c => c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null &&
                                       !seen.Any(p => p.ChapterId == c.Id)),
                LeftOut = g.Count(c => !c.Wanted && c.ChapterFileId == null && c.FileRemovedAt == null &&
                                       !seen.Any(p => p.ChapterId == c.Id)),
            })
            .FirstOrDefaultAsync(ct);
        if (counts is not { Kept: > 0, Waiting: 0 }) return null;

        var readingId = reading?.Id;
        if (await chapters.AnyAsync(c => (c.ChapterFileId != null || c.FileRemovedAt != null) &&
                                         c.Id != readingId && !seen.Any(p => p.ChapterId == c.Id), ct))
            return null;

        var leftOut = series.MonitorNewItems == NewChapterMonitorMode.None ? 0 : counts.LeftOut;
        var totals = await TotalsAsync(db, userId, series, unmonitorSpecials, reading, ct);
        var unread = Math.Max(0, totals.Total - (totals.Read ?? 0));
        if (unread > leftOut) return null;

        if (unread == 0 && reading?.Number is { } number && SeriesFinishRule.Closes(
                series.Status, (double)number, await SeriesFinishRule.HighestNumberAsync(db, series.Id, ct)))
            return null;

        return await expectsMore() ? null : leftOut;
    }

    private static async Task<SeriesProgressScope.Totals> TotalsAsync(
        MakiDbContext db, int userId, Series series, bool unmonitorSpecials, Chapter? reading, CancellationToken ct)
    {
        var seen = ReadCounts.SeenFor(db, userId).Where(p => p.SeriesId == series.Id);
        var read = await seen.CountAsync(ct);
        var readSpecials = await seen.CountAsync(p => db.Chapters.IgnoreQueryFilters().Any(c =>
            c.Id == p.ChapterId && c.Number != null && c.Number != (decimal)(long)c.Number), ct);
        if (reading is not null && !await seen.AnyAsync(p => p.ChapterId == reading.Id, ct))
        {
            read++;
            if (Chapter.IsSpecial(reading.Number)) readSpecials++;
        }

        var tallies = await LibraryListRows.ChapterTalliesAsync(
            db.Chapters.IgnoreQueryFilters().Where(c => c.SeriesId == series.Id), ReadCounts.SeenFor(db, userId), ct);
        return LibraryListRows.SeriesLength(
            series, tallies.GetValueOrDefault(series.Id), read, readSpecials, unmonitorSpecials);
    }
}

public static class SeriesFinishRule
{
    public static bool Closes(SeriesStatus? status, double mark, decimal? highestNumber) =>
        status == SeriesStatus.Completed && mark > 0 &&
        highestNumber is { } highest && highest > 0 && Math.Floor(mark) >= Math.Floor((double)highest);

    public static Task<decimal?> HighestNumberAsync(MakiDbContext db, int seriesId, CancellationToken ct) =>
        db.Chapters
            .Where(c => c.SeriesId == seriesId && c.Number != null).OrderByDescending(c => c.Number)
            .Select(c => c.Number).FirstOrDefaultAsync(ct);
}

public class SeriesCompletionBackfillService(
    MakiDbContext db, IAppSettings appSettings, ReleaseOutlookService outlooks,
    ILogger<SeriesCompletionBackfillService> logger)
{
    public const string MarkerKey = "reading.completedBackfillDone";

    public async Task RunOnceAsync(CancellationToken ct = default)
    {
        if (await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct)) return;

        var candidates = await db.ReadingStates.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Finished && r.SeriesId != null && db.Users.Any(u => u.Id == r.UserId))
            .Join(db.Series.IgnoreQueryFilters().Where(s => s.Status == SeriesStatus.Completed),
                r => r.SeriesId, s => s.Id, (r, s) => new { r.UserId, SeriesId = s.Id })
            .Where(x => !db.UserSeriesStates.IgnoreQueryFilters().Any(u =>
                u.UserId == x.UserId && u.SeriesId == x.SeriesId &&
                u.Status != ReadingStatus.PlanToRead && u.Status != ReadingStatus.Reading))
            .Distinct().ToListAsync(ct);

        var unmonitorSpecials = await LibraryListRows.UnmonitorSpecialsAsync(appSettings, ct);
        var series = await db.Series.IgnoreQueryFilters().AsNoTracking()
            .Where(s => candidates.Select(c => c.SeriesId).Contains(s.Id)).ToDictionaryAsync(s => s.Id, ct);

        var completed = 0;
        foreach (var c in candidates)
        {
            if (series.TryGetValue(c.SeriesId, out var s) &&
                await SeriesCompletion.ReadThroughAsync(db, c.UserId, s, unmonitorSpecials, ct) &&
                !ReleaseOutlookService.ExpectsMore(await outlooks.ForSeriesAsync(c.SeriesId, ct)))
            {
                await db.PromoteToCompletedAsync(c.UserId, c.SeriesId, ct);
                completed++;
            }
        }

        db.AppConfig.Add(new AppConfigEntry { Key = MarkerKey, Value = DateTime.UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Reading status backfill: {Completed} of {Candidates} finished series marked Completed",
            completed, candidates.Count);
    }
}

public static class SeriesProgressScope
{
    public sealed record Totals(
        int Total, int Have, int? Read, bool SpecialsCounted, int ListedSpecials, int Skipped = 0, int IncludedSpecials = 0,
        int? Readable = null);

    public sealed record SwitchedOff(int Chapters, int Specials, double? HighestKeptMain);

    public static Totals Wanted(
        int wanted, int had, int? read, int listedSpecials, int switchedOff, int switchedOffSpecials,
        int unwantedHad = 0) =>
        new(wanted, had, read is { } r ? Math.Clamp(r, 0, wanted) : null, true, listedSpecials,
            switchedOff, Math.Max(0, listedSpecials - switchedOffSpecials), Math.Max(0, had - unwantedHad));

    public static bool CountsSpecials(NewChapterMonitorMode mode, bool unmonitorSpecials) =>
        !unmonitorSpecials && mode != NewChapterMonitorMode.MainOnly;

    public static Totals Compute(
        Series series, int known, int had, int specials, int specialsHad, double? highestMain,
        int? read, int readSpecials, bool unmonitorSpecials, SwitchedOff? switchedOff = null,
        double? highestSpecial = null)
    {
        var countSpecials = CountsSpecials(series.MonitorNewItems, unmonitorSpecials);
        var off = series.MonitorNewItems == NewChapterMonitorMode.None || switchedOff is null
            ? new SwitchedOff(0, 0, highestMain)
            : switchedOff;
        var offMain = Math.Max(0, off.Chapters - off.Specials);
        var mangaBaka = MangaBakaFloor(series, Math.Max(0, known - specials), highestMain, specials, highestSpecial);
        var main = MainTotal(series, mangaBaka, Math.Max(0, known - specials - offMain), off.HighestKeptMain);
        // What the switches actually took off: a MangaBaka total above the rows keeps its floor.
        var mainOff = MainTotal(series, mangaBaka, Math.Max(0, known - specials), highestMain) - main;
        var includedSpecials = countSpecials ? Math.Max(0, specials - off.Specials) : 0;
        var total = main + includedSpecials;

        return new Totals(
            total,
            Math.Max(0, had - (countSpecials ? 0 : specialsHad)),
            read is { } r ? Math.Clamp(r - (countSpecials ? 0 : readSpecials), 0, total) : null,
            countSpecials,
            specials,
            Math.Max(0, mainOff) + (countSpecials ? off.Specials : 0),
            includedSpecials);
    }

    // Every main chapter listed is a floor too: a chapter 0, a one-shot or a volume entry is
    // counted as had, and a total below the rows would read "100 of 99".
    private static int MainTotal(Series series, int mangaBaka, int listedMain, double? highestMain)
    {
        if (series.IsLocked(SeriesMetadataField.TotalChapters) && series.TotalChapters is { } locked) return locked;

        var highest = highestMain is { } h ? (int)Math.Floor(h) : 0;
        return Math.Max(Math.Max(mangaBaka, highest), listedMain);
    }

    // MangaBaka's total as a floor, or 0 when it counts the listed specials and so says nothing the rows
    // don't. It counts them when the main chapters fall short of it and the specials make up exactly the
    // difference, or make up more than the difference on a finished series where some of them come after
    // the last main chapter (side stories after the ending). A source that is just missing the final
    // chapters keeps MangaBaka's number unless it is finished and lists a special right after the last
    // chapter it has; MangaBaka's final_chapter would settle that, but the dump leaves it empty.
    private static int MangaBakaFloor(
        Series series, int listedMain, double? highestMain, int specials, double? highestSpecial)
    {
        if (series.TotalChapters is not { } t) return 0;

        var main = Math.Max(listedMain, highestMain is { } h ? (int)Math.Floor(h) : 0);
        if (specials == 0 || main >= t || main + specials < t) return t;

        var afterTheEnd = series.Status == SeriesStatus.Completed &&
                          highestSpecial is { } s && s > (highestMain ?? 0);
        return main + specials == t || afterTheEnd ? 0 : t;
    }
}
