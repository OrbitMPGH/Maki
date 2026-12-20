namespace Maki.Metadata.Tests;
public class ReaderCohortInstallerTests : IDisposable {
    private readonly TempDir _dir = new();
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        _dir.Dispose();}
    [Theory] [InlineData("user_entry")]
    [InlineData("user_state")]
    [InlineData("pending_user")]
    [InlineData("user_anything_nobody_listed")]
    public void The_cohort_installer_refuses_any_per_user_table(string table) { var path = WithTable(table); var ex = Throws<InvalidOperationException>(() => ReaderCohortInstaller.ValidateStaged(path, new ReaderCohortManifest())); Contains("per-user reading tables", ex.Message); }
    [Fact] public void The_taste_installer_refuses_a_user_prefixed_table_it_has_no_name_for() { var path = WithTable("user_anything_nobody_listed"); var ex = Throws<InvalidOperationException>(() => TasteVectorInstaller.ValidateStaged(path)); Contains("per-user reading tables", ex.Message); }
    private string WithTable(string table) {
        var path = Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE TABLE {table} (user_id INTEGER); CREATE TABLE meta (key TEXT, value TEXT)";
        cmd.ExecuteNonQuery();
        return path;
    }
}
