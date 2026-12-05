using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

public class AdaptiveScrollOnMigrationTests : IDisposable
{
    private const string Previous = "20261202001900_UpscaleFactor";

    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<MakiDbContext> _options;

    public AdaptiveScrollOnMigrationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection).Options;
    }

    public void Dispose() => _connection.Dispose();

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private List<string?> Column(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var values = new List<string?>();
        while (reader.Read())
        {
            values.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        }
        return values;
    }

    [Fact]
    public void Saved_prefs_with_adaptive_scroll_off_are_turned_on()
    {
        using (var db = new MakiDbContext(_options))
        {
            db.Database.GetInfrastructure().GetRequiredService<IMigrator>().Migrate(Previous);
        }

        Exec("PRAGMA foreign_keys = OFF");
        Exec("""
            INSERT INTO "UserSettings" ("UserId", "Key", "Value") VALUES
                (1, 'reader.prefs', '{"mode":"vertical","adaptiveScroll":false}'),
                (2, 'reader.prefs', '{"mode":"paged"}'),
                (3, 'reader.prefs', 'not json'),
                (1, 'ui.startpage', '{"adaptiveScroll":false}');

            INSERT INTO "ReadingProfiles" ("Id", "UserId", "Name", "PrefsJson", "SeriesTypes", "CreatedAt", "UpdatedAt") VALUES
                (100, 1, 'Adaptive test', '{"mode":"vertical","adaptiveScroll":false}', '', '2026-01-01 00:00:00', '2026-01-01 00:00:00');

            INSERT INTO "UserSeriesStates" (
                "Id", "UserId", "SeriesId", "ReaderPrefsJson", "NotificationMode", "PendingRatingCheckpoint",
                "RatingCheckpointsSeen", "RatingPromptDismissals", "Status", "StatusAuto", "UpdatedAt")
            VALUES
                (1, 1, 1, '{"adaptiveScroll":false}', 0, 0, 0, 0, 0, 0, '2026-01-01 00:00:00'),
                (2, 1, 2, NULL, 0, 0, 0, 0, 0, 0, '2026-01-01 00:00:00');
            """);

        using (var db = new MakiDbContext(_options))
        {
            db.Database.Migrate();
        }

        Assert.Equal(
            ["{\"mode\":\"vertical\",\"adaptiveScroll\":true}", "{\"mode\":\"paged\"}", "not json", "{\"adaptiveScroll\":false}"],
            Column("SELECT \"Value\" FROM \"UserSettings\" ORDER BY \"Key\" = 'ui.startpage', \"UserId\""));
        Assert.Equal(
            ["{\"mode\":\"vertical\",\"adaptiveScroll\":true}"],
            Column("SELECT \"PrefsJson\" FROM \"ReadingProfiles\" WHERE \"Id\" = 100"));
        Assert.Equal(
            ["{\"adaptiveScroll\":true}", null],
            Column("SELECT \"ReaderPrefsJson\" FROM \"UserSeriesStates\" ORDER BY \"Id\""));
    }
}
