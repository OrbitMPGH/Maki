namespace Maki.Api.Services;

public class ReadingAwareQueueBump(IServiceScopeFactory scopeFactory, EventBroadcaster events, TimeProvider time, ILogger<ReadingAwareQueueBump> logger) {
    public const int DownloadsAhead = 1;
    public const int BumpCount = 3;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    private readonly ConcurrentDictionary<int, (int ChapterId, DateTime At)> _lastLook = new();
    public void Notify(int seriesId, int chapterId) {
        if (!Due(seriesId, chapterId)) return;
        _ = Task.Run(async () => {
            try { await BumpAsync(seriesId, chapterId, CancellationToken.None); } catch (Exception e) { logger.LogWarning(e, "Reading-aware queue bump for series {SeriesId} failed", seriesId); }
        });
    }

    internal bool Due(int seriesId, int chapterId) {
        var now = time.GetUtcNow().UtcDateTime;
        var due = false;
        _lastLook.AddOrUpdate(
            seriesId,
            _ => { due = true; return (chapterId, now); },
            (_, last) => {
                due = last.ChapterId != chapterId || now - last.At >= Window;
                return due ? (chapterId, now) : last;
            });
        return due;
    }

    public async Task<int> BumpAsync(int seriesId, int chapterId, CancellationToken ct) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var chapters = await db.Chapters.AsNoTracking().Where(c => c.SeriesId == seriesId)
            .Select(c => new { c.Id, c.Number, c.Volume, c.Language, HasFile = c.ChapterFileId != null })
            .ToListAsync(ct);
        var reading = chapters.FirstOrDefault(c => c.Id == chapterId);
        if (reading?.Number is not { } place || !reading.HasFile) return 0;
        // Another language's copies are other chapters to the reader (ReaderService.NeighboursAsync).
        chapters = chapters.Where(c => c.Language == reading.Language).ToList();
        var candidates = await db.DownloadQueue
            .Where(q => q.SeriesId == seriesId && q.Protocol == AcquisitionProtocol.Scraper && q.ChapterId != null &&
                        (q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited))
            .Select(q => new { q.Id, ChapterId = q.ChapterId!.Value })
            .ToListAsync(ct);
        if (candidates.Count == 0) return 0;
        var byId = chapters.ToDictionary(c => c.Id);
        var nextRows = ChapterOrder.Sort(
                candidates.Where(q => byId.TryGetValue(q.ChapterId, out var c) && !c.HasFile && c.Number > place),
                q => byId[q.ChapterId].Number, q => byId[q.ChapterId].Volume, q => q.Id)
            .Take(BumpCount)
            .ToList();
        if (nextRows.Count == 0) return 0;
        // Only what the reader can get through before the first queued gap counts as ahead, and
        // distinct numbers, so two copies of one chapter count once.
        var gap = byId[nextRows[0].ChapterId].Number!.Value;
        var ahead = chapters.Where(c => c.HasFile && c.Number is { } n && n > place && n < gap).Select(c => c.Number!.Value)
            .Distinct()
            .Count();
        if (ahead > DownloadsAhead) return 0;
        var next = nextRows.Select(q => q.Id).ToList();
        var front = await db.DownloadQueue
            .Where(q => q.Protocol == AcquisitionProtocol.Scraper &&
                        (q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited))
            .OrderBy(q => q.Priority)
            .ThenBy(q => q.SortOrder)
            .ThenBy(q => q.QueuedAt)
            .Select(q => new { q.Id, q.SortOrder })
            .Take(next.Count)
            .ToListAsync(ct);
        if (front.Select(q => q.Id).SequenceEqual(next)) return 0;
        // Below the lowest SortOrder in the queue, so nobody else is renumbered, and into the High
        // class, so a backlog row the reader is about to reach passes new releases too. A row a worker
        // claimed since the read no longer matches the status filter and keeps its place.
        var floor = await db.DownloadQueue
            .Where(q => q.Protocol == AcquisitionProtocol.Scraper &&
                        (q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited))
            .MinAsync(q => (int?)q.SortOrder, ct) ?? 0;
        var moved = 0;
        for (var i = 0; i < next.Count; i++) {
            var id = next[i];
            var order = floor - next.Count + i;
            moved += await db.DownloadQueue
                .Where(q => q.Id == id && (q.Status == QueueStatus.Queued || q.Status == QueueStatus.RateLimited))
                .ExecuteUpdateAsync(s => s.SetProperty(q => q.SortOrder, order).SetProperty(q => q.Priority, QueuePriority.High), ct);
        }
        if (moved > 0) {
            logger.LogDebug("Moved {Count} queued chapters of series {SeriesId} to the front for a reader nearing the end", moved, seriesId);
            await events.QueueReordered(seriesId);
        }
        return moved;
    }
}
