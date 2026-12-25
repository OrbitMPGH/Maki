using Maki.Core.Security;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

/// <summary>
/// Exercises the real migration pipeline against a database that already holds data.
/// <para>
/// <see cref="TestDb"/> uses <c>EnsureCreated()</c>, which builds the schema straight from the
/// current model and never runs a single migration — so every other test in this project would
/// pass even if a migration were incapable of applying. Meanwhile <c>Program.cs</c> calls
/// <c>db.Database.Migrate()</c> unattended at startup on real databases, migrations are
/// forward-only with no down path, and <c>MakiDbContext</c> already documents an index change that
/// <em>would throw</em> there. This file is the only thing standing between a bad migration and a
/// user's library failing to boot.
/// </para>
/// <para>
/// Everything pre-migration is seeded with raw SQL on purpose. Seeding through the EF model would
/// write whatever columns the <em>current</em> model has, which is exactly the set the migration
/// under test is adding — the insert would fail against the old schema, or worse, silently start
/// testing nothing.
/// </para>
/// </summary>
public class MultiUserMigrationTests(MultiUserMigrationTests.PopulatedUpgradeFixture upgraded)
    : IClassFixture<MultiUserMigrationTests.PopulatedUpgradeFixture>, IDisposable
{
    /// <summary>The last migration before identity/multi-user work began.</summary>
    private const string PreMultiUser = "20260726190323_AddChapterFileDateAddedIndex";

    /// <summary>
    /// Runs the pre-multi-user seed -> head migration once for all read-only assertions in this class,
    /// avoiding 8 redundant replays of 60+ migrations.
    /// </summary>
    public sealed class PopulatedUpgradeFixture : IDisposable
    {
        public SqliteConnection Connection { get; }
        public DbContextOptions<MakiDbContext> Options { get; }

        public PopulatedUpgradeFixture()
        {
            Connection = new SqliteConnection("DataSource=:memory:");
            Connection.Open();
            Options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(Connection).Options;
            TestMigrations.CloneAt(Connection, PreMultiUser);
            SeedPreUpgradeLibrary(Connection);
            // Run EF Core's real migration pipeline once on the seeded DB so selection, locking, and transactions are exercised.
            using var db = new MakiDbContext(Options);
            db.Database.Migrate();
        }

        public MakiDbContext NewContext() => new(Options);

        public T Scalar<T>(string sql)
        {
            using var cmd = Connection.CreateCommand();
            cmd.CommandText = sql;
            var value = cmd.ExecuteScalar();
            return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T))!;
        }

        public void Dispose() => Connection.Dispose();
    }

    private readonly SqliteConnection _connection = OpenMemory();
    private DbContextOptions<MakiDbContext>? _options;

    private static SqliteConnection OpenMemory()
    {
        var c = new SqliteConnection("DataSource=:memory:");
        c.Open();
        return c;
    }

    private DbContextOptions<MakiDbContext> FreshOptions =>
        _options ??= new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection).Options;

    private MakiDbContext NewContext() => new(FreshOptions);

    private void MigrateTo(string target) => TestMigrations.CloneAt(_connection, target);

    private void MigrateToHead() => TestMigrations.Migrate(_connection);

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void Exec(string sql) => Exec(_connection, sql);

    private T Scalar<T>(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        var value = cmd.ExecuteScalar();
        return value is null or DBNull ? default! : (T)Convert.ChangeType(value, typeof(T))!;
    }

    /// <summary>
    /// Recreates what a single-user install looks like on the eve of the upgrade: a library, a read
    /// chapter, a content-rating preference, and — critically — two <c>ReadingStates</c> rows for
    /// the same series, which the schema comments call out as legal (two Kavita series can resolve
    /// to one local series). A migration that assumed one row per series would fail right here.
    /// </summary>
    private static void SeedPreUpgradeLibrary(SqliteConnection connection)
    {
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

    [Fact]
    public void A_series_already_read_starts_as_Reading_after_the_upgrade()
    {
        Assert.Equal(1L, upgraded.Scalar<long>("""SELECT COUNT(*) FROM "UserSeriesStates" WHERE "SeriesId" = 1"""));
        Assert.Equal(1L, upgraded.Scalar<long>("""SELECT "Status" FROM "UserSeriesStates" WHERE "SeriesId" = 1 AND "UserId" = 1"""));
    }

    [Fact]
    public void An_owner_from_before_accounts_gets_the_source_discovery_notice()
    {
        Assert.Equal("pending", upgraded.Scalar<string>(
            """SELECT "Value" FROM "UserSettings" WHERE "UserId" = 1 AND "Key" = 'ui.sourcediscoveryannouncement'"""));
    }

    [Fact]
    public void ReadingStateKeepsAllThreeInterlockingIndexesAfterTheUpgrade()
    {
        // The most dangerous edit in the per-user split: three indexes over overlapping columns, each
        // load-bearing for a different invariant, all rekeyed at once. See MakiDbContext for what each
        // one is for. Adding a column rebuilds the table in SQLite, so this is really asking whether the
        // rebuild put them all back.
        foreach (var name in new[]
                 {
                     "IX_ReadingStates_UserSeries",
                     "IX_ReadingStates_NativeSeries",
                     "IX_ReadingStates_UserId_KavitaSeriesId",
                 })
        {
            Assert.Equal(1, upgraded.Scalar<long>(
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = '{name}';"));
        }

        // The partial filter is what makes duplicate rows per SeriesId legal while still allowing at
        // most one *native* row — lose it and Migrate() throws on any real database.
        Assert.Contains(
            "\"SeriesId\" IS NOT NULL AND \"KavitaSeriesId\" IS NULL",
            upgraded.Scalar<string>(
                """SELECT "sql" FROM sqlite_master WHERE name = 'IX_ReadingStates_NativeSeries';"""));
    }

    [Fact]
    public void GamificationTablesArriveOnAPopulatedUpgrade()
    {
        foreach (var table in new[] { "UserAchievements", "ReadingGoals" })
        {
            Assert.Equal(1, upgraded.Scalar<long>(
                $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table}';"));
        }

        // Both unique indexes are the idempotency guard the evaluator and the goals editor rely on:
        // the evaluator runs from two places at once, and "one goal per period and metric" is what
        // makes "am I on track" answerable at all.
        foreach (var index in new[]
                 {
                     "IX_UserAchievements_UserId_Key_Tier",
                     "IX_ReadingGoals_UserId_Period_Metric",
                 })
        {
            Assert.Contains("UNIQUE", upgraded.Scalar<string>(
                $"""SELECT "sql" FROM sqlite_master WHERE name = '{index}';"""));
        }

        // Nothing is seeded or backfilled: unlocks are derived from the event log the first time the
        // user loads a page, so an upgrade that pre-filled rows would be inventing history.
        Assert.Equal(0, upgraded.Scalar<long>("SELECT COUNT(*) FROM UserAchievements;"));
    }

    [Fact]
    public void MigratesAnEmptyDatabaseToHead()
    {
        // A fresh install takes the same path and must also get the placeholder admin.
        TestMigrations.CloneAt(_connection);

        Assert.Equal(1, Scalar<long>("""SELECT COUNT(*) FROM "AspNetUsers";"""));
    }

    [Fact]
    public void PlaceholderAdminIsUserOneAndUnclaimed()
    {
        using var db = upgraded.NewContext();
        var admin = Assert.Single(db.Users.ToList());

        // Id 1 is load-bearing: every per-user column a later migration adds defaults to it.
        Assert.Equal(1, admin.Id);
        Assert.True(admin.PendingSetup);
        Assert.Null(admin.PasswordHash);
        Assert.False(admin.Disabled);
        Assert.True(admin.AllRootFolders);
        Assert.True(admin.Permissions.Grants(MakiPermission.Admin));

        // A stamp must exist or SignInManager has nothing to validate a session against.
        Assert.False(string.IsNullOrWhiteSpace(admin.SecurityStamp));
        Assert.False(string.IsNullOrWhiteSpace(admin.ConcurrencyStamp));

        // Lockout has to be enabled on the row itself, else failed-attempt counting never engages.
        Assert.True(admin.LockoutEnabled);
        Assert.Equal(0, admin.AccessFailedCount);
    }

    [Fact]
    public void PlaceholderAdminInheritsTheExistingContentRatingSetting()
    {
        // The install had discover.maxcontentrating = suggestive; the upgrade must not silently
        // widen it back to the default.
        using var db = upgraded.NewContext();
        Assert.Equal("suggestive", db.Users.Single().MaxContentRating);
    }

    [Fact]
    public void PlaceholderAdminFallsBackToTheDefaultRatingWhenNoneWasSet()
    {
        MigrateTo(PreMultiUser);
        Exec("""INSERT INTO "RootFolders" ("Id", "Path") VALUES (1, '/manga');""");
        MigrateToHead();

        using var db = NewContext();
        Assert.Equal("erotica", db.Users.Single().MaxContentRating);
    }

    [Fact]
    public void ExistingLibraryDataSurvivesTheUpgrade()
    {
        using var db = upgraded.NewContext();

        var series = Assert.Single(db.Series.ToList());
        Assert.Equal("Berserk", series.Title);
        Assert.Equal(["Action"], series.Genres);

        // The rating moved off Series onto the reader's own state row, and the migration carries it
        // across to user 1 — the account that owned everything before there was more than one.
        var state = Assert.Single(db.UserSeriesStates.ToList());
        Assert.Equal(1, state.UserId);
        Assert.Equal(9, state.Rating);

        var progress = Assert.Single(db.ChapterProgress.ToList());
        Assert.True(progress.Completed);
        Assert.Equal(19, progress.PageIndex);

        Assert.Single(db.ReaderBookmarks.ToList());
        Assert.Single(db.StatsEvents.ToList());
        Assert.Single(db.ScrobbleTokens.ToList());
    }

    [Fact]
    public void DuplicateReadingStateRowsForOneSeriesSurviveTheUpgrade()
    {
        // Two rows for series 1 — one Kavita-adopted, one native. Any migration that tightened
        // this into a plain unique index on SeriesId would have thrown above rather than reaching
        // this assertion, which is precisely the failure mode worth a test.
        using var db = upgraded.NewContext();
        var rows = db.ReadingStates.Where(r => r.SeriesId == 1).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.KavitaSeriesId == 42);
        Assert.Contains(rows, r => r.KavitaSeriesId is null);
    }

    /// <summary>
    /// An upgraded install gets the same three reading profiles a new account is given, attached to
    /// the placeholder admin that owns the whole pre-upgrade library. Without this the upgrade would
    /// ship the feature switched off for exactly the people who already have a library.
    /// </summary>
    [Fact]
    public void ExistingUsersAreSeededWithTheBuiltInReadingProfiles()
    {
        using var db = upgraded.NewContext();
        var profiles = db.ReadingProfiles.IgnoreQueryFilters().ToList();
        Assert.Equal(3, profiles.Count);
        Assert.All(profiles, p => Assert.Equal(1, p.UserId));

        var webtoon = Assert.Single(profiles, p => p.Name == "Webtoon");
        Assert.Equal("manhwa,manhua", webtoon.SeriesTypes);
        var prefs = Maki.Core.Reading.ReaderPrefsSpec.Parse(webtoon.PrefsJson);
        Assert.Equal(Maki.Core.Reading.ReaderPrefsSpec.ModeVertical, prefs.Mode);
        Assert.Equal(Maki.Core.Reading.ReaderPrefsSpec.DirectionLtr, prefs.Direction);
        Assert.Equal(Maki.Core.Reading.ReaderPrefsSpec.FitOriginal, prefs.Fit);

        // The library predates the Type column, so nothing auto-selects until a metadata refresh.
        Assert.Null(db.Series.IgnoreQueryFilters().Single(s => s.Id == 1).Type);
    }

    [Fact]
    public void UserApiKeyHashIsUnique()
    {
        TestMigrations.CloneAt(_connection);

        Exec("""
            INSERT INTO "UserApiKeys" ("UserId", "Name", "KeyHash", "Prefix", "Scope", "CreatedAt")
            VALUES (1, 'first', 'deadbeef', 'dead', 0, '2026-02-01 00:00:00');
            """);

        // The digest is the lookup key for every authenticated request; two rows sharing one would
        // make "which user is this" ambiguous.
        var ex = Assert.Throws<SqliteException>(() => Exec("""
            INSERT INTO "UserApiKeys" ("UserId", "Name", "KeyHash", "Prefix", "Scope", "CreatedAt")
            VALUES (1, 'second', 'deadbeef', 'dead', 0, '2026-02-01 00:00:00');
            """));
        Assert.Contains("UNIQUE", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => _connection.Dispose();
}
