using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
namespace Maki.Api.Tests;
public sealed class MigrationLockTests : IDisposable {
    private readonly SqliteConnection connection = new("DataSource=:memory:");
    public MigrationLockTests() => connection.Open();
    public void Dispose() => connection.Dispose();
    private MakiDbContext Context() => new(new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(connection).Options);
    private static Task Lock(MakiDbContext db, DateTimeOffset at) {
        var literal = db.GetService<IRelationalTypeMappingSource>().FindMapping(typeof(DateTimeOffset))!.GenerateSqlLiteral(at);
        #pragma warning disable EF1003
        return db.Database.ExecuteSqlRawAsync("INSERT INTO \"__EFMigrationsLock\" (\"Id\", \"Timestamp\") VALUES (1, " + literal + ")");
        #pragma warning restore EF1003
    }
    [Fact] public async Task A_lock_left_by_a_run_that_died_while_migrating_is_cleared_and_migrate_finishes() {
        using var db = Context();
        var started = DateTimeOffset.UtcNow;
        Equal(MigrationLockState.None, MigrationLock.ClearAbandoned(db.Database, started));
        TestMigrations.CloneAt(connection);
        await Lock(db, started.AddMinutes(-5));
        Equal(MigrationLockState.Cleared, MigrationLock.ClearAbandoned(db.Database, started));
        Equal(MigrationLockState.None, MigrationLock.ClearAbandoned(db.Database, started));
        await db.Database.MigrateAsync().WaitAsync(Secs(30));
    }
    [Fact] public async Task A_lock_taken_after_this_process_started_is_left_alone() {
        using var db = Context();
        var started = DateTimeOffset.UtcNow;
        TestMigrations.CloneAt(connection);
        await Lock(db, started.AddSeconds(2));
        Equal(MigrationLockState.KeptNewer, MigrationLock.ClearAbandoned(db.Database, started));
        Equal(1, db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS \"Value\" FROM \"__EFMigrationsLock\"").AsEnumerable().Single());
    }
}
