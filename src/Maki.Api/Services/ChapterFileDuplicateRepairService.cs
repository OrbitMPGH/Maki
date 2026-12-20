namespace Maki.Api.Services;

public class ChapterFileDuplicateRepairService(MakiDbContext db, ReaderArchiveCache archives, ILogger<ChapterFileDuplicateRepairService> logger) {
    public const string MarkerKey = "library.chapterFileDuplicateRepairDone";
    public async Task RunOnceAsync(CancellationToken ct = default) {
        if (await db.AppConfig.AnyAsync(c => c.Key == MarkerKey, ct)) return;
        var (groups, removed) = await MergeAsync(ct);
        db.AppConfig.Add(new AppConfigEntry { Key = MarkerKey, Value = UtcNow.ToString("O") });
        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Chapter file duplicate repair complete: merged {Groups} duplicated path(s), removed {Removed} extra row(s)",
            groups, removed);
    }

    public async Task<(int Groups, int Removed)> MergeAsync(CancellationToken ct = default) {
        var rows = await db.ChapterFiles.AsNoTracking().IgnoreQueryFilters().Select(f => new { f.Id, f.SeriesId, f.RelativePath })
            .ToListAsync(ct);

        var duplicates = rows
            .GroupBy(
            f => (f.SeriesId, Key: OperatingSystem.IsWindows() ? LibraryPaths.ComparisonKey(f.RelativePath).ToUpperInvariant() : LibraryPaths.ComparisonKey(f.RelativePath)))
            .Where(g => g.Count() > 1).Select(g => g.OrderBy(f => f.Id).Select(f => f.Id).ToList()).ToList();
        if (duplicates.Count == 0) return (0, 0);
        var removed = 0;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        foreach (var ids in duplicates) {
            var keep = ids[0];
            var extras = ids.Skip(1).ToList();
            await db.Chapters.IgnoreQueryFilters().Where(c => c.ChapterFileId != null && extras.Contains(c.ChapterFileId.Value))
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.ChapterFileId, keep), ct);

            await db.HealthFiles.Where(h => h.ChapterFileId != null && extras.Contains(h.ChapterFileId.Value))
                .ExecuteUpdateAsync(u => u.SetProperty(h => h.ChapterFileId, keep), ct);

            foreach (var id in extras) archives.Invalidate(id);
            removed += await db.ChapterFiles.IgnoreQueryFilters().Where(f => extras.Contains(f.Id)).ExecuteDeleteAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return (duplicates.Count, removed);
    }
}
