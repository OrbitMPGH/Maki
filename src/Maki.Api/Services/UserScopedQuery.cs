namespace Maki.Api.Services;

public static class UserScopedQuery {
    public static IQueryable<T> OwnedByScopeUser<T>(this IQueryable<T> query, MakiDbContext db)
        where T : class, IUserOwned {
        if (db.Scope.Unrestricted) return query;
        var userId = db.Scope.UserId;
        return query.Where(x => x.UserId == userId);
    }
}
