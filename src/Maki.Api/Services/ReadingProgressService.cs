using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Process-wide serialization for <see cref="ReadingState"/> merges. The scrobble sync's own
/// lock only guards the sync against itself, which means nothing to a reader HTTP request
/// arriving on another thread — and the merge is a read-then-write, so interleaving would
/// produce duplicate rows. Registered as a singleton; the unique indexes are the backstop,
/// not the mechanism.
/// </summary>
public sealed class ReadingProgressGate
{
    public SemaphoreSlim Lock { get; } = new(1, 1);
}

/// <summary>
/// The single writer for <see cref="ReadingState"/>, shared by the Kavita scan and the
/// built-in reader. Keeps one forward-only high-water row per series and turns advances into
/// ChaptersRead/VolumesRead/SeriesFinished <see cref="StatsEvent"/>s for Rewind.
/// <para>
/// Merging both sources into one row is what makes double-counting impossible: deltas are
/// computed against the stored mark, so a chapter read in Maki and later re-reported by
/// Kavita yields a delta of zero. Deliberately not based on ScrobbleSyncState (per tracker
/// service: two trackers would double-count, zero trackers would record nothing).
/// </para>
/// </summary>
public class ReadingProgressService(
    MakiDbContext db,
    ReadingProgressGate gate,
    ILogger<ReadingProgressService> logger,
    IAppSettings? appSettings = null,
    ReleaseOutlookService? outlooks = null)
{
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The merged high-water marks after a track call.</summary>
    public readonly record struct Marks(double MaxChapter, double MaxVolume);

    /// <summary>
    /// Records progress observed in Kavita. Returns the <em>merged</em> marks, which may be
    /// ahead of what Kavita reported when the series was also read in Maki's own reader —
    /// callers must scrobble those, not the raw Kavita numbers, or native reading on an
    /// adopted series never reaches the trackers.
    /// </summary>
    /// <param name="userId">
    /// Whose reading this is. Every method here takes it explicitly rather than reading an ambient
    /// current user, because the two callers live in different worlds: the reader runs inside a request
    /// that has one, and the scrobble tick is a background job that walks several. Passing it also
    /// keeps the queries correct under an unrestricted <see cref="DataScope"/>, where the global filter
    /// narrows nothing.
    /// </param>
    public async Task<Marks> TrackKavitaAsync(int userId, int kavitaSeriesId, string title, int? seriesId,
        double maxChapter, double maxVolume, CancellationToken ct) =>
        await WithGateAsync(async () =>
        {
            var now = DateTime.UtcNow;
            var state = await db.ReadingStates
                .FirstOrDefaultAsync(r => r.UserId == userId && r.KavitaSeriesId == kavitaSeriesId, ct);

            if (state is null && seriesId is int sid)
            {
                // Adopt the row the built-in reader already owns for this series rather than
                // inserting a second one. Silent, like any first sighting: whatever Kavita has
                // been carrying is history from before Maki watched this series.
                state = await db.ReadingStates
                    .FirstOrDefaultAsync(
                        r => r.UserId == userId && r.SeriesId == sid && r.KavitaSeriesId == null, ct);
                if (state is not null)
                {
                    state.KavitaSeriesId = kavitaSeriesId;
                    state.MaxChapter = Math.Max(state.MaxChapter, maxChapter);
                    state.MaxVolume = Math.Max(state.MaxVolume, maxVolume);
                    state.Title = title;
                    state.Finished |= await IsSeriesFinishedAsync(userId, seriesId, state.MaxChapter, ct);
                    state.UpdatedAt = now;
                    await db.SaveChangesAsync(ct);
                    await CompleteIfReadThroughAsync(userId, state, ct);
                    logger.LogInformation(
                        "Adopted native reading state for '{Title}' into Kavita series {KavitaId} at chapter {Chapter}",
                        title, kavitaSeriesId, state.MaxChapter);
                    return new Marks(state.MaxChapter, state.MaxVolume);
                }
            }

            if (state is null)
            {
                // First sighting is a silent baseline: everything read before Maki started
                // watching must not land in today's stats. Same for a series already finished.
                db.ReadingStates.Add(new ReadingState
                {
                    UserId = userId,
                    KavitaSeriesId = kavitaSeriesId,
                    SeriesId = seriesId,
                    Title = title,
                    MaxChapter = maxChapter,
                    MaxVolume = maxVolume,
                    Finished = await IsSeriesFinishedAsync(userId, seriesId, maxChapter, ct),
                    LastProgressAt = now,
                    UpdatedAt = now
                });
                await db.SaveChangesAsync(ct);
                await CompleteIfDoneAsync(userId, seriesId, maxChapter, ct);
                return new Marks(maxChapter, maxVolume);
            }

            return await AdvanceAsync(userId, state, title, seriesId, maxChapter, maxVolume, now, ct);
        }, ct);

    /// <summary>
    /// Records progress made in the built-in reader. Callers invoke this once per genuine
    /// completion, so the chapter delta counts genuine completions above the stored mark rather
    /// than the numeric gap: opening chapter 151 of a series added mid-way, or skipping from 5 to
    /// 100, is one chapter read, not a hundred. A first native read baselines silently at the
    /// highest completed chapter below the new mark, as the Kavita path does, and emits one.
    /// <paramref name="at"/> dates the events when the read happened earlier (a replayed offline write).
    /// </summary>
    /// <param name="counted">
    /// The read has its <c>ChaptersRead</c> event already. Where the numbers start over in each volume the mark
    /// says nothing about the later ones, so <c>ReaderService</c> counts each chapter with its progress row.
    /// </param>
    public virtual async Task<Marks> TrackNativeAsync(int userId, int seriesId, string title,
        double maxChapter, double maxVolume, CancellationToken ct, DateTime? at = null, bool counted = false) =>
        await WithGateAsync(async () =>
        {
            var now = at ?? DateTime.UtcNow;

            // Ordered by MaxChapter, because two Kavita series can legitimately resolve to one
            // local series and the pick has to be *stable*. UpdatedAt is not: the Kavita pass
            // stamps it on every row it touches each tick, so the row chosen here would flip
            // between reads and the next delta would be measured against a lower mark — the same
            // chapters counted twice into Rewind. The furthest mark also caps the delta.
            var state = await PickAsync(userId, seriesId, ct);
            var completed = await CompletedNumbersAsync(userId, seriesId, ct);

            if (state is null)
            {
                state = new ReadingState
                {
                    UserId = userId,
                    KavitaSeriesId = null,
                    SeriesId = seriesId,
                    Title = title,
                    MaxChapter = completed.Where(c => c.Number < maxChapter)
                        .Select(c => c.Number).DefaultIfEmpty(0).Max(),
                    MaxVolume = 0,
                    LastProgressAt = now,
                    UpdatedAt = now
                };
                db.ReadingStates.Add(state);
            }

            var oldMark = state.MaxChapter;
            var genuine = completed
                .Where(c => c.Genuine && c.Number > oldMark && c.Number <= maxChapter)
                .Select(c => c.Number)
                .Distinct()
                .Count();

            return await AdvanceAsync(userId, state, title, seriesId, maxChapter, maxVolume, now, ct,
                nativeCompletions: genuine, counted);
        }, ct);

    private readonly record struct CompletedNumber(double Number, bool Genuine);

    /// <summary>
    /// The user's completed, numbered chapters of a series. Genuine means read in Maki's own reader:
    /// not watched, not observed in Kavita, not bulk-ticked, and not an import (those carry <c>PageCount = 0</c>).
    /// </summary>
    private async Task<List<CompletedNumber>> CompletedNumbersAsync(int userId, int seriesId,
        CancellationToken ct)
    {
        var rows = await (
                from p in db.ChapterProgress.IgnoreQueryFilters()
                join c in db.Chapters.IgnoreQueryFilters() on p.ChapterId equals c.Id
                where p.UserId == userId && p.SeriesId == seriesId && p.Completed && c.Number != null
                select new { c.Number, p.Watched, p.External, p.BulkMarked, p.PageCount })
            .AsNoTracking()
            .ToListAsync(ct);

        return rows
            .Select(r => new CompletedNumber((double)r.Number!.Value,
                !r.Watched && !r.External && !r.BulkMarked && r.PageCount > 0))
            .ToList();
    }

    /// <summary>
    /// Merges progress that was made <em>elsewhere, before now</em> — the one-off import of read
    /// status out of Kavita — into the high-water row, emitting <b>no</b> <see cref="StatsEvent"/>
    /// at all.
    /// <para>
    /// Silence is the whole point: those chapters were read on unknown dates, and dating them
    /// today would dump a user's entire back catalogue onto one day of Rewind. Rewind counts only
    /// reading Maki actually observed happening — the scrobble job's Kavita deltas and the
    /// built-in reader. Advancing the mark here is still required, though: it is the baseline the
    /// next genuine read is measured against, so without it the first chapter read after an
    /// import would emit a delta of hundreds.
    /// </para>
    /// </summary>
    /// <param name="readAt">When the reading did happen in Maki and was counted already: dates the last progress.</param>
    public async Task ImportSilentAsync(int userId, int seriesId, int? kavitaSeriesId, string title,
        double maxChapter, double maxVolume, CancellationToken ct, DateTime? readAt = null) =>
        await WithGateAsync(async () =>
        {
            var now = DateTime.UtcNow;
            var state = kavitaSeriesId is int kid
                ? await db.ReadingStates.IgnoreQueryFilters()
                    .FirstOrDefaultAsync(r => r.UserId == userId && r.KavitaSeriesId == kid, ct)
                : null;
            state ??= await PickAsync(userId, seriesId, ct);

            if (state is null)
            {
                db.ReadingStates.Add(new ReadingState
                {
                    UserId = userId,
                    KavitaSeriesId = kavitaSeriesId,
                    SeriesId = seriesId,
                    Title = title,
                    MaxChapter = maxChapter,
                    MaxVolume = maxVolume,
                    Finished = await IsSeriesFinishedAsync(userId, seriesId, maxChapter, ct),
                    LastProgressAt = now,
                    UpdatedAt = now
                });
                await db.SaveChangesAsync(ct);
                await CompleteIfDoneAsync(userId, seriesId, maxChapter, ct);
                return true;
            }

            state.KavitaSeriesId ??= kavitaSeriesId;
            state.SeriesId ??= seriesId;
            if (maxChapter > state.MaxChapter || maxVolume > state.MaxVolume)
            {
                state.MaxChapter = Math.Max(state.MaxChapter, maxChapter);
                state.MaxVolume = Math.Max(state.MaxVolume, maxVolume);
                // Deliberately not touching LastProgressAt: this reading didn't happen now, and
                // that field is what Rewind's "dropped series" staleness is measured from.
            }

            if (readAt > state.LastProgressAt)
            {
                state.LastProgressAt = readAt.Value;
            }

            state.Finished |= await IsSeriesFinishedAsync(userId, state.SeriesId, state.MaxChapter, ct);
            state.UpdatedAt = now;
            await db.SaveChangesAsync(ct);

            // Every caller runs once per change (mark read or watched, an import, an anime tick, a volume
            // handed over to its chapters), never for a series that stayed as it was, so filling in the
            // chapters before the mark completes the series too.
            await CompleteIfReadThroughAsync(userId, state, ct);
            return true;
        }, ct);

    /// <summary>
    /// Per user, the highest numbered chapter among <paramref name="chapterIds"/> they finished. Read
    /// before those rows are deleted, for <see cref="WithdrawMarksAsync"/> once they are gone.
    /// </summary>
    public async Task<IReadOnlyDictionary<int, double>> FinishedAmongAsync(
        IReadOnlyCollection<int> chapterIds, CancellationToken ct) =>
        (await (
                from p in db.ChapterProgress.IgnoreQueryFilters()
                join c in db.Chapters.IgnoreQueryFilters() on p.ChapterId equals c.Id
                where chapterIds.Contains(c.Id) && p.Completed && c.Number != null
                select new { p.UserId, c.Number })
            .ToListAsync(ct))
        .GroupBy(r => r.UserId)
        .ToDictionary(g => g.Key, g => g.Max(r => (double)r.Number!.Value));

    /// <summary>
    /// The one exception to the forward-only mark: finished chapters were deleted, and the mark sits no
    /// higher than the furthest of them, so nothing left in the series backs it. It goes back to the
    /// furthest chapter the reader still has finished. Smart Download starts after this mark, so a
    /// removed bogus chapter numbered ahead of the real ones would otherwise hide every release up to
    /// its number. A mark above the deleted chapters came from somewhere else (Kavita, a tracker, an
    /// anime tick) and stays. Callers run it after the deletion is committed, so it logs a failure
    /// instead of throwing.
    /// </summary>
    public async Task WithdrawMarksAsync(int seriesId, IReadOnlyDictionary<int, double> finishedDeleted,
        CancellationToken ct)
    {
        if (finishedDeleted.Count == 0)
        {
            return;
        }

        try
        {
            await WithdrawUnderGateAsync(seriesId, finishedDeleted, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not move the reading mark of series {SeriesId} back after a chapter removal", seriesId);
        }
    }

    private Task<bool> WithdrawUnderGateAsync(int seriesId, IReadOnlyDictionary<int, double> finishedDeleted,
        CancellationToken ct) =>
        WithGateAsync(async () =>
        {
            var userIds = finishedDeleted.Keys.ToList();
            var states = await db.ReadingStates.IgnoreQueryFilters()
                .Where(r => r.SeriesId == seriesId && userIds.Contains(r.UserId))
                .ToListAsync(ct);
            if (states.Count == 0)
            {
                return true;
            }

            var kept = (await (
                    from p in db.ChapterProgress.IgnoreQueryFilters()
                    join c in db.Chapters.IgnoreQueryFilters() on p.ChapterId equals c.Id
                    where p.SeriesId == seriesId && p.Completed && c.Number != null && userIds.Contains(p.UserId)
                    select new { p.UserId, c.Number })
                .ToListAsync(ct))
                .GroupBy(r => r.UserId)
                .ToDictionary(g => g.Key, g => g.Max(r => (double)r.Number!.Value));

            foreach (var state in states)
            {
                var mark = kept.GetValueOrDefault(state.UserId);
                if (state.MaxChapter <= finishedDeleted[state.UserId] && state.MaxChapter > mark)
                {
                    logger.LogInformation(
                        "Reading mark of series {SeriesId} for user {UserId} moved back from {From} to {To}: the chapters behind it were removed",
                        seriesId, state.UserId, state.MaxChapter, mark);
                    state.MaxChapter = mark;
                    state.UpdatedAt = DateTime.UtcNow;
                }
            }

            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    /// <summary>
    /// Records a read of a chapter that carries no number (a one-shot), which cannot be
    /// expressed as a high-water mark. Callers must gate this on the sticky
    /// <see cref="ChapterProgress.Completed"/> transition — that flag is the idempotency token.
    /// <para>
    /// Deliberately does NOT touch MaxChapter. There is no number to raise it to, and inventing
    /// one (1, or "highest known + 1") would make SmartDownloadJob mis-count unread chapters and
    /// would falsely mark numbered chapters read in the library's progress ring.
    /// </para>
    /// </summary>
    public async Task RecordUnnumberedReadAsync(int userId, int seriesId, string title, CancellationToken ct,
        DateTime? at = null) =>
        await WithGateAsync(async () =>
        {
            db.StatsEvents.Add(await UnnumberedReadEventAsync(userId, seriesId, title, at ?? DateTime.UtcNow, ct));
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

    /// <summary>
    /// The event <see cref="RecordUnnumberedReadAsync"/> saves, built but not added, for the reader to
    /// commit in the same transaction as the progress row's <see cref="ChapterProgress.CountedAt"/>.
    /// </summary>
    public async Task<StatsEvent> UnnumberedReadEventAsync(int userId, int seriesId, string title,
        DateTime at, CancellationToken ct, StatsEventType type = StatsEventType.ChaptersRead) =>
        new()
        {
            Type = type,
            UserId = userId,
            Timestamp = at,
            SeriesId = seriesId,
            // Same stable pick as everywhere else: see PickAsync.
            KavitaSeriesId = (await PickAsync(userId, seriesId, ct))?.KavitaSeriesId,
            SeriesKey = await SeriesKeyAsync(seriesId, title, ct),
            SeriesTitle = title,
            Value = 1
        };

    /// <summary>
    /// The one row to treat as a series' reading state, when more than one exists.
    /// <para>
    /// Duplicates per <c>SeriesId</c> are legal — two Kavita series can resolve to one local
    /// series — so every reader of this table has to order, and every one of them has to order
    /// the <em>same</em> way or they disagree about which row a series' progress lives in.
    /// <b>MaxChapter</b> is that key: it is forward-only, hence stable across ticks, and picking
    /// the furthest mark keeps a delta from being measured against a row that lags behind.
    /// <c>UpdatedAt</c> is explicitly wrong here — the Kavita pass restamps it on every row it
    /// touches, so the pick would flip between calls and re-count chapters into Rewind.
    /// </para>
    /// </summary>
    /// <remarks>
    /// Scoped to one user: duplicates per <c>SeriesId</c> are legal <em>within</em> a user, and across
    /// users they are the norm — two readers of the same series each own a row, and picking the
    /// furthest of the two would measure one person's delta against the other's mark. By
    /// <paramref name="userId"/> and not by the query filter, which hides the row when somebody's edit
    /// moves another reader's progress.
    /// </remarks>
    private async Task<ReadingState?> PickAsync(int userId, int seriesId, CancellationToken ct) =>
        await db.ReadingStates.IgnoreQueryFilters()
            .Where(r => r.UserId == userId && r.SeriesId == seriesId)
            .OrderByDescending(r => r.MaxChapter)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>Forward-only advance of an existing row, emitting the read events it implies.</summary>
    private async Task<Marks> AdvanceAsync(int userId, ReadingState state, string title, int? seriesId,
        double maxChapter, double maxVolume, DateTime now, CancellationToken ct, int? nativeCompletions = null,
        bool counted = false)
    {
        // Forward-only: Kavita rescans, boundary refinement shifts, mark-unread and re-reads in
        // the built-in reader can all move the number backwards — never let that spike (or
        // negate) the stats.
        var chapterDelta = (int)Math.Floor(maxChapter) - (int)Math.Floor(state.MaxChapter);
        // A native call counts the genuine completions above the old mark, which the floored gap
        // would hide for a decimal chapter (10.5 after 10). With none to count, the call is still
        // one completion when the whole-chapter mark moved.
        if (nativeCompletions is int native)
        {
            chapterDelta = counted ? 0 : native > 0 ? native : Math.Min(chapterDelta, 1);
        }
        var volumeDelta = (int)Math.Floor(maxVolume) - (int)Math.Floor(state.MaxVolume);
        var seriesKey = await SeriesKeyAsync(seriesId ?? state.SeriesId, title, ct);

        if (chapterDelta > 0)
        {
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.ChaptersRead,
                UserId = userId,
                Timestamp = now,
                SeriesId = seriesId ?? state.SeriesId,
                KavitaSeriesId = state.KavitaSeriesId,
                SeriesKey = seriesKey,
                SeriesTitle = title,
                Value = chapterDelta
            });
        }
        else if (volumeDelta > 0 && Math.Floor(maxChapter) <= 0)
        {
            // Volume-only series (no chapter numbering) — count whole volumes instead.
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.VolumesRead,
                UserId = userId,
                Timestamp = now,
                SeriesId = seriesId ?? state.SeriesId,
                KavitaSeriesId = state.KavitaSeriesId,
                SeriesKey = seriesKey,
                SeriesTitle = title,
                Value = volumeDelta
            });
        }

        var moved = maxChapter > state.MaxChapter;
        if (maxChapter > state.MaxChapter || maxVolume > state.MaxVolume)
        {
            state.MaxChapter = Math.Max(state.MaxChapter, maxChapter);
            state.MaxVolume = Math.Max(state.MaxVolume, maxVolume);
        }

        if ((moved || counted || volumeDelta > 0) && now > state.LastProgressAt)
        {
            state.LastProgressAt = now;
        }

        state.SeriesId = seriesId ?? state.SeriesId;

        var firstFinish = !state.Finished && await IsSeriesFinishedAsync(userId, state.SeriesId, state.MaxChapter, ct);
        if (firstFinish)
        {
            state.Finished = true;
        }

        // A reread: Finished is sticky, so a native completion that closes a whole new pass counts
        // again. The recomputed mark, not the stored one, because the stored mark never comes back
        // down and would call the first chapter of a reread a finish.
        var rereadFinish = !firstFinish && state.Finished && nativeCompletions is not null &&
                           state.SeriesId is int rereadId &&
                           await IsSeriesFinishedAsync(userId, rereadId, maxChapter, ct) &&
                           await IsNewPassAsync(userId, rereadId, ct);

        if (firstFinish || rereadFinish)
        {
            db.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.SeriesFinished,
                UserId = userId,
                Timestamp = now,
                SeriesId = state.SeriesId,
                KavitaSeriesId = state.KavitaSeriesId,
                SeriesKey = seriesKey,
                SeriesTitle = title
            });
        }

        state.Title = title;
        state.UpdatedAt = now;
        await db.SaveChangesAsync(ct);

        // Every native completion asks, since the chapters before the mark may be the last ones
        // filled in. Kavita reports the same series every tick, so its path asks only when the mark
        // moved, or a reader who set a finished series back to Reading would be overruled each tick.
        if (nativeCompletions is not null || moved || firstFinish)
        {
            await CompleteIfReadThroughAsync(userId, state, ct);
        }

        return new Marks(state.MaxChapter, state.MaxVolume);
    }

    private Task CompleteIfReadThroughAsync(int userId, ReadingState state, CancellationToken ct) =>
        state.Finished ? CompleteIfDoneAsync(userId, state.SeriesId, state.MaxChapter, ct) : Task.CompletedTask;

    /// <summary>
    /// Moves a finished series to <see cref="ReadingStatus.Completed"/> once every chapter its progress
    /// total counts is read (<see cref="SeriesCompletion.ReadThroughAsync"/>) and no further chapter is
    /// expected; the series page asks later when one was. Runs after the save, so
    /// the save hook's Reading promotion for the same read is already in. A failure only logs: the
    /// status must never cost the progress write.
    /// </summary>
    private async Task CompleteIfDoneAsync(int userId, int? seriesId, double mark, CancellationToken ct)
    {
        if (seriesId is not int sid || !await IsSeriesFinishedAsync(userId, sid, mark, ct))
        {
            return;
        }

        try
        {
            var series = await db.Series.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            var unmonitorSpecials = appSettings is not null &&
                                    await LibraryListRows.UnmonitorSpecialsAsync(appSettings, ct);
            if (series is not null &&
                await SeriesCompletion.ReadThroughAsync(db, userId, series, unmonitorSpecials, ct) &&
                !(outlooks is not null && ReleaseOutlookService.ExpectsMore(await outlooks.ForSeriesAsync(sid, ct))))
            {
                await db.PromoteToCompletedAsync(userId, sid, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not mark series {SeriesId} completed for user {UserId}", sid, userId);
        }
    }

    /// <summary>
    /// Whether every read chapter of the series was completed again since its last finish, or since the
    /// reader began reading it again when that is later, so the completion just saved closes a new pass.
    /// Re-marking only the last chapter leaves the rest dated before that finish and does not count.
    /// Chapters whose file was removed on purpose stay in the set, so cleaning up read files cannot
    /// shrink a pass to its last chapter, except one removed during the pass: nobody could read that
    /// again. Duplicate chapters sharing a number count once, by their latest completion,
    /// unless the numbers start over in each volume.
    /// <para>
    /// A series finished without an event (an import, a first sighting, legacy incognito) has no date to
    /// compare against, so the pass has to be a genuine read in Maki throughout instead.
    /// </para>
    /// </summary>
    private async Task<bool> IsNewPassAsync(int userId, int seriesId, CancellationToken ct)
    {
        var lastFinish = await db.StatsEvents.IgnoreQueryFilters()
            .Where(e => e.UserId == userId && e.SeriesId == seriesId && e.Type == StatsEventType.SeriesFinished)
            .MaxAsync(e => (DateTime?)e.Timestamp, ct);
        var reread = await db.UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.SeriesId == seriesId)
            .Select(s => s.RereadStartedAt)
            .FirstOrDefaultAsync(ct);
        var since = reread is null || lastFinish > reread ? lastFinish : reread;

        var rows = await (
                from p in db.ChapterProgress.IgnoreQueryFilters()
                join c in db.Chapters.IgnoreQueryFilters() on p.ChapterId equals c.Id
                where p.UserId == userId && p.SeriesId == seriesId && p.Completed && c.Number != null &&
                      (c.ChapterFileId != null || c.FileRemovedAt != null)
                select new { c.Number, c.Volume, p.CompletedAt, p.Watched, p.External, p.BulkMarked, p.PageCount, c.FileRemovedAt })
            .AsNoTracking()
            .ToListAsync(ct);
        rows.RemoveAll(r => r.FileRemovedAt > reread && !(r.CompletedAt > since));

        if (rows.Count == 0)
        {
            return false;
        }

        var restarts = await SeriesFinishRule.NumbersRestartAsync(db, seriesId, ct);
        return rows.GroupBy(r => (r.Number, Volume: restarts ? r.Volume : null)).All(g => since is DateTime last
            ? g.Max(r => r.CompletedAt) > last
            : g.Any(r => !r.Watched && !r.External && !r.BulkMarked && r.PageCount > 0));
    }

    /// <summary>
    /// The durable identity to stamp on an event. Falls back to the title key for a Kavita-only
    /// row, which has no local series to read provider ids off — the same fallback adoption uses,
    /// so the two halves of a removed-and-re-added series still meet.
    /// </summary>
    private async Task<string> SeriesKeyAsync(int? seriesId, string title, CancellationToken ct)
    {
        if (seriesId is not int sid)
        {
            return SeriesIdentity.ForTitle(title);
        }

        var row = await db.Series.AsNoTracking()
            .Where(s => s.Id == sid)
            .Select(s => new { s.Title, s.MangaBakaId, s.MangaDexUuid, s.AniListId, s.MalId })
            .FirstOrDefaultAsync(ct);

        return row is null
            ? SeriesIdentity.ForTitle(title)
            : SeriesIdentity.For(new Series
            {
                Title = row.Title,
                MangaBakaId = row.MangaBakaId,
                MangaDexUuid = row.MangaDexUuid,
                AniListId = row.AniListId,
                MalId = row.MalId
            });
    }

    /// <summary>
    /// "Finished" = the reader reached the highest chapter Maki knows for a series whose
    /// publication status is Completed. Unmatched Kavita series can never finish (no local
    /// chapter list to compare against), which is fine. Where the numbers start over in each volume the mark
    /// cannot tell the volumes apart, so the reader's finished chapters of the last one are asked instead.
    /// </summary>
    private async Task<bool> IsSeriesFinishedAsync(int userId, int? localSeriesId, double maxChapter, CancellationToken ct)
    {
        if (localSeriesId is not int sid || maxChapter <= 0)
        {
            return false;
        }

        var status = await db.Series.Where(s => s.Id == sid)
            .Select(s => (SeriesStatus?)s.Status).FirstOrDefaultAsync(ct);
        if (status != SeriesStatus.Completed)
        {
            return false;
        }

        var end = await SeriesFinishRule.EndAsync(db, sid, ct);
        if (end.PerVolume)
        {
            var last = end.Volume;
            maxChapter = (double)(await (
                    from p in db.ChapterProgress.IgnoreQueryFilters()
                    join c in db.Chapters.IgnoreQueryFilters() on p.ChapterId equals c.Id
                    where p.UserId == userId && p.SeriesId == sid && p.Completed && c.Volume == last && c.Number != null
                    orderby c.Number descending
                    select c.Number)
                .FirstOrDefaultAsync(ct) ?? 0);
        }

        return SeriesFinishRule.Closes(status, maxChapter, end.Number);
    }

    /// <summary>
    /// Runs a merge under the gate, retrying once if a concurrent writer won the race to insert
    /// the same row (the unique index rejects it). The retry re-reads from scratch, so the
    /// forward-only merge simply folds into whatever the winner wrote.
    /// </summary>
    private async Task<T> WithGateAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (!await gate.Lock.WaitAsync(GateTimeout, ct))
        {
            throw new TimeoutException("Timed out waiting for the reading-progress lock");
        }

        try
        {
            try
            {
                return await action();
            }
            catch (DbUpdateException e) when (DbErrors.IsUniqueViolation(e))
            {
                logger.LogDebug("Reading-state merge lost a race, retrying: {Error}", e.Message);
                db.ChangeTracker.Clear();
                return await action();
            }
        }
        finally
        {
            gate.Lock.Release();
        }
    }
}
