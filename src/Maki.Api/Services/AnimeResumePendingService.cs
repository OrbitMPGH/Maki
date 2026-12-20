using Maki.Api.Controllers;

namespace Maki.Api.Services;

public class AnimeResumePendingService(IServiceScopeFactory scopes, ILogger<AnimeResumePendingService> logger) {
    public async Task ApplyAsync(int seriesId, CancellationToken ct) {
        List<(int UserId, double PendingTo)> pending;
        using (var scope = scopes.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            pending = (await db.UserSeriesStates.IgnoreQueryFilters().AsNoTracking()
                    .Where(s => s.SeriesId == seriesId && s.AnimeWatchPendingTo != null)
                    .Select(s => new { s.UserId, s.AnimeWatchPendingTo })
                    .ToListAsync(ct))
                .Select(s => (s.UserId, s.AnimeWatchPendingTo!.Value))
                .ToList();
        }
        foreach (var (userId, pendingTo) in pending)
            try { await ApplyForUserAsync(seriesId, userId, (decimal)pendingTo, ct); } catch (Exception ex) when (ex is not OperationCanceledException) {
                logger.LogWarning(ex, "Could not apply the pending anime watch mark on series {SeriesId} for user {UserId}", seriesId, userId);
            }
    }

    async Task ApplyForUserAsync(int seriesId, int userId, decimal pendingTo, CancellationToken ct) {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        db.Scope.SetUser(userId, allRootFolders: true);

        var chapterIds = (await db.Chapters.AsNoTracking().Where(c => c.SeriesId == seriesId && c.Number != null)
                .Select(c => new { c.Id, c.Number })
                .ToListAsync(ct))
            .Where(c => c.Number <= pendingTo)
            .OrderBy(c => c.Number)
            .Select(c => c.Id)
            .Take(ReaderController.MaxBulkChapters)
            .ToList();

        if (chapterIds.Count > 0)
            await scope.ServiceProvider.GetRequiredService<ReaderService>().MarkWatchedAsync(chapterIds, ct);
        var state = await db.UserSeriesStates.FirstAsync(s => s.SeriesId == seriesId, ct);
        state.AnimeWatchPendingTo = null;
        state.UpdatedAt = UtcNow;
        await db.SaveChangesAsync(ct);
    }
}
