using Maki.Metadata.Catalogue;
using Maki.Metadata.RecoGraph;
using SQLitePCL;

namespace Maki.Metadata.CoRead;

public record CoReadOptions(string DatabasePath, string StagingDirectory);

public sealed class CoReadCache(CoReadOptions options, ILogger<CoReadCache> logger)
    : SnapshotArtifactCacheBase<PairGraphIndex>(options.DatabasePath, ".pairs", 0x3144414552434B4D, "the co-read graph", logger)
{
    protected override bool CatchInvalidDataOnStream => true;
    protected override PairGraphIndex? ReadSnapshot(BinaryReader reader) => PairGraphIndex.ReadFrom(reader);
    protected override void WriteSnapshot(PairGraphIndex index, BinaryWriter writer) => index.WriteTo(writer);
    protected override bool IsMappedIndex(PairGraphIndex index) => index.IsMapped;
    protected override void LogSnapshotLoaded(PairGraphIndex saved, double elapsedMs) =>
        Log.LogInformation("Loaded co-read graph from its snapshot: {Series} series, {Pairs} pairs in {Elapsed:F0}ms", saved.Count, saved.EdgeCount / 2, elapsedMs);

    protected override (bool Handled, PairGraphIndex? Index) LoadStreamedSnapshot(DateTime started, string key, int generation, CancellationToken ct)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var fileLength = new FileInfo(DbPath).Length;
            var (generatedAt, expectedPairs, expectedSeries) = ReadMetaCounts(conn, "pairCount", "seriesCount");
            var seriesCap = NativeLongIntMap.ClampInitialHint(expectedSeries, 4096, 1 << 21, fileLength);
            var pairCap = NativeLongIntMap.ClampInitialHint(expectedPairs, 16_384, 1 << 23, fileLength);
            using var nodeMap = new NativeLongIntMap(seriesCap);
            using var ids = new NativeList<long>(seriesCap);
            using var degrees = new NativeList<int>(seriesCap);
            using var provA = new NativeList<int>(pairCap);
            using var provB = new NativeList<int>(pairCap);
            using var edgeW = new NativeList<Half>(pairCap);

            using (var query = RawSql.Prepare(conn.Handle, "SELECT a_id, b_id, strength FROM pair"))
            {
                var stmt = query.Handle;
                var hasLastA = false;
                long lastA = 0;
                int lastProvA = 0, tick = 0;
                while (query.Step())
                {
                    if ((++tick & 4095) == 0) ct.ThrowIfCancellationRequested();
                    var a = raw.sqlite3_column_int64(stmt, 0);
                    var b = raw.sqlite3_column_int64(stmt, 1);
                    if (a == b || raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL) continue;
                    var strength = (float)raw.sqlite3_column_double(stmt, 2);
                    if (strength <= 0 || !float.IsFinite(strength)) continue;
                    int idxA;
                    if (hasLastA && a == lastA) idxA = lastProvA;
                    else
                    {
                        idxA = nodeMap.GetOrAddDense(a, out var addedA);
                        if (addedA) { ids.Add(a); degrees.Add(0); }
                        (lastA, lastProvA, hasLastA) = (a, idxA, true);
                    }

                    var idxB = nodeMap.GetOrAddDense(b, out var addedB);
                    if (addedB) { ids.Add(b); degrees.Add(0); }
                    degrees.RefAt(idxA)++;
                    degrees.RefAt(idxB)++;
                    provA.Add(idxA);
                    provB.Add(idxB);
                    edgeW.Add((Half)Math.Min(strength, (float)Half.MaxValue));
                }
            }

            nodeMap.Dispose();
            if (provA.Count == 0) return (true, null);
            using var temp = SnapshotFile.BeginSave(SnapshotPath, Magic, key);
            if (!PairGraphBuilder.WriteSnapshotStreamedFromDense(temp.Writer, ids.AsSpan(), degrees.AsSpan(), provA.AsSpan(), provB.AsSpan(), edgeW.AsSpan(), generatedAt))
                return (true, null);

            var loaded = PublishStreamed(temp, key, generation, "co-read");
            if (loaded is null) return (false, null);
            Log.LogInformation("Loaded co-read graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                loaded.Count, loaded.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (SqliteException ex)
        {
            Log.LogWarning(ex, "Could not read the co-read graph at {Path}", DbPath);
            return (true, null);
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    protected override PairGraphIndex? LoadFromDatabase(CancellationToken ct, DateTime started)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var graph = PairGraphBuilder.Build(() => ReadPairs(conn, ct), ReadGeneratedAt(conn));
            if (graph.Count == 0) return null;
            Log.LogInformation("Loaded co-read graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                graph.Count, graph.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
            return graph;
        }
        catch (SqliteException ex)
        {
            Log.LogWarning(ex, "Could not read the co-read graph at {Path}", DbPath);
            return null;
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    private static IEnumerable<(long A, long B, float Weight)> ReadPairs(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT a_id, b_id, strength FROM pair";
        cmd.CommandTimeout = 120;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var a = reader.GetInt64(0);
            var b = reader.GetInt64(1);
            if (a == b) continue;
            var strength = reader.IsDBNull(2) ? 0 : reader.GetFloat(2);
            if (strength > 0 && float.IsFinite(strength)) yield return (a, b, strength);
        }
    }
}
