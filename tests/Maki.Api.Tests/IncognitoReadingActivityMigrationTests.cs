using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Maki.Api.Tests;
public class IncognitoReadingActivityMigrationTests {
    [Fact] public async Task UpgradeKeepsLegacySittingsAndDeletingAFullSeriesKeepsItsActivityHidden() {
        await using var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=True");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(connection).Options;
        TestMigrations.CloneAt(connection, "20261118153056_ResetChapterStripHashes");
        await using var db = new MakiDbContext(options);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO ReadingSessions (UserId, StartedAt, EndedAt, ActiveSeconds, ChaptersCompleted)
            VALUES (1, '2026-08-01 12:00:00', '2026-08-01 12:01:00', 60, 1)
            """);
        TestMigrations.Migrate(connection);
        var at = Utc(2026, 11, 20, 9, 0, 0);
        var root = new RootFolder { Path = "incognito-migration-fixture" };
        var series = new Series { RootFolder = root, Title = "Private series", Incognito = IncognitoMode.Full };
        db.Series.Add(series);
        await db.SaveChangesAsync();
        await new ReadingSessionService(db).RecordAsync(1, series, 120, true, at, default);
        await new ReadingProgressService(db, new ReadingProgressGate(), NullLogger<ReadingProgressService>.Instance).RecordUnnumberedReadAsync(1, series.Id, series.Title, default, at);
        db.ChangeTracker.Clear();
        await db.Series.Where(s => s.Id == series.Id).ExecuteDeleteAsync();
        var saved = await db.StatsEvents.SingleAsync(e => e.Type == StatsEventType.ChaptersRead);
        Null(saved.SeriesId);
        True(saved.HiddenAfterRemoval);
        False(await db.VisibleStatsEvents().AnyAsync(e => e.Type == StatsEventType.ChaptersRead));
        var legacy = await db.VisibleReadingSessions().SingleAsync();
        Equal(60, legacy.ActiveSeconds);
        Equal(2, await db.ReadingSessions.CountAsync());
        var readded = new Series { RootFolderId = series.RootFolderId, Title = series.Title };
        db.Series.Add(readded);
        await db.SaveChangesAsync();
        await new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance).AdoptOrphansAsync(readded, default);
        False(await db.VisibleStatsEvents().AnyAsync(e => e.Type == StatsEventType.ChaptersRead));
        Equal(1, await db.VisibleReadingSessions().CountAsync());
    }
    [Fact] public async Task DeletingAFullSeriesThroughTheContextKeepsItsActivityHidden() {
        using var fixture = new TestDb();
        var user = fixture.SeedUser("reader");
        var hidden = fixture.SeedSeries("Hidden", configure: s => s.Incognito = IncognitoMode.Full);
        var open = fixture.SeedSeries("Open");
        await using (var db = fixture.NewContext()) {
            foreach (var series in new[] { hidden, open }) {
                db.StatsEvents.Add(new StatsEvent { Type = StatsEventType.ChaptersRead, UserId = user, Timestamp = DateTime.UtcNow, SeriesId = series, SeriesTitle = "S", Value = 1 });
            }
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.NewContext()) { db.Series.RemoveRange(db.Series.IgnoreQueryFilters().Where(s => s.Id == hidden || s.Id == open)); await db.SaveChangesAsync(); }
        await using var check = fixture.NewContext();
        var orphans = await check.StatsEvents.IgnoreQueryFilters().ToListAsync();
        All(orphans, e => Null(e.SeriesId));
        Single(await check.VisibleStatsEvents().IgnoreQueryFilters().ToListAsync());
    }
}
