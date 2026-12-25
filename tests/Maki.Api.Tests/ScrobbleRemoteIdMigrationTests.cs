using Microsoft.Data.Sqlite;

namespace Maki.Api.Tests;

/// <summary>
/// Progress synced before <c>SeriesScrobbleStates.RemoteId</c> existed is filled with the entry the
/// series is matched to at the upgrade, so a rematch after it no longer keeps the old progress.
/// </summary>
public class ScrobbleRemoteIdMigrationTests : IDisposable
{
    private const string Previous = "20261204175243_AdaptiveScrollOn";

    private readonly SqliteConnection _connection;

    public ScrobbleRemoteIdMigrationTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    public void Dispose() => _connection.Dispose();

    private void Exec(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>Inserts a row with the given values and a placeholder in every other required column.</summary>
    private void Insert(string table, Dictionary<string, object> values)
    {
        var row = new Dictionary<string, object>(values);
        using (var info = _connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info(\"{table}\")";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                var name = reader.GetString(1);
                var type = reader.GetString(2).ToUpperInvariant();
                var required = reader.GetInt32(3) == 1 && reader.IsDBNull(4) && reader.GetInt32(5) == 0;
                if (required && !row.ContainsKey(name))
                    row[name] = type.Contains("INT") || type.Contains("REAL") ? 0 : type.Contains("BLOB") ? Array.Empty<byte>() : "";
            }
        }

        using var cmd = _connection.CreateCommand();
        var names = row.Keys.ToList();
        cmd.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", names.Select(n => $"\"{n}\""))}) " +
                          $"VALUES ({string.Join(", ", names.Select((_, i) => $"$p{i}"))})";
        for (var i = 0; i < names.Count; i++) cmd.Parameters.AddWithValue($"$p{i}", row[names[i]]);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Rows_synced_before_the_upgrade_name_the_entry_the_series_is_matched_to()
    {
        TestMigrations.CloneAt(_connection, Previous);
        Exec("PRAGMA foreign_keys = OFF");
        Insert("Series", new() { ["Id"] = 1, ["MalId"] = 11, ["AniListId"] = 22, ["MangaBakaId"] = 33, ["MangaUpdatesId"] = "mu4" });
        Insert("Series", new() { ["Id"] = 2 });
        var id = 0;
        foreach (var (series, service) in new[]
                 {
                     (1, "mal"), (1, "anilist"), (1, "mangabaka"), (1, "mangaupdates"), (1, "kitsu"), (2, "mal"),
                 })
            Insert("SeriesScrobbleStates", new()
            {
                ["Id"] = ++id, ["UserId"] = 1, ["SeriesId"] = series, ["Service"] = service, ["Chapter"] = 40,
                ["SyncedAt"] = "2026-12-01 00:00:00",
            });

        TestMigrations.Migrate(_connection);

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT \"RemoteId\" FROM \"SeriesScrobbleStates\" ORDER BY \"Id\"";
        using var reader = cmd.ExecuteReader();
        var ids = new List<string?>();
        while (reader.Read()) ids.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
        // Kitsu has no id on the series, and the second series has none at all.
        Assert.Equal(["11", "22", "33", "mu4", null, null], ids);
        reader.Close();
        // They may come from a push, so none of them reads as only imported.
        cmd.CommandText = "SELECT COUNT(*) FROM \"SeriesScrobbleStates\" WHERE \"Pushed\" = 1";
        Assert.Equal(6L, cmd.ExecuteScalar());
    }
}
