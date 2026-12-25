using Maki.Core.Entities;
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
    public sealed record ImportedSeries(int SeriesId, string Title, int Marked, decimal Chapter);

    private sealed record Match(int SeriesId, string Title, RemoteListEntry Entry);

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
    public async Task<IReadOnlyList<ImportedSeries>> ImportAsync(
        int userId, bool allRootFolders, bool ownsKavita, IScrobbleTracker tracker,
        Func<Task<bool>> enabled, CancellationToken ct)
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

        var imported = new List<ImportedSeries>();
        foreach (var chunk in (await MatchAsync(userId, allRootFolders, ownsKavita, tracker.Name, entries, ct)).Chunk(200))
        {
            var unread = await UnreadAsync(userId, chunk, ct);
            foreach (var match in chunk)
            {
                ct.ThrowIfCancellationRequested();
                var chapters = unread[match.SeriesId].Where(c => c.Number <= match.Entry.Chapters!.Value).ToList();
                if (chapters.Count == 0)
                {
                    continue;
                }

                try
                {
                    if (await ApplyAsync(userId, match, chapters, ct) is { } result)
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
        var mapped = new Dictionary<int, string>();
        if (ownsKavita)
        {
            var rows = await (
                    from r in db.ReadingStates
                    join m in db.ScrobbleMappings on r.KavitaSeriesId equals m.KavitaSeriesId
                    where r.UserId == userId && m.UserId == userId && m.Service == service && r.SeriesId != null
                    orderby r.MaxChapter, r.Id
                    select new { SeriesId = r.SeriesId!.Value, m.RemoteId })
                .ToListAsync(ct);
            foreach (var row in rows)
            {
                mapped[row.SeriesId] = row.RemoteId;
            }
        }

        var matches = new List<Match>();
        foreach (var s in series)
        {
            var remoteId = mapped.TryGetValue(s.Id, out var saved)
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
            if (!string.IsNullOrEmpty(remoteId) && entries.TryGetValue(remoteId, out var entry))
            {
                matches.Add(new Match(s.Id, s.Title, entry));
            }
        }

        return matches;
    }

    /// <summary>Numbered chapters the reader has neither read nor marked unread, by series.</summary>
    private async Task<ILookup<int, UnreadChapter>> UnreadAsync(
        int userId, IReadOnlyCollection<Match> matches, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var ids = matches.Select(m => m.SeriesId).ToList();

        // Numbers are compared by the caller: EF's SQLite provider cannot compare decimals.
        return (await db.Chapters.IgnoreQueryFilters().AsNoTracking()
                .Where(c => ids.Contains(c.SeriesId) && c.Number != null &&
                            !db.ChapterProgress.IgnoreQueryFilters().Any(p =>
                                p.UserId == userId && p.ChapterId == c.Id && (p.Completed || p.UnreadAt != null)))
                .Select(c => new { c.SeriesId, c.Id, Number = c.Number!.Value })
                .ToListAsync(ct))
            .ToLookup(c => c.SeriesId, c => new UnreadChapter(c.Id, c.Number));
    }

    private async Task<ImportedSeries?> ApplyAsync(
        int userId, Match match, IReadOnlyList<UnreadChapter> chapters, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var remote = match.Entry.Chapters!.Value;

        var states = await db.ReadingStates.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.UserId == userId && r.SeriesId == match.SeriesId)
            .Select(r => new { r.MaxChapter, r.WithdrawnChapter })
            .ToListAsync(ct);
        if (states.Any(s => s.WithdrawnChapter is { } withdrawn && (int)Math.Floor(withdrawn) == remote))
        {
            // Maki's own push of a chapter that has been removed since, not reading.
            return null;
        }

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
        var readFurther = remote > states.Select(s => s.MaxChapter).DefaultIfEmpty(0).Max();
        var resumes = held is null &&
                      (status == ReadingStatus.PlanToRead ||
                       (readFurther && !(status == ReadingStatus.Completed && match.Entry.Status == ScrobbleStatus.Completed)));

        // The save hook moves any read series to Reading. Chapters filled in behind the mark are no reason
        // to undo a hold, a drop or a finish, and neither is a series the tracker itself has on hold.
        var marked = 0;
        using (resumes ? null : db.MovingReads())
        {
            marked = await MarkAsync(db, userId, match.SeriesId, chapters, ct);
        }

        // From here on the chapters no longer show as unread, so no later sync would come back for the rest.
        var progress = scope.ServiceProvider.GetRequiredService<ReadingProgressService>();
        var top = chapters.Max(c => c.Number);
        await progress.ImportSilentAsync(
            userId, match.SeriesId, kavitaSeriesId: null, match.Title, (double)top, 0, CancellationToken.None);
        if (held is { } hold && status == ReadingStatus.PlanToRead)
        {
            // Without it the series reads as unstarted here and goes to the reader's other trackers as Reading.
            await scope.ServiceProvider.GetRequiredService<ReadingStatusService>()
                .SetAsync(userId, [match.SeriesId], hold, auto: false, CancellationToken.None);
        }

        return new ImportedSeries(match.SeriesId, match.Title, marked, top);
    }

    private static async Task<int> MarkAsync(
        MakiDbContext db, int userId, int seriesId, IReadOnlyList<UnreadChapter> chapters, CancellationToken ct)
    {
        var ids = chapters.Select(c => c.Id).ToList();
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
                row.Completed = true;
                row.UpdatedAt = now;
            }
            else
            {
                continue;
            }

            marked++;
        }

        await db.SaveChangesAsync(ct);
        return marked;
    }
}
