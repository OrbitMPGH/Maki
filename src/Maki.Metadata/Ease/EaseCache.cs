namespace Maki.Metadata.Ease;

public record EaseOptions(string DatabasePath, string? StagingDirectory = null);

public sealed class EaseCache(EaseOptions options, ILogger<EaseCache> logger)
    : SnapshotArtifactCacheBase<EaseTable>(options.DatabasePath, ".weights", 0x3245534145434B4D, "the readers-also-finished table", logger)
{
    public string DatabasePath => DbPath;
    protected override EaseTable? ReadSnapshot(BinaryReader reader) => EaseTable.ReadFrom(reader);
    protected override void WriteSnapshot(EaseTable index, BinaryWriter writer) => index.WriteTo(writer);
    protected override bool IsMappedIndex(EaseTable index) => index.IsMapped;
    protected override void LogSnapshotLoaded(EaseTable saved, double elapsedMs) =>
        Log.LogInformation("Loaded readers-also-finished table from its snapshot: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms", saved.Count, saved.WeightCount, elapsedMs);

    protected override (bool Handled, EaseTable? Index) LoadStreamedSnapshot(DateTime started, string key, int generation, CancellationToken ct)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var fileLength = new FileInfo(DbPath).Length;
            var (generatedAt, expectedWeights, expectedItems) = ReadMetaCounts(conn, "weightCount", "itemCount", toUtc: true);
            using var temp = SnapshotFile.BeginSave(SnapshotPath, Magic, key);
            var streamed = EaseTable.TryWriteStreamedSnapshotFromSqlite(temp.Writer, conn, generatedAt, expectedWeights, expectedItems, fileLength);
            if (streamed == EaseTable.StreamSnapshotResult.Empty) return (true, null);
            if (streamed == EaseTable.StreamSnapshotResult.Unsorted) return (false, null);
            var loaded = PublishStreamed(temp, key, generation, "readers-also-finished");
            if (loaded is null) return (false, null);
            Log.LogInformation("Loaded readers-also-finished table: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms",
                loaded.Count, loaded.WeightCount, (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (SqliteException ex)
        {
            Log.LogWarning(ex, "Could not read the readers-also-finished table at {Path}", DbPath);
            return (true, null);
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    protected override EaseTable? LoadFromDatabase(CancellationToken ct, DateTime started)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var table = EaseTable.Build(ReadWeights(conn), ReadGeneratedAt(conn, toUtc: true), CountWeights(conn));
            if (table.Count == 0) return null;
            Log.LogInformation("Loaded readers-also-finished table: {Seeds} seeds, {Weights} weights in {Elapsed:F0}ms",
                table.Count, table.WeightCount, (DateTime.UtcNow - started).TotalMilliseconds);
            return table;
        }
        catch (SqliteException ex)
        {
            Log.LogWarning(ex, "Could not read the readers-also-finished table at {Path}", DbPath);
            return null;
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    private static IEnumerable<(long Seed, long Target, float Weight)> ReadWeights(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT seed_id, item_id, weight FROM weight";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? 0 : reader.GetFloat(2));
    }

    private static int CountWeights(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM weight";
        cmd.CommandTimeout = 120;
        return (int)Math.Min(int.MaxValue, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
    }
}
