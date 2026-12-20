namespace Maki.Api.Services;

public class ReadingStatusService(MakiDbContext db) {
    public async Task<List<int>> SetAsync(int userId, IReadOnlyCollection<int> seriesIds, ReadingStatus status, bool auto, CancellationToken ct) {
        for (var attempt = 0; ; attempt++)
            try { return await SetCoreAsync(userId, seriesIds, status, auto, ct); } catch (DbUpdateException) when (attempt == 0) {
                // A first read inserted the row between the read and the insert here; go again as an update.
                db.ChangeTracker.Clear();
            }
    }

    private async Task<List<int>> SetCoreAsync(int userId, IReadOnlyCollection<int> seriesIds, ReadingStatus status, bool auto, CancellationToken ct) {
        var changed = new List<int>();
        if (seriesIds.Count == 0) return changed;
        var now = DateTime.UtcNow;
        var existing = await db.UserSeriesStates.IgnoreQueryFilters().Where(s => s.UserId == userId && seriesIds.Contains(s.SeriesId))
            .ToListAsync(ct);
        var touched = false;
        foreach (var state in existing) {
            if (state.Status == status && state.StatusAuto == auto && (auto || state.StatusChangedAt is not null)) continue;
            if (state.Status != status) changed.Add(state.SeriesId);
            state.Status = status;
            state.StatusAuto = auto;
            state.StatusChangedAt = now;
            state.UpdatedAt = now;
            touched = true;
        }
        if (status != ReadingStatus.PlanToRead || !auto) {
            var missing = seriesIds.Except(existing.Select(s => s.SeriesId)).ToList();
            if (missing.Count > 0) {
                db.UserSeriesStates.AddRange(missing.Select(
        seriesId => new UserSeriesState { UserId = userId, SeriesId = seriesId, Status = status, StatusAuto = auto, StatusChangedAt = now, UpdatedAt = now}));
                touched = true;
                if (status != ReadingStatus.PlanToRead) changed.AddRange(missing);
            }
        }
        await db.SaveChangesAsync(ct);
        if (changed.Count > 0 || touched)
            await RecommendationFeedbackService.BumpAsync(db, userId, feedback: false, signal: true, ct);
        return changed;
    }
}
