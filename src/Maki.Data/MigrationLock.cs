using System.Globalization;

namespace Maki.Data;

public enum MigrationLockState { None, Cleared, KeptNewer }
public static class MigrationLock {
    private const string Table = "__EFMigrationsLock";
    public static MigrationLockState ClearAbandoned(DatabaseFacade database, DateTimeOffset startedAt) {
        var exists = database
            .SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM \"sqlite_master\" WHERE \"type\" = 'table' AND \"name\" = '" + Table + "'")
            .AsEnumerable()
            .Single() > 0;
        if (!exists) return MigrationLockState.None;
        var rows = database.SqlQueryRaw<string>("SELECT \"Timestamp\" AS \"Value\" FROM \"" + Table + "\"").AsEnumerable().ToList();
        var stale = rows
            .Where(t => DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at < startedAt)
            .ToList();
        var cleared = 0;
        foreach (var timestamp in stale)
            cleared += database.ExecuteSqlRaw("DELETE FROM \"" + Table + "\" WHERE \"Timestamp\" = {0}", timestamp);
        return cleared > 0 ? MigrationLockState.Cleared : rows.Count > 0 ? MigrationLockState.KeptNewer : MigrationLockState.None;
    }
}
