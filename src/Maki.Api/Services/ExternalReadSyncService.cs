namespace Maki.Api.Services;

public class ExternalReadSyncService(IServiceScopeFactory scopeFactory) {
    public async Task<int> MarkAsync(int userId, int seriesId, KavitaProgress.SeriesProgress read, CancellationToken ct) {
        if (read.IsEmpty) return 0;
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var chapters = await db.Chapters.Where(c => c.SeriesId == seriesId && c.ChapterFileId != null)
            .Select(c => new { c.Id, c.Number, c.ChapterFile!.RelativePath })
            .ToListAsync(ct);
        var targets = chapters.Where(c => (c.Number is { } n && read.CoversChapter(n)) || InReadVolume(read, c.RelativePath))
            .Select(c => c.Id)
            .ToList();
        if (targets.Count == 0) return 0;
        var existing = await db.ChapterProgress.Where(p => p.UserId == userId && p.SeriesId == seriesId && targets.Contains(p.ChapterId))
            .ToListAsync(ct);
        var byChapter = existing.ToDictionary(p => p.ChapterId);
        var now = DateTime.UtcNow;
        var changed = 0;
        foreach (var chapterId in targets) {
            if (byChapter.TryGetValue(chapterId, out var row)) {
                if (row.Completed || row.UnreadAt is not null) continue;
                // An in-progress chapter finished in Kavita: complete it but keep the position, so
                // reopening it here still lands where the reader left off.
                row.Completed = true;
                row.UpdatedAt = now;
            } else {
                // PageCount stays 0: filling it would mean opening every archive in the library.
                // The reader writes the real count the first time the chapter is opened, and
                // nothing reads PageCount for a chapter that is already complete.
                db.ChapterProgress.Add(
        new ChapterProgress {
                    UserId = userId, SeriesId = seriesId, ChapterId = chapterId, PageIndex = 0, PageCount = 0, Completed = true,
                    BulkMarked = true, External = true, StartedAt = now, UpdatedAt = now});
            }
            changed++;
        }
        await db.SaveChangesAsync(ct);
        return changed;
    }

    private static bool InReadVolume(KavitaProgress.SeriesProgress read, string relativePath) {
        if (read.Volumes.Count == 0) return false;
        var parsed = ReleaseNameParser.ParseFileName(relativePath);
        return parsed is { IsVolume: true, Volume: { } from } && read.CoversVolume(from, parsed.VolumeEnd ?? from);
    }
}
