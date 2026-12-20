using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Maki.Api.Tests;
public class MultiUserMigrationTests(MultiUserMigrationTests.PopulatedUpgradeFixture upgraded) : IClassFixture<MultiUserMigrationTests.PopulatedUpgradeFixture>, IDisposable {
    private const string PreMultiUser = "20260726190323_AddChapterFileDateAddedIndex";
    public sealed class PopulatedUpgradeFixture : IDisposable {
        public SqliteConnection Connection { get; }
        public DbContextOptions<MakiDbContext> Options { get; }
        public PopulatedUpgradeFixture() { Connection = new SqliteConnection("DataSource=:memory:"); Connection.Open(); Options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(Connection).Options; TestMigrations.CloneAt(Connection, PreMultiUser); SeedPreUpgradeLibrary(Connection); using var db = new MakiDbContext(Options); db.Database.Migrate(); }
        public MakiDbContext NewContext() => new(Options);
        public T Scalar<T>(string sql) { using var cmd = Connection.CreateCommand(); cmd.CommandText = sql; var value = cmd.ExecuteScalar(); return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T))!; }
        public void Dispose() => Connection.Dispose();
    }
    private readonly SqliteConnection _connection = OpenMemory();
    private DbContextOptions<MakiDbContext>? _options;
    private static SqliteConnection OpenMemory() { var c = new SqliteConnection("DataSource=:memory:"); c.Open(); return c; }
    private DbContextOptions<MakiDbContext> FreshOptions => _options ??= new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection).Options;
    private MakiDbContext NewContext() => new(FreshOptions);
    private void MigrateTo(string target) => TestMigrations.CloneAt(_connection, target);
    private void MigrateToHead() => TestMigrations.Migrate(_connection);
    private static void Exec(SqliteConnection connection, string sql) { using var cmd = connection.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private void Exec(string sql) => Exec(_connection, sql);
    private T Scalar<T>(string sql) { using var cmd = _connection.CreateCommand(); cmd.CommandText = sql; var value = cmd.ExecuteScalar(); return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T))!; }
    private static void SeedPreUpgradeLibrary(SqliteConnection connection) {
        Exec(connection, """
            INSERT INTO "AppConfig" ("Key", "Value") VALUES ('discover.maxcontentrating', 'suggestive');
            INSERT INTO "AppConfig" ("Key", "Value") VALUES ('setup.completed', 'true');

            INSERT INTO "RootFolders" ("Id", "Path") VALUES (1, '/manga');

            INSERT INTO "Series" (
                "Id", "Title", "SortTitle", "Status", "Genres", "Tags", "MonitorNewItems",
                "RootFolderId", "FolderName", "HasAnime", "Added", "Rating")
            VALUES (1, 'Berserk', 'berserk', 0, '["Action"]', '["Dark Fantasy"]', 0,
                    1, 'Berserk', 0, '2026-01-01 00:00:00', 9);

            INSERT INTO "Chapters" ("Id", "SeriesId", "Number", "Language", "IsOneShot", "Monitored")
            VALUES (1, 1, 1.0, 'en', 0, 1);

            INSERT INTO "ChapterProgress" (
                "Id", "SeriesId", "ChapterId", "PageIndex", "PageCount",
                "Completed", "External", "StartedAt", "UpdatedAt")
            VALUES (1, 1, 1, 19, 20, 1, 0, '2026-02-01 00:00:00', '2026-02-01 00:00:00');

            INSERT INTO "ReaderBookmarks" ("Id", "SeriesId", "ChapterId", "PageIndex", "CreatedAt")
            VALUES (1, 1, 1, 4, '2026-02-01 00:00:00');

            -- Two rows for series 1: one adopted by Kavita, one native. Legal by design.
            INSERT INTO "ReadingStates" (
                "Id", "KavitaSeriesId", "SeriesId", "Title", "MaxChapter", "MaxVolume",
                "Finished", "LastProgressAt", "UpdatedAt")
            VALUES (1, 42, 1, 'Berserk', 5.0, 1.0, 0, '2026-02-01 00:00:00', '2026-02-01 00:00:00');
            INSERT INTO "ReadingStates" (
                "Id", "KavitaSeriesId", "SeriesId", "Title", "MaxChapter", "MaxVolume",
                "Finished", "LastProgressAt", "UpdatedAt")
            VALUES (2, NULL, 1, 'Berserk', 3.0, 1.0, 0, '2026-02-01 00:00:00', '2026-02-01 00:00:00');

            INSERT INTO "StatsEvents" ("Id", "Type", "Timestamp", "SeriesId", "SeriesTitle", "Value")
            VALUES (1, 3, '2026-02-01 00:00:00', 1, 'Berserk', 1);

            INSERT INTO "ScrobbleTokens" ("Service", "AccessToken", "Username")
            VALUES ('anilist', 'token-value', 'reader');
            """);
    }
    [Fact] public void A_series_already_read_starts_as_Reading_after_the_upgrade() { Equal(1L, upgraded.Scalar<long>("""SELECT COUNT(*) FROM "UserSeriesStates" WHERE "SeriesId" = 1""")); Equal(1L, upgraded.Scalar<long>("""SELECT "Status" FROM "UserSeriesStates" WHERE "SeriesId" = 1 AND "UserId" = 1""")); }
    [Fact] public void ReadingStateKeepsAllThreeInterlockingIndexesAfterTheUpgrade() {
        foreach (var name in new[] { "IX_ReadingStates_UserSeries", "IX_ReadingStates_NativeSeries", "IX_ReadingStates_UserId_KavitaSeriesId", }) {
            Equal(1, upgraded.Scalar<long>($"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{name}';"));
        }
        Contains("\"SeriesId\" IS NOT NULL AND \"KavitaSeriesId\" IS NULL", upgraded.Scalar<string>("""SELECT "sql" FROM sqlite_master WHERE name = 'IX_ReadingStates_NativeSeries';"""));
    }
    [Fact] public void GamificationTablesArriveOnAPopulatedUpgrade() {
        foreach (var table in new[] { "UserAchievements", "ReadingGoals" }) {
            Equal(1, upgraded.Scalar<long>($"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}';"));
        }
        foreach (var index in new[] { "IX_UserAchievements_UserId_Key_Tier", "IX_ReadingGoals_UserId_Period_Metric", }) {
            Contains("UNIQUE", upgraded.Scalar<string>($"""SELECT "sql" FROM sqlite_master WHERE name = '{index}';"""));
        }
        Equal(0, upgraded.Scalar<long>("SELECT COUNT(*) FROM UserAchievements;"));
    }
    [Fact] public void MigratesAnEmptyDatabaseToHead() { TestMigrations.CloneAt(_connection); Equal(1, Scalar<long>("""SELECT COUNT(*) FROM "AspNetUsers";""")); }
    [Fact] public void PlaceholderAdminIsUserOneAndUnclaimed() {
        using var db = upgraded.NewContext();
        var admin = Single(db.Users.ToList());
        Equal(1, admin.Id);
        True(admin.PendingSetup);
        Null(admin.PasswordHash);
        False(admin.Disabled);
        True(admin.AllRootFolders);
        True(admin.Permissions.Grants(MakiPermission.Admin));
        False(string.IsNullOrWhiteSpace(admin.SecurityStamp));
        False(string.IsNullOrWhiteSpace(admin.ConcurrencyStamp));
        True(admin.LockoutEnabled);
        Equal(0, admin.AccessFailedCount);
    }
    [Fact] public void PlaceholderAdminInheritsTheExistingContentRatingSetting() { using var db = upgraded.NewContext(); Equal("suggestive", db.Users.Single().MaxContentRating); }
    [Fact] public void PlaceholderAdminFallsBackToTheDefaultRatingWhenNoneWasSet() { MigrateTo(PreMultiUser); Exec("""INSERT INTO "RootFolders" ("Id", "Path") VALUES (1, '/manga');"""); MigrateToHead(); using var db = NewContext(); Equal("erotica", db.Users.Single().MaxContentRating); }
    [Fact] public void ExistingLibraryDataSurvivesTheUpgrade() {
        using var db = upgraded.NewContext();
        var series = Single(db.Series.ToList());
        Equal("Berserk", series.Title);
        Equal(["Action"], series.Genres);
        var state = Single(db.UserSeriesStates.ToList());
        Equal(1, state.UserId);
        Equal(9, state.Rating);
        var progress = Single(db.ChapterProgress.ToList());
        True(progress.Completed);
        Equal(19, progress.PageIndex);
        Single(db.ReaderBookmarks.ToList());
        Single(db.StatsEvents.ToList());
        Single(db.ScrobbleTokens.ToList());
    }
    [Fact] public void DuplicateReadingStateRowsForOneSeriesSurviveTheUpgrade() { using var db = upgraded.NewContext(); var rows = db.ReadingStates.Where(r => r.SeriesId == 1).ToList(); Equal(2, rows.Count); Contains(rows, r => r.KavitaSeriesId == 42); Contains(rows, r => r.KavitaSeriesId is null); }
    [Fact] public void ExistingUsersAreSeededWithTheBuiltInReadingProfiles() {
        using var db = upgraded.NewContext();
        var profiles = db.ReadingProfiles.IgnoreQueryFilters().ToList();
        Equal(3, profiles.Count);
        All(profiles, p => Equal(1, p.UserId));
        var webtoon = Single(profiles, p => p.Name == "Webtoon");
        Equal("manhwa,manhua", webtoon.SeriesTypes);
        var prefs = Maki.Core.Reading.ReaderPrefsSpec.Parse(webtoon.PrefsJson);
        Equal(Maki.Core.Reading.ReaderPrefsSpec.ModeVertical, prefs.Mode);
        Equal(Maki.Core.Reading.ReaderPrefsSpec.DirectionLtr, prefs.Direction);
        Equal(Maki.Core.Reading.ReaderPrefsSpec.FitOriginal, prefs.Fit);
        Null(db.Series.IgnoreQueryFilters().Single(s => s.Id == 1).Type);
    }
    [Fact] public void UserApiKeyHashIsUnique() {
        TestMigrations.CloneAt(_connection);
        Exec("""
            INSERT INTO "UserApiKeys" ("UserId", "Name", "KeyHash", "Prefix", "Scope", "CreatedAt")
            VALUES (1, 'first', 'deadbeef', 'dead', 0, '2026-02-01 00:00:00');
            """);
        var ex = Throws<SqliteException>(() => Exec("""
            INSERT INTO "UserApiKeys" ("UserId", "Name", "KeyHash", "Prefix", "Scope", "CreatedAt")
            VALUES (1, 'second', 'deadbeef', 'dead', 0, '2026-02-01 00:00:00');
            """));
        Contains("UNIQUE", ex.Message, OrdinalIgnoreCase);
    }
    public void Dispose() => _connection.Dispose();
}
