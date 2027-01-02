using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Parsing;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Opt-in write-back: after a chapter is finished in the built-in reader, or marked read in bulk
/// from the series page, mark it read in Kavita too, so both apps agree.
/// <para>
/// Gated on the series having an <em>adopted</em> <see cref="ReadingState"/> row — one whose
/// KavitaSeriesId is set. That is the sharpest edge in the feature: the echo (push to Kavita,
/// read it back on the next scrobble tick) is harmless only because it lands in the same
/// forward-only row and yields a delta of zero. Pushing for a series whose Kavita counterpart
/// Maki has not matched would land the echo in a <em>different</em> row and double-count every
/// chapter into Rewind.
/// </para>
/// <para>Best-effort throughout: a failure here must never fail the reader's own progress write.</para>
/// </summary>
public class KavitaProgressPusher(
    IServiceScopeFactory scopeFactory,
    SettingsService settings,
    IUserSettingsStore userSettings,
    KavitaUserResolver kavitaUser,
    KavitaClient kavita,
    VolumeBoundaryService volumeBoundaries,
    ILogger<KavitaProgressPusher> logger)
{
    /// <summary>
    /// How long a bulk mark waits before Kavita hears of it. Its Undo is on screen for 30 seconds, or 75 with
    /// Notification timing on Longer (<c>frontend/src/lib/toast.tsx</c>), and stands still while the pointer is on it.
    /// </summary>
    internal static readonly TimeSpan UndoWindow = TimeSpan.FromMinutes(2);

    private readonly Lock _gate = new();
    private Task _last = Task.CompletedTask;

    /// <summary>
    /// Fire-and-forget: the reader's HTTP response must not wait on Kavita. One push at a time, in the order they
    /// were queued: Kavita can lose progress when two writes for one user overlap (Kareadita/Kavita#4996).
    /// </summary>
    /// <param name="userId">
    /// Who read the chapter. The push only happens when this is the user Kavita is bound to: the echo
    /// that comes back on the next tick lands in <em>their</em> forward-only row and yields a delta of
    /// zero, which is the only reason the round trip is harmless. Pushing somebody else's read would
    /// land the echo in a different row and count every chapter into Rewind twice.
    /// </param>
    /// <param name="chapterIds">The chapters that were read; Kavita gets one write for all of them.</param>
    public virtual void QueuePush(int userId, int seriesId, IReadOnlyCollection<int> chapterIds)
    {
        lock (_gate)
        {
            var before = _last;
            _last = Task.Run(async () =>
            {
                await before;
                try
                {
                    await PushAsync(userId, seriesId, chapterIds, CancellationToken.None);
                }
                catch (Exception e)
                {
                    logger.LogWarning("Kavita progress push-back failed for series {SeriesId}: {Error}",
                        seriesId, e.Message);
                }
            });
        }
    }

    /// <summary>
    /// <see cref="QueuePush"/> for a mark that can still be undone: it goes out once <see cref="UndoWindow"/> has
    /// passed, with the chapters that are still read by then. Kavita would report an undone one back as read, and
    /// the next sync would mark it here again. Held in memory only, so a restart in that time drops it.
    /// </summary>
    public virtual void QueuePushAfterUndo(int userId, int seriesId, IReadOnlyCollection<int> chapterIds) =>
        _ = Task.Run(async () =>
        {
            await UndoWindowAsync();
            QueuePush(userId, seriesId, chapterIds);
        });

    /// <summary>Overridden by tests to end the wait.</summary>
    internal virtual Task UndoWindowAsync() => Task.Delay(UndoWindow);

    /// <summary>Overridden by tests to see what runs, and when.</summary>
    internal virtual async Task PushAsync(int userId, int seriesId, IReadOnlyCollection<int> chapterIds, CancellationToken ct)
    {
        if (await kavitaUser.ResolveAsync(ct) != userId)
        {
            return;
        }

        if (await userSettings.GetAsync(userId, SettingKeys.ReaderPushToKavita, ct) != "true")
        {
            return;
        }

        var url = await settings.GetAsync(SettingKeys.KavitaUrl, ct);
        var apiKey = await settings.GetAsync(SettingKeys.KavitaApiKey, ct);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(apiKey))
        {
            return;
        }

        int kavitaSeriesId;
        List<KavitaPushPlan.LocalChapter> local;
        HashSet<int> read;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            if (await KavitaNumberHold.HoldsAsync(db, seriesId, ct)) return;
            // Ordered by MaxChapter for the same reason every other reader of this table is:
            // duplicates per SeriesId are legal, and an unordered First would push into a
            // different Kavita series between calls — see ReadingProgressService.PickAsync.
            var matched = await db.ReadingStates
                .Where(r => r.UserId == userId && r.SeriesId == seriesId && r.KavitaSeriesId != null)
                .OrderByDescending(r => r.MaxChapter)
                .ThenByDescending(r => r.Id)
                .Select(r => r.KavitaSeriesId)
                .FirstOrDefaultAsync(ct);
            if (matched is not int id)
            {
                // Not matched to Kavita (yet). Silent: this is the normal state for a series
                // Kavita has never reported, and pushing anyway is what would double-count.
                return;
            }

            // An Undo or a mark-unread may have come in since this was queued.
            read = await db.ChapterProgress
                .Where(p => p.UserId == userId && chapterIds.Contains(p.ChapterId) && p.Completed && !p.Watched)
                .Select(p => p.ChapterId)
                .ToHashSetAsync(ct);
            if (read.Count == 0)
            {
                return;
            }

            kavitaSeriesId = id;
            local = await LocalChaptersAsync(db, userId, seriesId, ct);
        }

        var volumes = await kavita.GetVolumesAsync(url, apiKey, kavitaSeriesId, ct);
        var targets = KavitaPushPlan.For(volumes, local, read,
            await volumeBoundaries.ForSeriesAsync(userId, seriesId, ct));
        if (targets.Count == 0)
        {
            logger.LogDebug("Nothing to mark read in Kavita for series {SeriesId}", seriesId);
            return;
        }

        var whole = targets.Where(t => t.Whole).ToList();
        if (whole.Count > 1)
        {
            await kavita.MarkChaptersReadAsync(url, apiKey, kavitaSeriesId, whole.Select(t => t.ChapterId).ToList(), ct);
        }

        var single = whole.Count > 1 ? targets.Where(t => !t.Whole).ToList() : targets;
        if (single.Count > 0)
        {
            var libraryId = await kavita.GetSeriesLibraryIdAsync(url, apiKey, kavitaSeriesId, ct) ?? 0;
            foreach (var target in single)
            {
                await kavita.SaveReadingProgressAsync(url, apiKey, libraryId, kavitaSeriesId,
                    target.VolumeId, target.ChapterId, target.Page, ct);
            }
        }

        logger.LogInformation("Sent the reading of {Count} chapter(s) to Kavita for series {SeriesId}",
            targets.Count, seriesId);
    }

    private static async Task<List<KavitaPushPlan.LocalChapter>> LocalChaptersAsync(
        MakiDbContext db, int userId, int seriesId, CancellationToken ct)
    {
        var chapters = await db.Chapters.AsNoTracking()
            .Where(c => c.SeriesId == seriesId)
            .Select(c => new
            {
                c.Id, c.Number, c.Volume, c.Language, c.IsOneShot, c.ChapterFileId,
                RelativePath = c.ChapterFile != null ? c.ChapterFile.RelativePath : null,
                Completed = db.ChapterProgress.Any(p => p.UserId == userId && p.ChapterId == c.Id && p.Completed),
            })
            .ToListAsync(ct);

        return chapters.ConvertAll(c => new KavitaPushPlan.LocalChapter(
            c.Id, c.Number, c.Volume, c.Language, c.IsOneShot, c.ChapterFileId,
            c.RelativePath is { } path && ReleaseNameParser.ParseFileName(path) is { IsVolume: true, Volume: { } from } file
                ? (from, file.VolumeEnd ?? from)
                : null,
            c.Completed));
    }
}
