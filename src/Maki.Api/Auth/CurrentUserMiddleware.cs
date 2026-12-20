namespace Maki.Api.Auth;

public class CurrentUserMiddleware(RequestDelegate next) {
    public async Task InvokeAsync(
        HttpContext context, CurrentUserContext current, DataScope scope, MakiDbContext db,
        ILocalizer localizer, IUserSnapshotCache snapshots) {
        if (context.User.Identity?.IsAuthenticated != true) {
            scope.SetNobody();
            await next(context);
            return;
        }
        var raw = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!int.TryParse(raw, out var userId)) {

            await RejectAsync(context, localizer);
            return;
        }
        var snapshot = snapshots.Get(userId) ?? await LoadAsync(db, snapshots, userId, context.RequestAborted);
        if (snapshot is null) {

            await RejectAsync(context, localizer);
            return;
        }
        current.Set(
            snapshot.Id, snapshot.UserName, snapshot.Permissions, snapshot.AllRootFolders, snapshot.RootFolderIds,
            snapshot.MaxContentRating);

        scope.SetUser(snapshot.Id, snapshot.AllRootFolders);
        await next(context);
    }

    static async Task<UserSnapshot?> LoadAsync(MakiDbContext db, IUserSnapshotCache snapshots, int userId, CancellationToken ct) {
        var generation = snapshots.Generation;
        var row = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.UserName, u.Permissions, u.AllRootFolders, u.MaxContentRating, u.Disabled, u.PendingSetup })
            .FirstOrDefaultAsync(ct);
        if (row is null || row.Disabled || row.PendingSetup) return null;

        IReadOnlySet<int> folders = row.AllRootFolders
            ? new HashSet<int>()
            : (await db.UserRootFolders.Where(g => g.UserId == userId).Select(g => g.RootFolderId).ToListAsync(ct))
                .ToHashSet();
        var snapshot = new UserSnapshot(row.Id, row.UserName ?? "", row.Permissions, row.AllRootFolders, folders, row.MaxContentRating);
        snapshots.Set(snapshot, generation);
        return snapshot;
    }

    static async Task RejectAsync(HttpContext context, ILocalizer localizer) {
        await context.SignOutAsync(Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme);
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { code = "error.auth.unauthorized", error = localizer.Get("error.auth.unauthorized") });
    }
}
