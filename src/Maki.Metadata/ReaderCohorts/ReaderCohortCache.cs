namespace Maki.Metadata.ReaderCohorts;

public sealed class ReaderCohortCache(ReaderCohortOptions options, ILogger<ReaderCohortCache> logger)
    : SnapshotArtifactCacheBase<ReaderCohortIndex>(options.DatabasePath, ".cohorts", 0x315452484F434B4D, "the reader cohorts", logger)
{
    protected override ReaderCohortIndex? ReadSnapshot(BinaryReader reader) => ReaderCohortIndex.ReadFrom(reader);
    protected override void WriteSnapshot(ReaderCohortIndex index, BinaryWriter writer) => index.WriteTo(writer);
    protected override bool IsMappedIndex(ReaderCohortIndex index) => index.IsMapped;
    protected override void LogSnapshotLoaded(ReaderCohortIndex saved, double elapsedMs) =>
        Log.LogInformation("Loaded reader cohorts from their snapshot: {Cohorts} cohorts, {Series} series, {Rows} cohort rows in {Elapsed:F0}ms",
            saved.CohortCount, saved.Count, saved.EntryCount, elapsedMs);

    protected override (bool Handled, ReaderCohortIndex? Index) LoadStreamedSnapshot(DateTime started, string key, int generation, CancellationToken ct)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var cohortReaders = ReadCohorts(conn);
            if (cohortReaders.Length == 0) return (true, null);
            using var temp = SnapshotFile.BeginSave(SnapshotPath, Magic, key);
            if (!ReaderCohortIndexBuilder.WriteSnapshotStreamedFromSqlite(temp.Writer, conn, cohortReaders, ReadInt(conn, "completionP99"), ReadGeneratedAt(conn), ct))
                return (true, null);

            var loaded = PublishStreamed(temp, key, generation, "reader cohort");
            if (loaded is null) return (false, null);
            Log.LogInformation("Loaded reader cohorts: {Cohorts} cohorts over {Readers} readers, {Series} series, {Rows} cohort rows in {Elapsed:F0}ms",
                loaded.CohortCount, loaded.TotalReaders, loaded.Count, loaded.EntryCount, (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (Exception ex) when (ex is SqliteException or ArgumentOutOfRangeException)
        {
            Log.LogWarning(ex, "Could not read reader cohorts at {Path}", DbPath);
            return (true, null);
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    protected override ReaderCohortIndex? LoadFromDatabase(CancellationToken ct, DateTime started)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var cohortReaders = ReadCohorts(conn);
            if (cohortReaders.Length == 0) return null;
            var globalRows = ReadGlobal(conn, ct);
            if (globalRows.Count == 0) return null;
            var index = ReaderCohortIndexBuilder.Build(globalRows, ReadCohortItems(conn, ct), cohortReaders, ReadInt(conn, "completionP99"), ReadGeneratedAt(conn));
            Log.LogInformation("Loaded reader cohorts: {Cohorts} cohorts over {Readers} readers, {Series} series, {Rows} cohort rows in {Elapsed:F0}ms",
                index.CohortCount, index.TotalReaders, index.Count, index.EntryCount, (DateTime.UtcNow - started).TotalMilliseconds);
            return index;
        }
        catch (Exception ex) when (ex is SqliteException or ArgumentOutOfRangeException)
        {
            Log.LogWarning(ex, "Could not read reader cohorts at {Path}", DbPath);
            return null;
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    private static int[] ReadCohorts(SqliteConnection conn)
    {
        var readers = new List<int>(32);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT cohort, readers FROM cohort ORDER BY cohort";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetInt32(0) != readers.Count) return [];
            readers.Add(reader.GetInt32(1));
        }
        return [.. readers];
    }

    private static List<(long Id, int Completions, int Raters, float? Mean)> ReadGlobal(SqliteConnection conn, CancellationToken ct)
    {
        var rows = new List<(long, int, int, float?)>(80_000);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, completions, raters, mean FROM item_global";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.IsDBNull(3) ? null : (float)reader.GetDouble(3)));
        }
        return rows;
    }

    private static List<(long Id, int Cohort, int Completions, int Raters, float? Mean)> ReadCohortItems(SqliteConnection conn, CancellationToken ct)
    {
        var rows = new List<(long, int, int, int, float?)>(200_000);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, cohort, completions, raters, mean FROM cohort_item";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            rows.Add((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.IsDBNull(4) ? null : (float)reader.GetDouble(4)));
        }
        return rows;
    }

    private static int ReadInt(SqliteConnection conn, string key) =>
        ArtifactInstallerCore.ReadMetaScalar(conn, key) is string raw && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
