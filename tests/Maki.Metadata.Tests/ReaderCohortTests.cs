using Maki.Metadata.ReaderCohorts;
namespace Maki.Metadata.Tests;
public class ReaderCohortTests : IDisposable {
    private readonly string _dir;
    public ReaderCohortTests() { _dir = Path.Combine(Path.GetTempPath(), "maki-cohorts-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_dir); }
    [Fact] public async Task NoFile_IsNotAnError_ItIsJustNoCohorts() { var cache = new ReaderCohortCache(new ReaderCohortOptions(Path.Combine(_dir, "nothing-here.db"), _dir), NullLogger<ReaderCohortCache>.Instance); Assert.Null(await cache.GetAsync()); }
    [Fact] public async Task AnUnreadableFile_DegradesToNoCohorts() { var path = Path.Combine(_dir, "corrupt.db"); await File.WriteAllTextAsync(path, "this is not a database"); Assert.Null(await Cache(path).GetAsync()); }
    [Fact] public async Task RowsLoadAgainstTheCohortTheyName() {
        var index = await Load(cohorts: [(0, 100), (1, 300)], global: [(10L, 40, 20, 70.0)], cells: [(10L, 0, 30, 15, 80.0), (10L, 1, 10, 5, 60.0)]); Assert.Equal(2, index!.CohortCount); Assert.Equal(400, index.TotalReaders);
        Assert.True(index.TryGetSlot(10, out var slot)); var byCohort = index.EntriesAt(slot).ToDictionary(e => e.Cohort); Assert.Equal(30, byCohort[0].Completions); Assert.Equal(80.0f, byCohort[0].Mean);
        Assert.Equal(60.0f, byCohort[1].Mean);
    }
    [Fact] public async Task GlobalRateDividesByEveryReader() { var index = await Load(cohorts: [(0, 100), (1, 300)], global: [(10L, 40, 20, 70.0)], cells: [(10L, 0, 30, 15, 80.0)]); Assert.True(index!.TryGetSlot(10, out var slot)); Assert.Equal(40 / 400.0, index.GlobalRateAt(slot), 6); }
    [Fact] public async Task AMissingMeanIsNullRatherThanZero() {
        var index = await Load(cohorts: [(0, 100)], global: [(10L, 40, 0, null)], cells: [(10L, 0, 30, 0, null)]); Assert.True(index!.TryGetSlot(10, out var slot)); Assert.Null(index.GlobalMeanAt(slot));
        Assert.Null(index.EntryAt(slot, 0)!.Value.Mean); Assert.Equal(30, index.EntryAt(slot, 0)!.Value.Completions);
    }
    [Fact] public async Task ARowNamingAnUnlistedCohortIsDropped_AndTheRestSurvives() {
        var index = await Load(cohorts: [(0, 100)], global: [(10L, 40, 20, 70.0), (11L, 5, 5, 65.0)], cells: [(10L, 0, 30, 15, 80.0), (11L, 7, 4, 4, 50.0)]); Assert.Equal(1, index!.EntryCount);
        Assert.True(index.TryGetSlot(11, out var orphan)); Assert.Empty(index.EntriesAt(orphan)); Assert.Equal(5, index.GlobalCompletionsAt(orphan));
    }
    [Fact] public async Task NonContiguousCohortIdsRejectTheWholeFile() { var index = await Load(cohorts: [(0, 100), (5, 300)], global: [(10L, 40, 20, 70.0)], cells: [(10L, 0, 30, 15, 80.0)]); Assert.Null(index); }
    [Fact] public void TheIdSpaceIsTheUnionOfBothTables() {
        var index = ReaderCohortIndexBuilder.Build(globalRows: [(10L, 40, 20, 70f)], cohortRows: [(11L, 0, 30, 15, 80f)], cohortReaders: [100], completionP99: 40, generatedAt: null); Assert.Equal(2, index.Count);
        Assert.True(index.TryGetSlot(10, out _)); Assert.True(index.TryGetSlot(11, out var cohortOnly)); Assert.Equal(0, index.GlobalCompletionsAt(cohortOnly)); Assert.Single(index.EntriesAt(cohortOnly));
    }
    [Fact] public void MoreCohortsThanAByteCarriesIsRefused() { Assert.Throws<ArgumentOutOfRangeException>(() => ReaderCohortIndexBuilder.Build(globalRows: [(10L, 40, 20, 70f)], cohortRows: [], cohortReaders: new int[256], completionP99: 40, generatedAt: null)); }
    private ReaderCohortCache Cache(string path) => new(new ReaderCohortOptions(path, _dir), NullLogger<ReaderCohortCache>.Instance);
    private async Task<ReaderCohortIndex?> Load((int Cohort, int Readers)[] cohorts, (long Id, int Completions, int Raters, double? Mean)[] global, (long Id, int Cohort, int Completions, int Raters, double? Mean)[] cells) {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".db");
        await using (var conn = new SqliteConnection($"Data Source={path};Pooling=False")) {
            conn.Open(); Execute(conn, "CREATE TABLE cohort (cohort INTEGER PRIMARY KEY, readers INTEGER NOT NULL, scale REAL NOT NULL, vec BLOB NOT NULL)");
            Execute(conn, "CREATE TABLE cohort_item (cohort INTEGER NOT NULL, id INTEGER NOT NULL, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL, PRIMARY KEY (cohort, id))");
            Execute(conn, "CREATE TABLE item_global (id INTEGER PRIMARY KEY, completions INTEGER NOT NULL, raters INTEGER NOT NULL, mean REAL)"); Execute(conn, "CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL)");
            Execute(conn, "INSERT INTO meta (key, value) VALUES ('completionP99', '40')");
            foreach (var (cohort, readers) in cohorts) { using var cmd = conn.CreateCommand(); cmd.CommandText = "INSERT INTO cohort (cohort, readers, scale, vec) VALUES ($c, $r, 1.0, zeroblob(4))"; cmd.Parameters.AddWithValue("$c", cohort); cmd.Parameters.AddWithValue("$r", readers); cmd.ExecuteNonQuery(); }
            foreach (var (id, completions, raters, mean) in global) {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "INSERT INTO item_global (id, completions, raters, mean) VALUES ($i, $c, $r, $m)";
                cmd.Parameters.AddWithValue("$i", id); cmd.Parameters.AddWithValue("$c", completions); cmd.Parameters.AddWithValue("$r", raters); cmd.Parameters.AddWithValue("$m", (object?)mean ?? DBNull.Value); cmd.ExecuteNonQuery();
            }
            foreach (var (id, cohort, completions, raters, mean) in cells) {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "INSERT INTO cohort_item (cohort, id, completions, raters, mean) VALUES ($k, $i, $c, $r, $m)";
                cmd.Parameters.AddWithValue("$k", cohort); cmd.Parameters.AddWithValue("$i", id); cmd.Parameters.AddWithValue("$c", completions); cmd.Parameters.AddWithValue("$r", raters);
                cmd.Parameters.AddWithValue("$m", (object?)mean ?? DBNull.Value); cmd.ExecuteNonQuery();
            }
        }
        SqliteConnection.ClearAllPools(); return await Cache(path).GetAsync();
    }
    private static void Execute(SqliteConnection conn, string sql) { using var cmd = conn.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    public void Dispose() {
        GC.SuppressFinalize(this); SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) {
        }
    }
}
