using System.Runtime.InteropServices;
using Maki.Metadata.Catalogue;
using SQLitePCL;

namespace Maki.Metadata.RecoGraph;

public sealed class RecoGraphCache(RecoGraphOptions options, ILogger<RecoGraphCache> logger)
    : SnapshotArtifactCacheBase<PairGraphIndex>(options.DatabasePath, ".pairs", 0x314F434552434B4D, "the co-recommendation graph", logger)
{
    protected override PairGraphIndex? ReadSnapshot(BinaryReader reader) => PairGraphIndex.ReadFrom(reader);
    protected override void WriteSnapshot(PairGraphIndex index, BinaryWriter writer) => index.WriteTo(writer);
    protected override bool IsMappedIndex(PairGraphIndex index) => index.IsMapped;
    protected override void LogSnapshotLoaded(PairGraphIndex saved, double elapsedMs) =>
        Log.LogInformation("Loaded co-recommendation graph from its snapshot: {Series} series, {Pairs} pairs in {Elapsed:F0}ms", saved.Count, saved.EdgeCount / 2, elapsedMs);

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
            using var aniCol = new NativeList<int>(pairCap);
            using var malCol = new NativeList<int>(pairCap);
            using var aniNonZero = new NativeList<int>(pairCap);
            using var malNonZero = new NativeList<int>(pairCap);

            using (var query = RawSql.Prepare(conn.Handle, "SELECT a_id, b_id, anilist_votes, mal_votes FROM pair"))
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
                    if (a == b) continue;
                    var aVotes = raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? 0 : raw.sqlite3_column_int(stmt, 2);
                    var mVotes = raw.sqlite3_column_type(stmt, 3) == raw.SQLITE_NULL ? 0 : raw.sqlite3_column_int(stmt, 3);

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
                    aniCol.Add(aVotes);
                    malCol.Add(mVotes);
                    if (aVotes > 0) aniNonZero.Add(aVotes);
                    if (mVotes > 0) malNonZero.Add(mVotes);
                }
            }

            nodeMap.Dispose();
            var pairCount = provA.Count;
            if (pairCount == 0) return (true, null);
            var aniScale = Percentile90(aniNonZero.AsSpan());
            var malScale = Percentile90(malNonZero.AsSpan());
            aniNonZero.Dispose();
            malNonZero.Dispose();

            var ratio = aniScale > 0 && malScale > 0 ? (double)aniScale / malScale : 1;
            using var edgeWBuf = NativeBuffer.Alloc((long)pairCount * sizeof(ushort));
            var edgeW = edgeWBuf.AsSpan<Half>(pairCount);
            var aniSpan = aniCol.AsSpan();
            var malSpan = malCol.AsSpan();
            for (var i = 0; i < pairCount; i++)
                edgeW[i] = (Half)Math.Min(aniSpan[i] + (float)Math.Round(malSpan[i] * ratio), (float)Half.MaxValue);
            aniCol.Dispose();
            malCol.Dispose();

            using var temp = SnapshotFile.BeginSave(SnapshotPath, Magic, key);
            if (!PairGraphBuilder.WriteSnapshotStreamedFromDense(temp.Writer, ids.AsSpan(), degrees.AsSpan(), provA.AsSpan(), provB.AsSpan(), edgeW, generatedAt))
                return (true, null);

            var loaded = PublishStreamed(temp, key, generation, "co-recommendation");
            if (loaded is null) return (false, null);
            Log.LogInformation("Loaded co-recommendation graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                loaded.Count, loaded.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
            return (true, loaded);
        }
        catch (SqliteException ex)
        {
            Log.LogWarning(ex, "Could not read the co-recommendation graph at {Path}", DbPath);
            return (true, null);
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    protected override PairGraphIndex? LoadFromDatabase(CancellationToken ct, DateTime started)
    {
        try
        {
            using var conn = ArtifactInstallerCore.OpenStagedReadOnly(DbPath);
            var pairs = ReadPairs(conn, ct);
            if (pairs.Count == 0) return null;
            var graph = PairGraphBuilder.Build(() => pairs, ReadGeneratedAt(conn));
            Log.LogInformation("Loaded co-recommendation graph: {Series} series, {Pairs} pairs in {Elapsed:F0}ms",
                graph.Count, graph.EdgeCount / 2, (DateTime.UtcNow - started).TotalMilliseconds);
            return graph;
        }
        catch (SqliteException ex)
        {
            Log.LogWarning(ex, "Could not read the co-recommendation graph at {Path}", DbPath);
            return null;
        }
        finally { PageCache.DropAfterScan(DbPath); }
    }

    private static List<(long A, long B, float Votes)> ReadPairs(SqliteConnection conn, CancellationToken ct)
    {
        var rawPairs = new List<(long A, long B, int AniList, int Mal)>();
        var aniList = new List<int>();
        var mal = new List<int>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT a_id, b_id, anilist_votes, mal_votes FROM pair";
            cmd.CommandTimeout = 120;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var a = reader.GetInt64(0);
                var b = reader.GetInt64(1);
                if (a == b) continue;
                var aVotes = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                var mVotes = reader.IsDBNull(3) ? 0 : reader.GetInt32(3);
                rawPairs.Add((a, b, aVotes, mVotes));
                if (aVotes > 0) aniList.Add(aVotes);
                if (mVotes > 0) mal.Add(mVotes);
            }
        }

        var aniScale = Percentile90(CollectionsMarshal.AsSpan(aniList));
        var malScale = Percentile90(CollectionsMarshal.AsSpan(mal));
        var ratio = aniScale > 0 && malScale > 0 ? (double)aniScale / malScale : 1;
        var scaled = new List<(long A, long B, float Votes)>(rawPairs.Count);
        foreach (var (a, b, aVotes, mVotes) in rawPairs) scaled.Add((a, b, aVotes + (float)Math.Round(mVotes * ratio)));
        return scaled;
    }

    private static int Percentile90(Span<int> values)
    {
        if (values.Length == 0) return 0;
        values.Sort();
        return values[Math.Min(values.Length - 1, (int)(values.Length * 0.9))];
    }
}
