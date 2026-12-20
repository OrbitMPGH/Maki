namespace Maki.Data;

public static class SeriesQueries {
    public static IQueryable<Series> Active(this IQueryable<Series> q) => q.Where(s => s.ArchivedAt == null);
    public static IQueryable<Chapter> Active(this IQueryable<Chapter> q) => q.Where(c => c.Series!.ArchivedAt == null);
}
