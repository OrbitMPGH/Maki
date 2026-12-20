namespace Maki.Api.Services;

public static class ReadCounts {
    public static IQueryable<ChapterProgress> Read(MakiDbContext db) =>
        db.ChapterProgress.OwnedByScopeUser(db).Where(p => p.Completed && db.Chapters.Any(c => c.Id == p.ChapterId));
    public static IQueryable<ChapterProgress> ReadFor(MakiDbContext db, int userId) =>
        db.ChapterProgress.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Completed && !p.Watched &&
            db.Chapters.IgnoreQueryFilters().Any(c => c.Id == p.ChapterId && (c.ChapterFileId != null || c.FileRemovedAt != null)));
    public static IQueryable<ChapterProgress> SeenFor(MakiDbContext db, int userId) =>
        db.ChapterProgress.IgnoreQueryFilters().Where(p => p.UserId == userId && p.Completed);
}
