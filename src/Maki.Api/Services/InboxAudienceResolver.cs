namespace Maki.Api.Services;

public class InboxAudienceResolver(IServiceScopeFactory scopeFactory) {
    private static Expression<Func<MakiUser, bool>> Usable => u => !u.Disabled && !u.PendingSetup;
    public async Task<IReadOnlyList<int>> ResolveAsync(InboxAudience audience, CancellationToken ct = default) {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        return audience.Kind switch {
            InboxAudienceKind.User => await UserAsync(db, audience.UserId, ct),
            InboxAudienceKind.Admins => await AdminsAsync(db, rootFolderId: null, ct),
            InboxAudienceKind.SeriesTrackers => await SeriesTrackersAsync(db, audience.SeriesId, audience.RootFolderId, ct),
            _ => []
        };
    }

    private static async Task<IReadOnlyList<int>> UserAsync(MakiDbContext db, int userId, CancellationToken ct) {
        if (userId <= 0) return [];
        return await db.Users.IgnoreQueryFilters().Where(Usable).Where(u => u.Id == userId).Select(u => u.Id).ToListAsync(ct);
    }

    private static async Task<IReadOnlyList<int>> AdminsAsync(MakiDbContext db, int? rootFolderId, CancellationToken ct) {
        var query = db.Users.IgnoreQueryFilters().Where(Usable).Where(u => (u.Permissions & MakiPermission.Admin) != 0);
        if (rootFolderId is { } folder)
            query = query.Where(u => u.AllRootFolders || db.UserRootFolders.Any(g => g.UserId == u.Id && g.RootFolderId == folder));
        return await query.Select(u => u.Id).ToListAsync(ct);
    }

    private static async Task<IReadOnlyList<int>> SeriesTrackersAsync(MakiDbContext db, int seriesId, int rootFolderId, CancellationToken ct) {
        var readers = db.ChapterProgress.IgnoreQueryFilters().Where(p => p.SeriesId == seriesId).Select(p => p.UserId);
        var states = db.ReadingStates.IgnoreQueryFilters().Where(s => s.SeriesId == seriesId).Select(s => s.UserId);
        var requesters = db.SeriesRequests.IgnoreQueryFilters().Where(r => r.SeriesId == seriesId).Select(r => r.UserId);
        var trackers = readers.Union(states).Union(requesters);
        var ids = await db.Users.IgnoreQueryFilters().Where(Usable).Where(u => trackers.Contains(u.Id))
            .Where(u => u.AllRootFolders || db.UserRootFolders.Any(g => g.UserId == u.Id && g.RootFolderId == rootFolderId))
            .Select(u => u.Id)
            .ToListAsync(ct);
        return ids.Count > 0 ? ids : await AdminsAsync(db, rootFolderId, ct);
    }
}
