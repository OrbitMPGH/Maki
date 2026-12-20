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
        var now = UtcNow;
        var changed = 0;
        foreach (var chapterId in targets) {
            if (byChapter.TryGetValue(chapterId, out var row)) {
                if (row.Completed || row.UnreadAt is not null) continue;

                row.Completed = true;
                row.UpdatedAt = now;
            } else {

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

    static bool InReadVolume(KavitaProgress.SeriesProgress read, string relativePath) {
        if (read.Volumes.Count == 0) return false;
        var parsed = ReleaseNameParser.ParseFileName(relativePath);
        return parsed is { IsVolume: true, Volume: { } from } && read.CoversVolume(from, parsed.VolumeEnd ?? from);
    }
}
