using Maki.Core.Entities;
using Maki.Core.Parsing;
using Maki.Core.Recommendations;
using Maki.Core.Scrobbling;
using Maki.Data;
using Microsoft.EntityFrameworkCore;

namespace Maki.Api.Services;

/// <summary>
/// Marks chapters read up to the number a tracker reports, for readers who switched that on per tracker.
/// The opposite direction of the push in <see cref="ScrobbleService"/>, which runs it at the end of a sync.
/// <para>
/// Only ever adds reads. A chapter the reader marked unread stays unread, and the reading mark rises
/// through <see cref="ReadingProgressService.ImportSilentAsync"/>, so nothing lands in Rewind: a tracker
/// says how far somebody got, not when.
/// </para>
/// </summary>
public class TrackerProgressImportService(
    IServiceScopeFactory scopes, ILogger<TrackerProgressImportService> logger)
{
    /// <param name="Marked">Chapters that went from unread to read.</param>
    /// <param name="Chapter">The furthest of them.</param>
    /// <param name="KavitaSeriesId">Set when pushes for this series go through its Kavita mapping.</param>
    public sealed record ImportedSeries(
        int SeriesId, string Title, int Marked, decimal Chapter, RemoteListEntry Entry, int? KavitaSeriesId);

    /// <param name="UpTo">The number to mark up to: the tracker's, or less when Maki put it there.</param>
    private sealed record Match(
        int SeriesId, string Title, RemoteListEntry Entry, int UpTo, double Mark, int? KavitaSeriesId);

    private sealed record UnreadChapter(int Id, decimal Number);

    /// <summary>
    /// Reads the tracker's list and applies it. Throws what the tracker throws; a series that fails on its
    /// own is logged and left for the next sync.
    /// </summary>
    /// <param name="ownsKavita">
    /// Whether Kavita's series mappings are this reader's. Pushes for a series Kavita reports go to the entry
    /// it was mapped to, which the reader may have corrected or ignored, so the import reads that same entry.
    /// </param>
    /// <param name="enabled">Asked again once the list is in, since reading a long one takes a while.</param>
    /// <param name="skip">Library series to leave for a later sync.</param>
    public async Task<IReadOnlyList<ImportedSeries>> ImportAsync(
        int userId, bool allRootFolders, bool ownsKavita, IScrobbleTracker tracker,
        Func<Task<bool>> enabled, CancellationToken ct, IReadOnlySet<int>? skip = null)
    {
        var list = await tracker.ReadListAsync(userId, TrackerListPolicy.Statuses, ct);
        var entries = list.Entries
            .Where(e => e.Chapters is > 0 && !string.IsNullOrEmpty(e.RemoteId))
            .GroupBy(e => e.RemoteId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.MaxBy(e => e.Chapters)!, StringComparer.OrdinalIgnoreCase);
        if (entries.Count == 0 || !await enabled())
        {
            return [];
        }

        var matches = (await MatchAsync(userId, allRootFolders, ownsKavita, tracker.Name, entries, ct))
            .Where(m => m.UpTo > 0 && skip?.Contains(m.SeriesId) != true);
        var imported = new List<ImportedSeries>();
        foreach (var chunk in matches.Chunk(200))
        {
            var unread = await UnreadAsync(userId, chunk.Select(m => m.SeriesId).ToList(), ct);
            foreach (var match in chunk)
            {
                ct.ThrowIfCancellationRequested();
                if (!unread[match.SeriesId].Any(c => c.Number <= match.UpTo))
                {
                    continue;
                }

                try
                {
                    if (await ApplyAsync(userId, match, ct) is { } result)
                    {
                        imported.Add(result);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(e, "Could not import {Service} progress on series {SeriesId} for user {UserId}",
                        tracker.Name, match.SeriesId, userId);
                }
            }
        }

        return imported;
    }

    private async Task<List<Match>> MatchAsync(
        int userId, bool allRootFolders, bool ownsKavita, string service,
        Dictionary<string, RemoteListEntry> entries, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders);

        var series = await db.Series.AsNoTracking()
            .Where(s => s.Incognito == IncognitoMode.Off)
            .Select(s => new { s.Id, s.Title, s.MalId, s.AniListId, s.MangaBakaId, s.KitsuId, s.MangaUpdatesId })
            .ToListAsync(ct);

        // Two Kavita series can be one library series; the furthest row is the one that counts.
        var states = (await db.ReadingStates.AsNoTracking()
                .Where(r => r.UserId == userId && r.SeriesId != null)
                .OrderBy(r => r.MaxChapter).ThenBy(r => r.Id)
                .Select(r => new { SeriesId = r.SeriesId!.Value, r.MaxChapter, r.KavitaSeriesId })
                .ToListAsync(ct))
            .GroupBy(r => r.SeriesId)
            .ToDictionary(g => g.Key, g => (
                Mark: g.Last().MaxChapter,
                Kavita: ownsKavita ? g.LastOrDefault(r => r.KavitaSeriesId != null)?.KavitaSeriesId : null));
        var mapped = ownsKavita
            ? await db.ScrobbleMappings.AsNoTracking()
                .Where(m => m.UserId == userId && m.Service == service)
                .ToDictionaryAsync(m => m.KavitaSeriesId, m => m.RemoteId, ct)
            : [];
        var pushed = (await db.TrackerPushes.AsNoTracking()
                .Where(p => p.UserId == userId && p.Service == service)
                .ToListAsync(ct))
            .ToDictionary(p => p.RemoteId, StringComparer.OrdinalIgnoreCase);

        var matches = new List<Match>();
        foreach (var s in series)
        {
            var (mark, kavitaSeriesId) = states.GetValueOrDefault(s.Id);
            var remoteId = kavitaSeriesId is { } kavita && mapped.TryGetValue(kavita, out var saved)
                ? saved
                : service switch
                {
                    "mal" => s.MalId?.ToString(),
                    "anilist" => s.AniListId?.ToString(),
                    "mangabaka" => s.MangaBakaId?.ToString(),
                    "kitsu" => s.KitsuId?.ToString(),
                    "mangaupdates" => s.MangaUpdatesId,
                    _ => null,
                };
            if (string.IsNullOrEmpty(remoteId) || !entries.TryGetValue(remoteId, out var entry))
            {
                continue;
            }

            // Still the number Maki sent: only what it replaced was read elsewhere.
            var upTo = entry.Chapters!.Value;
            if (pushed.TryGetValue(remoteId, out var own) && own.Chapter == upTo)
            {
                upTo = own.Before;
            }

            matches.Add(new Match(s.Id, s.Title, entry, upTo, mark, kavitaSeriesId));
        }

        return matches;
    }

    /// <summary>
    /// Deletes what Maki noted of its own writes to one tracker. For when the reader leaves that account: the
    /// numbers say nothing about another one. Not for a login renewed on the same account, where they still hold.
    /// </summary>
    public static Task ForgetPushesAsync(MakiDbContext db, int userId, string service, CancellationToken ct) =>
        db.TrackerPushes.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Service == service).ExecuteDeleteAsync(ct);

    /// <summary>Numbered chapters the reader has neither read nor marked unread, by series.</summary>
    private async Task<ILookup<int, UnreadChapter>> UnreadAsync(
        int userId, IReadOnlyCollection<int> seriesIds, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();

        // Where the numbers start over in each volume, a tracker's "10" can mean any volume's chapter 10, or the
        // tenth of them all, so nothing is taken from it.
        var restarting = (await db.Chapters.IgnoreQueryFilters().AsNoTracking()
                .Where(c => seriesIds.Contains(c.SeriesId) && c.Number == 1 && c.Volume != null)
                .Select(c => new { c.SeriesId, c.Number, c.Volume, c.Language })
                .ToListAsync(ct))
            .GroupBy(c => c.SeriesId)
            .Where(g => VolumeNumbering.Restarts(g.Select(c => (c.Number, c.Volume, c.Language))))
            .Select(g => g.Key)
            .ToHashSet();
        var ids = seriesIds.Where(id => !restarting.Contains(id)).ToList();

        // Numbers are compared by the caller: EF's SQLite provider cannot compare decimals.
        return (await db.Chapters.IgnoreQueryFilters().AsNoTracking()
                .Where(c => ids.Contains(c.SeriesId) && c.Number != null &&
                            !db.ChapterProgress.IgnoreQueryFilters().Any(p =>
                                p.UserId == userId && p.ChapterId == c.Id && (p.Completed || p.UnreadAt != null)))
                .Select(c => new { c.SeriesId, c.Id, Number = c.Number!.Value })
                .ToListAsync(ct))
            .ToLookup(c => c.SeriesId, c => new UnreadChapter(c.Id, c.Number));
    }

    private async Task<ImportedSeries?> ApplyAsync(int userId, Match match, CancellationToken ct)
    {
        // Asked again: the chunk's answer is as old as the series before this one took.
        var chapters = (await UnreadAsync(userId, [match.SeriesId], ct))[match.SeriesId]
            .Where(c => c.Number <= match.UpTo)
            .ToList();
        if (chapters.Count == 0)
        {
            return null;
        }

        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var status = await db.UserSeriesStates.IgnoreQueryFilters()
            .Where(s => s.UserId == userId && s.SeriesId == match.SeriesId)
            .Select(s => (ReadingStatus?)s.Status)
            .FirstOrDefaultAsync(ct) ?? ReadingStatus.PlanToRead;
        ReadingStatus? held = match.Entry.Status switch
        {
            ScrobbleStatus.Paused => ReadingStatus.OnHold,
            ScrobbleStatus.Dropped => ReadingStatus.Dropped,
            _ => null,
        };
        var top = chapters.Max(c => c.Number);
        var readFurther = (double)top > match.Mark;
        var resumes = held is null &&
                      (status == ReadingStatus.PlanToRead ||
                       (readFurther && !(status == ReadingStatus.Completed && match.Entry.Status == ScrobbleStatus.Completed)));

        // The mark first: if it fails, the chapters are still unread and the next sync tries again.
        var progress = scope.ServiceProvider.GetRequiredService<ReadingProgressService>();
        await progress.ImportSilentAsync(
            userId, match.SeriesId, kavitaSeriesId: null, match.Title, (double)top, 0, ct);

        // The save hook moves any read series to Reading. Chapters filled in behind the mark are no reason
        // to undo a hold, a drop or a finish, and neither is a series the tracker itself has on hold.
        int marked;
        using (resumes ? null : db.MovingReads())
        {
            marked = await MarkAsync(db, userId, match.SeriesId, chapters, ct);
        }

        if (marked == 0)
        {
            return null;
        }

        // Again, now that the chapters are read: this is what moves a finished series to Completed.
        await progress.ImportSilentAsync(
            userId, match.SeriesId, kavitaSeriesId: null, match.Title, (double)top, 0, ct);
        if (held is { } hold && status == ReadingStatus.PlanToRead)
        {
            // Without it the series reads as unstarted here and goes to the reader's other trackers as Reading.
            await scope.ServiceProvider.GetRequiredService<ReadingStatusService>()
                .SetAsync(userId, [match.SeriesId], hold, auto: false, ct);
        }

        return new ImportedSeries(match.SeriesId, match.Title, marked, top, match.Entry, match.KavitaSeriesId);
    }

    private static async Task<int> MarkAsync(
        MakiDbContext db, int userId, int seriesId, IReadOnlyList<UnreadChapter> chapters, CancellationToken ct)
    {
        var ids = chapters.Select(c => c.Id).ToList();

        // Takes the write lock before reading, so a chapter marked unread meanwhile is seen as unread.
        await using var transaction =
            await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var existing = await db.ChapterProgress.IgnoreQueryFilters()
            .Where(p => p.UserId == userId && p.SeriesId == seriesId && ids.Contains(p.ChapterId))
            .ToDictionaryAsync(p => p.ChapterId, ct);

        var now = DateTime.UtcNow;
        var marked = 0;
        foreach (var id in ids)
        {
            if (!existing.TryGetValue(id, out var row))
            {
                // The Kavita and Mihon imports' row: PageCount 0 is how later code knows an import.
                db.ChapterProgress.Add(new ChapterProgress
                {
                    UserId = userId,
                    SeriesId = seriesId,
                    ChapterId = id,
                    PageIndex = 0,
                    PageCount = 0,
                    Completed = true,
                    BulkMarked = true,
                    External = true,
                    StartedAt = now,
                    UpdatedAt = now,
                });
            }
            else if (!row.Completed && row.UnreadAt is null)
            {
                // Half read here, finished elsewhere. The position stays; the finish is not a read Maki saw.
                row.Completed = true;
                row.BulkMarked = true;
                row.External = true;
                row.UpdatedAt = now;
            }
            else
            {
                continue;
            }

            marked++;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return marked;
    }
}
