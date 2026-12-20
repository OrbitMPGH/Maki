using Microsoft.EntityFrameworkCore.Infrastructure; using Microsoft.EntityFrameworkCore.Migrations;
namespace Maki.Api.Tests;
public class ChapterWantedMigrationTests : IDisposable {
    private const string PreRename = "20260902182132_AddChapterFileReleaseName";
    private const string Rename = "20260903013512_RenameChapterMonitoredToWanted";
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<MakiDbContext> _options;
    public ChapterWantedMigrationTests() { _connection = new SqliteConnection("DataSource=:memory:"); _connection.Open(); _options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection).Options; }
    public void Dispose() => _connection.Dispose();
    private void MigrateTo(string target) => TestMigrations.CloneAt(_connection, target);
    private void MigrateToRename() => TestMigrations.Migrate(_connection, Rename);
    private void MigrateToHead() => TestMigrations.Migrate(_connection);
    private void Exec(string sql) { using var cmd = _connection.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private bool WantedOf(int chapterId) {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = $"SELECT \"Wanted\" FROM \"Chapters\" WHERE \"Id\" = {chapterId}";
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }
    private void SeedPreRename(bool unmonitorSpecials) {
        Exec($"""
            INSERT INTO "AppConfig" ("Key", "Value")
            VALUES ('monitoring.unmonitorspecials', '{(unmonitorSpecials ? "true" : "false")}');

            INSERT INTO "RootFolders" ("Id", "Path") VALUES (1, '/manga');

            INSERT INTO "Series" (
                "Id", "Title", "SortTitle", "Status", "Genres", "Tags", "MonitorNewItems",
                "RootFolderId", "FolderName", "HasAnime", "Added")
            VALUES (1, 'Smart One', 'smart one', 0, '[]', '[]', 3, 1, 'Smart One', 0, '2026-01-01 00:00:00'),
                   (2, 'Main Only', 'main only', 0, '[]', '[]', 2, 1, 'Main Only', 0, '2026-01-01 00:00:00');

            -- Smart series: only chapter 1 is inside the job's window, the rest it unticked itself.
            INSERT INTO "Chapters" ("Id", "SeriesId", "Number", "Language", "IsOneShot", "Monitored")
            VALUES (1, 1, 1.0,  'en', 0, 1),
                   (2, 1, 2.0,  'en', 0, 0),
                   (3, 1, 2.5,  'en', 0, 0),
                   (4, 1, NULL, 'en', 1, 0);

            -- MainOnly series: the unticked special is the user's own choice and must stay off.
            INSERT INTO "Chapters" ("Id", "SeriesId", "Number", "Language", "IsOneShot", "Monitored")
            VALUES (5, 2, 1.0, 'en', 0, 1),
                   (6, 2, 1.5, 'en', 0, 0);
            """);
    }
    [Fact] public void Smart_series_chapters_come_back_wanted() { MigrateTo(PreRename); SeedPreRename(unmonitorSpecials: false); MigrateToHead(); Assert.True(WantedOf(1)); Assert.True(WantedOf(2)); Assert.True(WantedOf(3)); Assert.True(WantedOf(4)); }
    [Fact] public void Smart_series_specials_stay_unwanted_when_the_setting_is_on() { MigrateTo(PreRename); SeedPreRename(unmonitorSpecials: true); MigrateToRename(); Assert.True(WantedOf(2)); Assert.False(WantedOf(3)); Assert.True(WantedOf(4)); }
    [Fact] public void Non_smart_series_keeps_every_flag_exactly_as_it_was() { MigrateTo(PreRename); SeedPreRename(unmonitorSpecials: false); MigrateToRename(); Assert.True(WantedOf(5)); Assert.False(WantedOf(6)); }
    [Fact] public void Missing_specials_setting_reads_as_off() {
        MigrateTo(PreRename);
        Exec("""
            INSERT INTO "RootFolders" ("Id", "Path") VALUES (1, '/manga');
            INSERT INTO "Series" (
                "Id", "Title", "SortTitle", "Status", "Genres", "Tags", "MonitorNewItems",
                "RootFolderId", "FolderName", "HasAnime", "Added")
            VALUES (1, 'Smart One', 'smart one', 0, '[]', '[]', 3, 1, 'Smart One', 0, '2026-01-01 00:00:00');
            INSERT INTO "Chapters" ("Id", "SeriesId", "Number", "Language", "IsOneShot", "Monitored")
            VALUES (1, 1, 2.5, 'en', 0, 0);
            """);
        MigrateToRename(); Assert.True(WantedOf(1));
    }
}
