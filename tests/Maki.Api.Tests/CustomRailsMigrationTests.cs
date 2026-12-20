using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Maki.Api.Tests;
public class CustomRailsMigrationTests {
    private const string PreMigration = "20260922234412_DiscoverSavedFilters";
    private static void Exec(SqliteConnection connection, string sql) { using var cmd = connection.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    [Fact] public void A_pinned_discover_preset_becomes_a_discover_rail_and_the_preset_survives() {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(connection).Options;
        TestMigrations.CloneAt(connection, PreMigration);
        Exec(connection, """
            INSERT INTO SavedFilters (UserId, Name, Spec, SortOrder, Created, Scope, Pinned)
            VALUES (1, 'Pinned preset', '{"genres":["Action"]}', 0, '2026-01-01 00:00:00', 'discover', 1)
            """);
        Exec(connection, """
            INSERT INTO SavedFilters (UserId, Name, Spec, SortOrder, Created, Scope, Pinned)
            VALUES (1, 'Unpinned preset', '{}', 1, '2026-01-01 00:00:00', 'discover', 0)
            """);
        Exec(connection, """
            INSERT INTO SavedFilters (UserId, Name, Spec, SortOrder, Created, Scope, Pinned)
            VALUES (1, 'Library preset', '{}', 0, '2026-01-01 00:00:00', 'library', 0)
            """);
        TestMigrations.Migrate(connection);
        using (var after = new MakiDbContext(options)) {
            var rows = after.SavedFilters.AsNoTracking().ToList();
            Equal(4, rows.Count);
            var presets = rows.Where(r => r.Scope == "discover").ToList();
            Equal(2, presets.Count);
            Contains(presets, r => r.Name == "Pinned preset");
            Contains(presets, r => r.Name == "Unpinned preset");
            Contains(rows, r => r.Scope == "library" && r.Name == "Library preset");
            var rail = Single(rows, r => r.Scope == "discoverrail");
            Equal("Pinned preset", rail.Name);
            var spec = CustomRailSpec.Parse(rail.Spec);
            Equal(CustomRailSources.Catalogue, spec.Source);
            Equal(CustomRailSorts.Popular, spec.Sort);
            False(spec.ExcludeOwned);
            Equal(["Action"], spec.Filters!.Genres);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT Pinned FROM SavedFilters";
            Throws<SqliteException>(() => cmd.ExecuteReader());
        }
    }
}
