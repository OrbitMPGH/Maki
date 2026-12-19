using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;
using Maki.Metadata.Catalogue;
using Maki.Metadata.Ease;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata;

/// <summary>
/// Compact binary wire descriptor nested inside a published artifact <c>manifest.json</c>.
/// Legacy clients ignore this field and download the top-level SQLite <c>.db.zst</c>; clients that
/// understand <see cref="WireVersion"/> download this much smaller archive and decode it once into
/// a durable, independently versioned memory-mapped file.
/// </summary>
public sealed record CompactArtifactManifest
{
    [JsonPropertyName("wireVersion")] public int WireVersion { get; init; }

    [JsonPropertyName("fileName")] public string? FileName { get; init; }

    [JsonPropertyName("url")] public string? Url { get; init; }

    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }

    [JsonPropertyName("uncompressedBytes")] public long UncompressedBytes { get; init; }

    [JsonPropertyName("sha256")] public string? Sha256 { get; init; }

    [JsonPropertyName("uncompressedSha256")] public string? UncompressedSha256 { get; init; }
}

public enum CompactArtifactKind : byte
{
    Coread = 1,
    Reco = 2,
    Ease = 3,
    Cohorts = 4,
}

/// <summary>
/// Bit-exact compact binary wire codec for Maki's graph and cohort artifacts (<c>coread</c>,
/// <c>reco</c>, <c>ease</c>, <c>cohorts</c>). Shared between <c>distribution/graph-artifact.cs</c>
/// (encoding validated builder SQLite exports) and the installers in <c>Maki.Metadata</c> (decoding
/// directly into durable versioned memory-mapped snapshots with zero LOH allocations).
/// </summary>
public static class CompactGraphWire
{
    public const int CurrentWireVersion = 1;

    /// <summary>
    /// Stable snapshot header key for durable files decoded from the wire format. Unlike disposable
    /// local caches (which embed <see cref="SnapshotFile.BuildIdentity"/>), durable files survive
    /// app upgrades until their own layout version changes.
    /// </summary>
    internal const string DurableSnapshotKey = "durable:v1";

    private const ulong WireMagic = 0x31455249574B4D00;   // "\0MKWIRE1"
    private const ulong WireTrailer = 0x2E444E45574B4D00; // "\0MKWEND."

    private const int MaxNodes = 10_000_000;
    private const int MaxPairs = 100_000_000;
    private const int MaxWeights = 100_000_000;
    private const int MaxCohortEntries = 100_000_000;
    private const int StreamBufferSize = 64 * 1024;

    private sealed record WireHeader(
        CompactArtifactKind Kind,
        int WireVersion,
        int FormatVersion,
        DateTime? GeneratedAt,
        string TrainingFold,
        string ReserveSpec,
        string BundleVersion,
        string Extra1,
        string Extra2);

    // -------------------------------------------------------------------------
    // Public API: Encoders (SQLite export -> compact wire file)
    // -------------------------------------------------------------------------

    /// <summary>Encodes a validated <c>coread-edges.db</c> export into bit-exact undirected wire form.</summary>
    public static void EncodeCoreadFromSqlite(string sqlitePath, string outWirePath)
    {
        using var conn = OpenReadOnly(sqlitePath);
        ArtifactChecks.RefusePerUserTables(conn, "fetcher's");
        ArtifactChecks.RequireIntegrity(conn, "co-read graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-read graph");

        var meta = ReadMetaMap(conn);
        var formatVersion = ParseFormatVersion(meta);
        var generatedAt = ParseGeneratedAt(meta);
        var trainingFold = meta.GetValueOrDefault("trainingFold", "all");
        if (IsFoldLimited(trainingFold))
        {
            throw new InvalidOperationException($"Refusing fold-limited co-read build ({trainingFold}).");
        }

        var reserveSpec = meta.GetValueOrDefault("reserveSpec", "none");
        var bundleVersion = meta.GetValueOrDefault("bundleVersion", "");

        var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
        using var nodeMap = new NativeLongIntMap(16_384);
        using var rawIds = new NativeList<long>(16_384);
        using var rawA = new NativeList<int>(65_536);
        using var rawB = new NativeList<int>(65_536);
        using var rawW = new NativeList<Half>(65_536);

        using (var query = RawSql.Prepare(handle, "SELECT a_id, b_id, strength FROM pair"))
        {
            var stmt = query.Handle;
            while (query.Step())
            {
                var a = raw.sqlite3_column_int64(stmt, 0);
                var b = raw.sqlite3_column_int64(stmt, 1);
                if (a == b || raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL)
                {
                    continue;
                }

                var strength = (float)raw.sqlite3_column_double(stmt, 2);
                if (strength <= 0f || !float.IsFinite(strength))
                {
                    continue;
                }

                var idxA = nodeMap.GetOrAddDense(a, out var addedA);
                if (addedA)
                {
                    rawIds.Add(a);
                }

                var idxB = nodeMap.GetOrAddDense(b, out var addedB);
                if (addedB)
                {
                    rawIds.Add(b);
                }

                rawA.Add(idxA);
                rawB.Add(idxB);
                rawW.Add((Half)Math.Min(strength, (float)Half.MaxValue));
            }
        }

        nodeMap.Dispose();
        var nodeCount = rawIds.Count;
        var pairCount = rawA.Count;
        if (nodeCount == 0 || pairCount == 0)
        {
            throw new InvalidOperationException("Co-read export holds no valid pairs.");
        }

        // Sort nodes by ascending MangaBaka id and build dense rank map.
        using var orderBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        var order = orderBuf.AsSpan<int>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            order[i] = i;
        }

        var idsSpan = rawIds.AsSpan();
        idsSpan.Sort(order);
        var rank = rankBuf.AsSpan<int>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            rank[order[i]] = i;
        }

        // Normalize every pair to (u < v), sort by (u, v), and drop any duplicate undirected pair.
        using var edgesBuf = NativeBuffer.Alloc((long)pairCount * sizeof(ulong));
        var edgeKeys = edgesBuf.AsSpan<ulong>(pairCount);
        using var edgeIdxBuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        var edgeIdx = edgeIdxBuf.AsSpan<int>(pairCount);
        var aSpan = rawA.AsSpan();
        var bSpan = rawB.AsSpan();
        for (var i = 0; i < pairCount; i++)
        {
            var u = rank[aSpan[i]];
            var v = rank[bSpan[i]];
            if (u > v)
            {
                (u, v) = (v, u);
            }

            edgeKeys[i] = ((ulong)(uint)u << 32) | (uint)v;
            edgeIdx[i] = i;
        }

        edgeKeys.Sort(edgeIdx);

        using var countsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        var counts = countsBuf.AsSpan<int>(nodeCount);
        counts.Clear();

        var uniqueCount = 0;
        ulong prevKey = ulong.MaxValue;
        for (var i = 0; i < pairCount; i++)
        {
            var key = edgeKeys[i];
            if (key == prevKey)
            {
                continue;
            }

            prevKey = key;
            edgeKeys[uniqueCount] = key;
            edgeIdx[uniqueCount] = edgeIdx[i];
            counts[(int)(key >> 32)]++;
            uniqueCount++;
        }

        var isNarrow = nodeCount <= ushort.MaxValue + 1;
        using var narrowDeltasBuf = isNarrow ? NativeBuffer.Alloc((long)uniqueCount * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideDeltasBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)uniqueCount * sizeof(uint));
        using var sortedWBuf = NativeBuffer.Alloc((long)uniqueCount * sizeof(ushort));

        var narrowDeltas = isNarrow ? narrowDeltasBuf.AsSpan<ushort>(uniqueCount) : default;
        var wideDeltas = isNarrow ? default : wideDeltasBuf.AsSpan<uint>(uniqueCount);
        var sortedW = sortedWBuf.AsSpan<Half>(uniqueCount);
        var wSpan = rawW.AsSpan();

        var pos = 0;
        for (var u = 0; u < nodeCount; u++)
        {
            var deg = counts[u];
            var prevV = u;
            for (var j = 0; j < deg; j++)
            {
                var v = (int)(uint)edgeKeys[pos];
                var delta = (uint)(v - prevV - 1);
                if (isNarrow)
                {
                    narrowDeltas[pos] = (ushort)delta;
                }
                else
                {
                    wideDeltas[pos] = delta;
                }

                sortedW[pos] = wSpan[edgeIdx[pos]];
                prevV = v;
                pos++;
            }
        }

        using var fs = new FileStream(outWirePath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
        using var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        WriteHeader(writer, new WireHeader(
            CompactArtifactKind.Coread, CurrentWireVersion, formatVersion, generatedAt,
            trainingFold, reserveSpec, bundleVersion, "", ""));
        writer.Write(nodeCount);
        writer.Write(uniqueCount);
        writer.Write(isNarrow);
        WriteDeltaIds(writer, idsSpan);
        WriteVarIntCounts(writer, counts);
        if (isNarrow)
        {
            WriteTransposedU16(writer, narrowDeltas);
        }
        else
        {
            WriteTransposedU32(writer, wideDeltas);
        }

        WriteTransposedHalf(writer, sortedW);
        writer.Write(WireTrailer);
    }

    /// <summary>Encodes a validated <c>reco-edges.db</c> export into bit-exact undirected wire form.</summary>
    public static void EncodeRecoFromSqlite(string sqlitePath, string outWirePath)
    {
        using var conn = OpenReadOnly(sqlitePath);
        ArtifactChecks.RefusePerUserTables(conn, "fetcher's");
        ArtifactChecks.RequireIntegrity(conn, "co-recommendation graph");
        ArtifactChecks.RefuseReservedBuild(conn, "co-recommendation graph");

        var meta = ReadMetaMap(conn);
        var formatVersion = ParseFormatVersion(meta);
        var generatedAt = ParseGeneratedAt(meta);
        var reserveSpec = meta.GetValueOrDefault("reserveSpec", "none");
        var bundleVersion = meta.GetValueOrDefault("bundleVersion", "");
        var providers = meta.GetValueOrDefault("providers", "");

        var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
        using var nodeMap = new NativeLongIntMap(16_384);
        using var rawIds = new NativeList<long>(16_384);
        using var rawA = new NativeList<int>(65_536);
        using var rawB = new NativeList<int>(65_536);
        using var rawAni = new NativeList<int>(65_536);
        using var rawMal = new NativeList<int>(65_536);

        using (var query = RawSql.Prepare(handle, "SELECT a_id, b_id, anilist_votes, mal_votes FROM pair"))
        {
            var stmt = query.Handle;
            while (query.Step())
            {
                var a = raw.sqlite3_column_int64(stmt, 0);
                var b = raw.sqlite3_column_int64(stmt, 1);
                if (a == b)
                {
                    continue;
                }

                var aVotes = raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL ? 0 : raw.sqlite3_column_int(stmt, 2);
                var mVotes = raw.sqlite3_column_type(stmt, 3) == raw.SQLITE_NULL ? 0 : raw.sqlite3_column_int(stmt, 3);
                if (aVotes < 0 || mVotes < 0)
                {
                    throw new InvalidOperationException("Co-recommendation export has negative votes.");
                }

                var idxA = nodeMap.GetOrAddDense(a, out var addedA);
                if (addedA)
                {
                    rawIds.Add(a);
                }

                var idxB = nodeMap.GetOrAddDense(b, out var addedB);
                if (addedB)
                {
                    rawIds.Add(b);
                }

                rawA.Add(idxA);
                rawB.Add(idxB);
                rawAni.Add(aVotes);
                rawMal.Add(mVotes);
            }
        }

        nodeMap.Dispose();
        var nodeCount = rawIds.Count;
        var pairCount = rawA.Count;
        if (nodeCount == 0 || pairCount == 0)
        {
            throw new InvalidOperationException("Co-recommendation export holds no valid pairs.");
        }

        using var orderBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        var order = orderBuf.AsSpan<int>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            order[i] = i;
        }

        var idsSpan = rawIds.AsSpan();
        idsSpan.Sort(order);
        var rank = rankBuf.AsSpan<int>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            rank[order[i]] = i;
        }

        using var edgesBuf = NativeBuffer.Alloc((long)pairCount * sizeof(ulong));
        var edgeKeys = edgesBuf.AsSpan<ulong>(pairCount);
        using var edgeIdxBuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        var edgeIdx = edgeIdxBuf.AsSpan<int>(pairCount);
        var aSpan = rawA.AsSpan();
        var bSpan = rawB.AsSpan();
        for (var i = 0; i < pairCount; i++)
        {
            var u = rank[aSpan[i]];
            var v = rank[bSpan[i]];
            if (u > v)
            {
                (u, v) = (v, u);
            }

            edgeKeys[i] = ((ulong)(uint)u << 32) | (uint)v;
            edgeIdx[i] = i;
        }

        edgeKeys.Sort(edgeIdx);

        using var countsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        var counts = countsBuf.AsSpan<int>(nodeCount);
        counts.Clear();

        var uniqueCount = 0;
        ulong prevKey = ulong.MaxValue;
        for (var i = 0; i < pairCount; i++)
        {
            var key = edgeKeys[i];
            if (key == prevKey)
            {
                continue;
            }

            prevKey = key;
            edgeKeys[uniqueCount] = key;
            edgeIdx[uniqueCount] = edgeIdx[i];
            counts[(int)(key >> 32)]++;
            uniqueCount++;
        }

        var isNarrow = nodeCount <= ushort.MaxValue + 1;
        using var narrowDeltasBuf = isNarrow ? NativeBuffer.Alloc((long)uniqueCount * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideDeltasBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)uniqueCount * sizeof(uint));
        using var sortedAniBuf = NativeBuffer.Alloc((long)uniqueCount * sizeof(int));
        using var sortedMalBuf = NativeBuffer.Alloc((long)uniqueCount * sizeof(int));

        var narrowDeltas = isNarrow ? narrowDeltasBuf.AsSpan<ushort>(uniqueCount) : default;
        var wideDeltas = isNarrow ? default : wideDeltasBuf.AsSpan<uint>(uniqueCount);
        var sortedAni = sortedAniBuf.AsSpan<int>(uniqueCount);
        var sortedMal = sortedMalBuf.AsSpan<int>(uniqueCount);
        var aniSpan = rawAni.AsSpan();
        var malSpan = rawMal.AsSpan();

        var pos = 0;
        for (var u = 0; u < nodeCount; u++)
        {
            var deg = counts[u];
            var prevV = u;
            for (var j = 0; j < deg; j++)
            {
                var v = (int)(uint)edgeKeys[pos];
                var delta = (uint)(v - prevV - 1);
                if (isNarrow)
                {
                    narrowDeltas[pos] = (ushort)delta;
                }
                else
                {
                    wideDeltas[pos] = delta;
                }

                var src = edgeIdx[pos];
                sortedAni[pos] = aniSpan[src];
                sortedMal[pos] = malSpan[src];
                prevV = v;
                pos++;
            }
        }

        using var fs = new FileStream(outWirePath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
        using var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        WriteHeader(writer, new WireHeader(
            CompactArtifactKind.Reco, CurrentWireVersion, formatVersion, generatedAt,
            "", reserveSpec, bundleVersion, providers, ""));
        writer.Write(nodeCount);
        writer.Write(uniqueCount);
        writer.Write(isNarrow);
        WriteDeltaIds(writer, idsSpan);
        WriteVarIntCounts(writer, counts);
        if (isNarrow)
        {
            WriteTransposedU16(writer, narrowDeltas);
        }
        else
        {
            WriteTransposedU32(writer, wideDeltas);
        }

        WriteVarIntCounts(writer, sortedAni);
        WriteVarIntCounts(writer, sortedMal);
        writer.Write(WireTrailer);
    }

    /// <summary>Encodes a validated <c>ease-table.db</c> export into bit-exact fp32 directed wire form.</summary>
    public static void EncodeEaseFromSqlite(string sqlitePath, string outWirePath)
    {
        using var conn = OpenReadOnly(sqlitePath);
        ArtifactChecks.RefusePerUserTables(conn, "builder's");
        ArtifactChecks.RequireIntegrity(conn, "EASE table");
        ArtifactChecks.RefuseReservedBuild(conn, "EASE table");

        var meta = ReadMetaMap(conn);
        var formatVersion = ParseFormatVersion(meta);
        var generatedAt = ParseGeneratedAt(meta);
        var trainingFold = meta.GetValueOrDefault("trainingFold", "");
        if (string.IsNullOrWhiteSpace(trainingFold) || IsFoldLimited(trainingFold))
        {
            throw new InvalidOperationException($"Refusing fold-limited or unlabeled EASE build ('{trainingFold}').");
        }

        var reserveSpec = meta.GetValueOrDefault("reserveSpec", "none");
        var bundleVersion = meta.GetValueOrDefault("bundleVersion", "");

        var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
        using var itemMap = new NativeLongIntMap(16_384);
        using var rawItems = new NativeList<long>(16_384);
        using var seeds = new NativeList<long>(16_384);
        using var counts = new NativeList<int>(16_384);
        using var rawTargets = new NativeList<int>(131_072);
        using var rawWeights = new NativeList<float>(131_072);

        long lastSeed = 0;
        long lastTarget = 0;
        var hasLast = false;
        using (var query = RawSql.Prepare(handle, "SELECT seed_id, item_id, weight FROM weight ORDER BY seed_id, item_id"))
        {
            var stmt = query.Handle;
            while (query.Step())
            {
                var seed = raw.sqlite3_column_int64(stmt, 0);
                var target = raw.sqlite3_column_int64(stmt, 1);
                if (seed == target || raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL)
                {
                    continue;
                }

                var weight = (float)raw.sqlite3_column_double(stmt, 2);
                if (!float.IsFinite(weight) || weight == 0f)
                {
                    continue;
                }

                if (hasLast && seed == lastSeed && target == lastTarget)
                {
                    continue;
                }

                if (!hasLast || seed != lastSeed)
                {
                    seeds.Add(seed);
                    counts.Add(0);
                }

                var slot = itemMap.GetOrAddDense(target, out var added);
                if (added)
                {
                    rawItems.Add(target);
                }

                counts.RefAt(counts.Count - 1)++;
                rawTargets.Add(slot);
                rawWeights.Add(weight);
                lastSeed = seed;
                lastTarget = target;
                hasLast = true;
            }
        }

        itemMap.Dispose();
        var seedCount = seeds.Count;
        var itemCount = rawItems.Count;
        var weightCount = rawWeights.Count;
        if (seedCount == 0 || itemCount == 0 || weightCount == 0)
        {
            throw new InvalidOperationException("EASE export holds no valid weights.");
        }

        // Sort target item ids and remap target indices to ascending item rank.
        using var bySlotBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        var bySlot = bySlotBuf.AsSpan<int>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            bySlot[i] = i;
        }

        var itemsSpan = rawItems.AsSpan();
        itemsSpan.Sort(bySlot);
        var rank = rankBuf.AsSpan<int>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            rank[bySlot[i]] = i;
        }

        var isNarrow = itemCount <= ushort.MaxValue + 1;
        using var narrowDeltasBuf = isNarrow ? NativeBuffer.Alloc((long)weightCount * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideDeltasBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)weightCount * sizeof(uint));
        var narrowDeltas = isNarrow ? narrowDeltasBuf.AsSpan<ushort>(weightCount) : default;
        var wideDeltas = isNarrow ? default : wideDeltasBuf.AsSpan<uint>(weightCount);

        var targetsSpan = rawTargets.AsSpan();
        var countsSpan = counts.AsSpan();
        var pos = 0;
        for (var s = 0; s < seedCount; s++)
        {
            var deg = countsSpan[s];
            var prev = -1;
            for (var j = 0; j < deg; j++)
            {
                var ranked = rank[targetsSpan[pos]];
                var delta = (uint)(ranked - prev - 1);
                if (isNarrow)
                {
                    narrowDeltas[pos] = (ushort)delta;
                }
                else
                {
                    wideDeltas[pos] = delta;
                }

                prev = ranked;
                pos++;
            }
        }

        using var fs = new FileStream(outWirePath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
        using var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        WriteHeader(writer, new WireHeader(
            CompactArtifactKind.Ease, CurrentWireVersion, formatVersion, generatedAt,
            trainingFold, reserveSpec, bundleVersion, "", ""));
        writer.Write(seedCount);
        writer.Write(itemCount);
        writer.Write(weightCount);
        writer.Write(isNarrow);
        WriteDeltaIds(writer, seeds.AsSpan());
        WriteDeltaIds(writer, itemsSpan);
        WriteVarIntCounts(writer, countsSpan);
        if (isNarrow)
        {
            WriteTransposedU16(writer, narrowDeltas);
        }
        else
        {
            WriteTransposedU32(writer, wideDeltas);
        }

        WriteTransposedFloat(writer, rawWeights.AsSpan());
        writer.Write(WireTrailer);
    }

    /// <summary>Encodes a validated <c>reader-cohorts.db</c> export into bit-exact wire form.</summary>
    public static void EncodeCohortsFromSqlite(string sqlitePath, string outWirePath)
    {
        using var conn = OpenReadOnly(sqlitePath);
        ArtifactChecks.RefusePerUserTables(conn, "fetcher's");
        ArtifactChecks.RequireIntegrity(conn, "reader cohorts");
        ArtifactChecks.RefuseReservedBuild(conn, "reader cohorts");

        var meta = ReadMetaMap(conn);
        var formatVersion = ParseFormatVersion(meta);
        var generatedAt = ParseGeneratedAt(meta);
        var trainingFold = meta.GetValueOrDefault("trainingFold", "");
        if (string.IsNullOrWhiteSpace(trainingFold) || IsFoldLimited(trainingFold))
        {
            throw new InvalidOperationException($"Refusing fold-limited or unlabeled cohorts build ('{trainingFold}').");
        }

        var tasteFold = meta.GetValueOrDefault("tasteTrainingFold", "");
        if (IsFoldLimited(tasteFold))
        {
            throw new InvalidOperationException($"Refusing cohorts built on fold-limited taste space ('{tasteFold}').");
        }

        var reserveSpec = meta.GetValueOrDefault("reserveSpec", "none");
        var tasteReserveSpec = meta.GetValueOrDefault("tasteReserveSpec", "none");
        if (ArtifactChecks.IsManifestReserveLimited(tasteReserveSpec))
        {
            throw new InvalidOperationException($"Refusing cohorts built on reserve-excluded taste space ('{tasteReserveSpec}').");
        }

        var bundleVersion = meta.GetValueOrDefault("bundleVersion", "");
        var completionP99 = int.TryParse(meta.GetValueOrDefault("completionP99", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p99) ? p99 : 0;

        var cohortReadersList = new List<int>(32);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT cohort, readers FROM cohort ORDER BY cohort";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.GetInt32(0) != cohortReadersList.Count)
                {
                    throw new InvalidOperationException("Cohort ids are not contiguous 0..n-1.");
                }

                var readers = r.GetInt32(1);
                if (readers <= 0)
                {
                    throw new InvalidOperationException("Cohort has non-positive reader count.");
                }

                cohortReadersList.Add(readers);
            }
        }

        if (cohortReadersList.Count is 0 or > byte.MaxValue)
        {
            throw new InvalidOperationException($"Invalid cohort count ({cohortReadersList.Count}).");
        }

        var cohortReaders = cohortReadersList.ToArray();
        var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");

        using var idMap = new NativeLongIntMap(16_384);
        using var denseIds = new NativeList<long>(16_384);
        using var gCompletions = new NativeList<int>(16_384);
        using var gRaters = new NativeList<int>(16_384);
        using var gMean = new NativeList<float>(16_384);

        using (var query = RawSql.Prepare(handle, "SELECT id, completions, raters, mean FROM item_global"))
        {
            var stmt = query.Handle;
            while (query.Step())
            {
                var id = raw.sqlite3_column_int64(stmt, 0);
                var completions = raw.sqlite3_column_int(stmt, 1);
                var raters = raw.sqlite3_column_int(stmt, 2);
                var mean = raw.sqlite3_column_type(stmt, 3) == raw.SQLITE_NULL
                    ? 0f
                    : (float)raw.sqlite3_column_double(stmt, 3);
                if (!(mean > 0f))
                {
                    mean = 0f;
                }

                var dense = idMap.GetOrAddDense(id, out var added);
                if (added)
                {
                    denseIds.Add(id);
                    gCompletions.Add(completions);
                    gRaters.Add(raters);
                    gMean.Add(mean);
                }
                else
                {
                    gCompletions.RefAt(dense) = completions;
                    gRaters.RefAt(dense) = raters;
                    gMean.RefAt(dense) = mean;
                }
            }
        }

        var globalCount = denseIds.Count;
        if (globalCount == 0)
        {
            throw new InvalidOperationException("Cohorts export holds no global rows.");
        }

        using var degrees = new NativeList<int>(Math.Max(globalCount, 16_384));
        for (var i = 0; i < globalCount; i++)
        {
            degrees.Add(0);
        }

        using var cDense = new NativeList<int>(65_536);
        using var cCohort = new NativeList<byte>(65_536);
        using var cCompletions = new NativeList<int>(65_536);
        using var cRaters = new NativeList<int>(65_536);
        using var cMean = new NativeList<float>(65_536);

        using (var query = RawSql.Prepare(handle, "SELECT id, cohort, completions, raters, mean FROM cohort_item ORDER BY id, cohort"))
        {
            var stmt = query.Handle;
            while (query.Step())
            {
                var cohort = raw.sqlite3_column_int(stmt, 1);
                if (cohort < 0 || cohort >= cohortReaders.Length)
                {
                    continue;
                }

                var id = raw.sqlite3_column_int64(stmt, 0);
                var dense = idMap.GetOrAddDense(id, out var added);
                if (added)
                {
                    denseIds.Add(id);
                    degrees.Add(0);
                }

                degrees.RefAt(dense)++;
                cDense.Add(dense);
                cCohort.Add((byte)cohort);
                cCompletions.Add(raw.sqlite3_column_int(stmt, 2));
                cRaters.Add(raw.sqlite3_column_int(stmt, 3));
                var mean = raw.sqlite3_column_type(stmt, 4) == raw.SQLITE_NULL
                    ? 0f
                    : (float)raw.sqlite3_column_double(stmt, 4);
                cMean.Add(mean > 0f ? mean : 0f);
            }
        }

        idMap.Dispose();
        var itemCount = denseIds.Count;
        var entryCount = cDense.Count;
        if (entryCount == 0)
        {
            throw new InvalidOperationException("Cohorts export holds no cohort rows.");
        }

        using var orderBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        var order = orderBuf.AsSpan<int>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            order[i] = i;
        }

        var rawIds = denseIds.AsSpan();
        rawIds.Sort(order);

        using var sortedGCompBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var sortedGRatersBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var sortedGMeanBuf = NativeBuffer.Alloc((long)itemCount * sizeof(float));
        using var slotCountsBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var offsetsBuf = NativeBuffer.Alloc((long)(itemCount + 1) * sizeof(int));

        var sortedGComp = sortedGCompBuf.AsSpan<int>(itemCount);
        var sortedGRaters = sortedGRatersBuf.AsSpan<int>(itemCount);
        var sortedGMean = sortedGMeanBuf.AsSpan<float>(itemCount);
        var slotCounts = slotCountsBuf.AsSpan<int>(itemCount);
        var rank = rankBuf.AsSpan<int>(itemCount);
        var offsets = offsetsBuf.AsSpan<int>(itemCount + 1);
        offsets[0] = 0;

        var rawGComp = gCompletions.AsSpan();
        var rawGRaters = gRaters.AsSpan();
        var rawGMean = gMean.AsSpan();
        var rawDegrees = degrees.AsSpan();
        var running = 0;
        for (var slot = 0; slot < itemCount; slot++)
        {
            var d = order[slot];
            rank[d] = slot;
            slotCounts[slot] = rawDegrees[d];
            running = checked(running + rawDegrees[d]);
            offsets[slot + 1] = running;
            if (d < globalCount)
            {
                sortedGComp[slot] = rawGComp[d];
                sortedGRaters[slot] = rawGRaters[d];
                sortedGMean[slot] = rawGMean[d];
            }
            else
            {
                sortedGComp[slot] = 0;
                sortedGRaters[slot] = 0;
                sortedGMean[slot] = 0f;
            }
        }

        using var eCohortBuf = NativeBuffer.Alloc(entryCount);
        using var eCompBuf = NativeBuffer.Alloc((long)entryCount * sizeof(int));
        using var eRatersBuf = NativeBuffer.Alloc((long)entryCount * sizeof(int));
        using var eMeanBuf = NativeBuffer.Alloc((long)entryCount * sizeof(float));
        using var cursorBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));

        var eCohort = eCohortBuf.AsSpan<byte>(entryCount);
        var eComp = eCompBuf.AsSpan<int>(entryCount);
        var eRaters = eRatersBuf.AsSpan<int>(entryCount);
        var eMean = eMeanBuf.AsSpan<float>(entryCount);
        var cursor = cursorBuf.AsSpan<int>(itemCount);
        cursor.Clear();

        var rawCDense = cDense.AsSpan();
        var rawCCohort = cCohort.AsSpan();
        var rawCComp = cCompletions.AsSpan();
        var rawCRaters = cRaters.AsSpan();
        var rawCMean = cMean.AsSpan();
        for (var i = 0; i < entryCount; i++)
        {
            var slot = rank[rawCDense[i]];
            var at = offsets[slot] + cursor[slot]++;
            eCohort[at] = rawCCohort[i];
            eComp[at] = rawCComp[i];
            eRaters[at] = rawCRaters[i];
            eMean[at] = rawCMean[i];
        }

        // Exact float32 mean dictionary if <= 65,535 distinct values.
        var meanLookup = new Dictionary<int, ushort>(4096);
        var meanDict = new List<float>(4096);
        var useDict = TryBuildMeanDict(sortedGMean, meanLookup, meanDict)
            && TryBuildMeanDict(eMean, meanLookup, meanDict);

        using var fs = new FileStream(outWirePath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize);
        using var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        WriteHeader(writer, new WireHeader(
            CompactArtifactKind.Cohorts, CurrentWireVersion, formatVersion, generatedAt,
            trainingFold, reserveSpec, bundleVersion, tasteFold, tasteReserveSpec));
        writer.Write(cohortReaders.Length);
        for (var i = 0; i < cohortReaders.Length; i++)
        {
            writer.Write(cohortReaders[i]);
        }

        writer.Write(completionP99);
        writer.Write(itemCount);
        writer.Write(entryCount);
        writer.Write(useDict);
        WriteDeltaIds(writer, rawIds);
        WriteVarIntCounts(writer, sortedGComp);
        WriteVarIntCounts(writer, sortedGRaters);
        WriteVarIntCounts(writer, slotCounts);
        writer.Write(eCohort);
        WriteVarIntCounts(writer, eComp);
        WriteVarIntCounts(writer, eRaters);

        if (useDict)
        {
            var dictSpan = CollectionsMarshal.AsSpan(meanDict);
            writer.Write(dictSpan.Length);
            WriteTransposedFloat(writer, dictSpan);
            WriteMeanIndicesTransposed(writer, sortedGMean, meanLookup);
            WriteMeanIndicesTransposed(writer, eMean, meanLookup);
        }
        else
        {
            WriteTransposedFloat(writer, sortedGMean);
            WriteTransposedFloat(writer, eMean);
        }

        writer.Write(WireTrailer);
    }

    // -------------------------------------------------------------------------
    // Public/Internal API: Decoders (compact wire file -> validated durable file)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Validates a staged co-read wire file and decodes it directly into a durable
    /// <see cref="PairGraphIndex"/> file at <paramref name="outDurablePath"/>.
    /// </summary>
    internal static long DecodeCoreadToDurable(
        string wirePath,
        string outDurablePath,
        ulong durableMagic,
        int maxSupportedFormatVersion,
        long minPairs,
        long advertisedPairs)
    {
        using var fs = new FileStream(wirePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
        var header = ReadAndValidateHeader(reader, CompactArtifactKind.Coread, maxSupportedFormatVersion, "co-read graph");
        if (IsFoldLimited(header.TrainingFold))
        {
            throw new InvalidOperationException(
                $"downloaded graph is a fold-limited evaluation build (trained on folds '{header.TrainingFold}')");
        }

        var nodeCount = ReadBoundedInt(reader, 2, MaxNodes, "nodeCount");
        var pairCount = ReadBoundedInt(reader, 1, MaxPairs, "pairCount");
        var isNarrow = reader.ReadBoolean();
        if (isNarrow && nodeCount > ushort.MaxValue + 1)
        {
            throw new InvalidDataException("narrow index flag set for more than 65,536 nodes");
        }

        ValidateCountFloor(pairCount, minPairs, advertisedPairs, "pairs", "graph");

        using var idsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(long));
        using var countsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var degreesBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var provABuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        using var provBBuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        using var weightsBuf = NativeBuffer.Alloc((long)pairCount * sizeof(ushort));

        var ids = idsBuf.AsSpan<long>(nodeCount);
        var counts = countsBuf.AsSpan<int>(nodeCount);
        var degrees = degreesBuf.AsSpan<int>(nodeCount);
        var provA = provABuf.AsSpan<int>(pairCount);
        var provB = provBBuf.AsSpan<int>(pairCount);
        var weights = weightsBuf.AsSpan<Half>(pairCount);
        degrees.Clear();

        ReadDeltaIds(reader, ids);
        var sumCounts = ReadVarIntCounts(reader, counts, pairCount);
        if (sumCounts != pairCount)
        {
            throw new InvalidDataException($"edge count sum {sumCounts} does not match header pairCount {pairCount}");
        }

        using var narrowDeltasBuf = isNarrow ? NativeBuffer.Alloc((long)pairCount * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideDeltasBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)pairCount * sizeof(uint));
        var narrowDeltas = isNarrow ? narrowDeltasBuf.AsSpan<ushort>(pairCount) : default;
        var wideDeltas = isNarrow ? default : wideDeltasBuf.AsSpan<uint>(pairCount);

        if (isNarrow)
        {
            ReadTransposedU16(reader, narrowDeltas);
        }
        else
        {
            ReadTransposedU32(reader, wideDeltas);
        }

        ReadTransposedHalf(reader, weights);
        RequireTrailerAndEof(reader);

        var pos = 0;
        for (var u = 0; u < nodeCount; u++)
        {
            var deg = counts[u];
            long prevV = u;
            for (var j = 0; j < deg; j++)
            {
                var delta = isNarrow ? (long)narrowDeltas[pos] : wideDeltas[pos];
                var v = prevV + 1 + delta;
                if (v <= u || v >= nodeCount)
                {
                    throw new InvalidDataException($"co-read neighbour index {v} out of range for node {u} (nodes={nodeCount})");
                }

                var w = weights[pos];
                if (!Half.IsFinite(w) || w <= Half.Zero)
                {
                    throw new InvalidDataException("downloaded graph has missing or non-positive strengths");
                }

                provA[pos] = u;
                provB[pos] = (int)v;
                degrees[u]++;
                degrees[(int)v]++;
                prevV = v;
                pos++;
            }
        }

        using (var durable = BeginDurableWrite(outDurablePath, durableMagic))
        {
            if (!PairGraphBuilder.WriteSnapshotStreamedFromDense(
                    durable.Writer, ids, degrees, provA, provB, weights, header.GeneratedAt))
            {
                throw new InvalidDataException("failed to write durable co-read graph");
            }

            durable.Finish();
        }

        VerifyDurableRead(outDurablePath, durableMagic, PairGraphIndex.ReadFrom, "co-read graph");
        return pairCount;
    }

    /// <summary>
    /// Validates a staged co-recommendation wire file and decodes it directly into a durable
    /// <see cref="PairGraphIndex"/> file at <paramref name="outDurablePath"/> using the exact same
    /// per-provider p90 rescaling as <see cref="RecoGraphCache"/>.
    /// </summary>
    internal static long DecodeRecoToDurable(
        string wirePath,
        string outDurablePath,
        ulong durableMagic,
        int maxSupportedFormatVersion,
        long minPairs,
        long advertisedPairs)
    {
        using var fs = new FileStream(wirePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
        var header = ReadAndValidateHeader(reader, CompactArtifactKind.Reco, maxSupportedFormatVersion, "co-recommendation graph");

        var nodeCount = ReadBoundedInt(reader, 2, MaxNodes, "nodeCount");
        var pairCount = ReadBoundedInt(reader, 1, MaxPairs, "pairCount");
        var isNarrow = reader.ReadBoolean();
        if (isNarrow && nodeCount > ushort.MaxValue + 1)
        {
            throw new InvalidDataException("narrow index flag set for more than 65,536 nodes");
        }

        ValidateCountFloor(pairCount, minPairs, advertisedPairs, "pairs", "graph");

        using var idsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(long));
        using var countsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var degreesBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var provABuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        using var provBBuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        using var aniBuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));
        using var malBuf = NativeBuffer.Alloc((long)pairCount * sizeof(int));

        var ids = idsBuf.AsSpan<long>(nodeCount);
        var counts = countsBuf.AsSpan<int>(nodeCount);
        var degrees = degreesBuf.AsSpan<int>(nodeCount);
        var provA = provABuf.AsSpan<int>(pairCount);
        var provB = provBBuf.AsSpan<int>(pairCount);
        var ani = aniBuf.AsSpan<int>(pairCount);
        var mal = malBuf.AsSpan<int>(pairCount);
        degrees.Clear();

        ReadDeltaIds(reader, ids);
        var sumCounts = ReadVarIntCounts(reader, counts, pairCount);
        if (sumCounts != pairCount)
        {
            throw new InvalidDataException($"edge count sum {sumCounts} does not match header pairCount {pairCount}");
        }

        using var narrowDeltasBuf = isNarrow ? NativeBuffer.Alloc((long)pairCount * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideDeltasBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)pairCount * sizeof(uint));
        var narrowDeltas = isNarrow ? narrowDeltasBuf.AsSpan<ushort>(pairCount) : default;
        var wideDeltas = isNarrow ? default : wideDeltasBuf.AsSpan<uint>(pairCount);

        if (isNarrow)
        {
            ReadTransposedU16(reader, narrowDeltas);
        }
        else
        {
            ReadTransposedU32(reader, wideDeltas);
        }

        ReadVarIntCounts(reader, ani, long.MaxValue);
        ReadVarIntCounts(reader, mal, long.MaxValue);
        RequireTrailerAndEof(reader);

        using var aniNonZero = new NativeList<int>(Math.Max(16, pairCount / 2));
        using var malNonZero = new NativeList<int>(Math.Max(16, pairCount / 2));

        var pos = 0;
        for (var u = 0; u < nodeCount; u++)
        {
            var deg = counts[u];
            long prevV = u;
            for (var j = 0; j < deg; j++)
            {
                var delta = isNarrow ? (long)narrowDeltas[pos] : wideDeltas[pos];
                var v = prevV + 1 + delta;
                if (v <= u || v >= nodeCount)
                {
                    throw new InvalidDataException($"reco neighbour index {v} out of range for node {u} (nodes={nodeCount})");
                }

                var aVotes = ani[pos];
                var mVotes = mal[pos];
                if (aVotes < 0 || mVotes < 0)
                {
                    throw new InvalidDataException("downloaded graph has negative vote counts");
                }

                if (aVotes > 0)
                {
                    aniNonZero.Add(aVotes);
                }

                if (mVotes > 0)
                {
                    malNonZero.Add(mVotes);
                }

                provA[pos] = u;
                provB[pos] = (int)v;
                degrees[u]++;
                degrees[(int)v]++;
                prevV = v;
                pos++;
            }
        }

        if (aniNonZero.Count == 0 && malNonZero.Count == 0)
        {
            throw new InvalidDataException("downloaded graph has zero votes across all pairs");
        }

        var aniListScale = Percentile90(aniNonZero.AsSpan());
        var malScale = Percentile90(malNonZero.AsSpan());
        var ratio = aniListScale > 0 && malScale > 0 ? (double)aniListScale / malScale : 1.0;

        using var weightsBuf = NativeBuffer.Alloc((long)pairCount * sizeof(ushort));
        var weights = weightsBuf.AsSpan<Half>(pairCount);
        for (var i = 0; i < pairCount; i++)
        {
            var w = ani[i] + (float)Math.Round(mal[i] * ratio);
            weights[i] = (Half)Math.Min(w, (float)Half.MaxValue);
        }

        using (var durable = BeginDurableWrite(outDurablePath, durableMagic))
        {
            if (!PairGraphBuilder.WriteSnapshotStreamedFromDense(
                    durable.Writer, ids, degrees, provA, provB, weights, header.GeneratedAt))
            {
                throw new InvalidDataException("failed to write durable co-recommendation graph");
            }

            durable.Finish();
        }

        VerifyDurableRead(outDurablePath, durableMagic, PairGraphIndex.ReadFrom, "co-recommendation graph");
        return pairCount;
    }

    /// <summary>
    /// Validates a staged EASE wire file and decodes it directly into a durable
    /// <see cref="EaseTable"/> file at <paramref name="outDurablePath"/>.
    /// </summary>
    internal static long DecodeEaseToDurable(
        string wirePath,
        string outDurablePath,
        ulong durableMagic,
        int maxSupportedFormatVersion,
        long minWeights,
        long advertisedWeights)
    {
        using var fs = new FileStream(wirePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
        var header = ReadAndValidateHeader(reader, CompactArtifactKind.Ease, maxSupportedFormatVersion, "EASE table");
        if (string.IsNullOrWhiteSpace(header.TrainingFold))
        {
            throw new InvalidOperationException("downloaded table does not say which readers it was trained on");
        }

        if (IsFoldLimited(header.TrainingFold))
        {
            throw new InvalidOperationException(
                $"downloaded table is a fold-limited evaluation build (trained on folds '{header.TrainingFold}')");
        }

        var seedCount = ReadBoundedInt(reader, 1, MaxNodes, "seedCount");
        var itemCount = ReadBoundedInt(reader, 1, MaxNodes, "itemCount");
        var weightCount = ReadBoundedInt(reader, 1, MaxWeights, "weightCount");
        var isNarrow = reader.ReadBoolean();
        if (isNarrow && itemCount > ushort.MaxValue + 1)
        {
            throw new InvalidDataException("narrow target flag set for more than 65,536 items");
        }

        ValidateCountFloor(weightCount, minWeights, advertisedWeights, "weights", "table");

        using var seedsBuf = NativeBuffer.Alloc((long)seedCount * sizeof(long));
        using var itemsBuf = NativeBuffer.Alloc((long)itemCount * sizeof(long));
        using var countsBuf = NativeBuffer.Alloc((long)seedCount * sizeof(int));
        using var offsetsBuf = NativeBuffer.Alloc((long)(seedCount + 1) * sizeof(int));
        using var narrowTargetsBuf = isNarrow ? NativeBuffer.Alloc((long)weightCount * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideTargetsBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)weightCount * sizeof(int));
        using var weightsBuf = NativeBuffer.Alloc((long)weightCount * sizeof(float));

        var seeds = seedsBuf.AsSpan<long>(seedCount);
        var items = itemsBuf.AsSpan<long>(itemCount);
        var counts = countsBuf.AsSpan<int>(seedCount);
        var offsets = offsetsBuf.AsSpan<int>(seedCount + 1);
        var narrowTargets = isNarrow ? narrowTargetsBuf.AsSpan<ushort>(weightCount) : default;
        var wideTargets = isNarrow ? default : wideTargetsBuf.AsSpan<int>(weightCount);
        var weights = weightsBuf.AsSpan<float>(weightCount);

        ReadDeltaIds(reader, seeds);
        ReadDeltaIds(reader, items);
        var sumCounts = ReadVarIntCounts(reader, counts, weightCount);
        if (sumCounts != weightCount)
        {
            throw new InvalidDataException($"weight count sum {sumCounts} does not match header weightCount {weightCount}");
        }

        using var wideDeltasBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)weightCount * sizeof(uint));
        var wideDeltas = isNarrow ? default : wideDeltasBuf.AsSpan<uint>(weightCount);
        if (isNarrow)
        {
            ReadTransposedU16(reader, narrowTargets);
        }
        else
        {
            ReadTransposedU32(reader, wideDeltas);
        }

        ReadTransposedFloat(reader, weights);
        RequireTrailerAndEof(reader);

        offsets[0] = 0;
        var pos = 0;
        for (var s = 0; s < seedCount; s++)
        {
            var seedId = seeds[s];
            var deg = counts[s];
            long prev = -1;
            for (var j = 0; j < deg; j++)
            {
                var delta = isNarrow ? (long)narrowTargets[pos] : wideDeltas[pos];
                var target = prev + 1 + delta;
                if (target < 0 || target >= itemCount)
                {
                    throw new InvalidDataException($"EASE target index {target} out of range (items={itemCount})");
                }

                if (items[(int)target] == seedId)
                {
                    throw new InvalidDataException("downloaded table has self-weights");
                }

                var w = weights[pos];
                if (!float.IsFinite(w) || w == 0f)
                {
                    throw new InvalidDataException("downloaded table has missing, zero or non-finite weights");
                }

                if (isNarrow)
                {
                    narrowTargets[pos] = (ushort)target;
                }
                else
                {
                    wideTargets[pos] = (int)target;
                }

                prev = target;
                pos++;
            }

            offsets[s + 1] = pos;
        }

        using (var durable = BeginDurableWrite(outDurablePath, durableMagic))
        {
            var writer = durable.Writer;
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)seeds);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)items);
            writer.Write(isNarrow);
            if (isNarrow)
            {
                SnapshotFile.WriteArray(writer, (ReadOnlySpan<ushort>)narrowTargets);
            }
            else
            {
                SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)wideTargets);
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)weights);
            writer.Write(header.GeneratedAt?.ToBinary() ?? 0L);
            writer.Write(header.GeneratedAt.HasValue);
            durable.Finish();
        }

        VerifyDurableRead(outDurablePath, durableMagic, EaseTable.ReadFrom, "EASE table");
        return weightCount;
    }

    /// <summary>
    /// Validates a staged reader-cohorts wire file and decodes it directly into a durable compact v2
    /// <see cref="ReaderCohortIndex"/> file at <paramref name="outDurablePath"/>.
    /// </summary>
    internal static long DecodeCohortsToDurable(
        string wirePath,
        string outDurablePath,
        ulong durableMagic,
        int maxSupportedFormatVersion,
        long minCohortItems,
        long advertisedCohortItems)
    {
        using var fs = new FileStream(wirePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
        var header = ReadAndValidateHeader(reader, CompactArtifactKind.Cohorts, maxSupportedFormatVersion, "reader cohorts");
        if (IsFoldLimited(header.TrainingFold) || IsFoldLimited(header.Extra1))
        {
            throw new InvalidOperationException("downloaded file is a fold-limited evaluation build, not a full one");
        }

        if (ArtifactChecks.IsManifestReserveLimited(header.Extra2))
        {
            throw new InvalidOperationException(
                $"downloaded reader cohorts declares tasteReserveSpec='{header.Extra2}' and cannot be installed");
        }

        var cohortCount = ReadBoundedInt(reader, 1, byte.MaxValue, "cohortCount");
        var cohortReaders = new int[cohortCount];
        for (var i = 0; i < cohortCount; i++)
        {
            var r = reader.ReadInt32();
            if (r <= 0)
            {
                throw new InvalidDataException("downloaded file has cohorts with no readers");
            }

            cohortReaders[i] = r;
        }

        var completionP99 = reader.ReadInt32();
        var itemCount = ReadBoundedInt(reader, 1, MaxNodes, "itemCount");
        var entryCount = ReadBoundedInt(reader, 1, MaxCohortEntries, "entryCount");
        var useDict = reader.ReadBoolean();
        ValidateCountFloor(entryCount, minCohortItems, advertisedCohortItems, "cohort rows", "file");

        using var idsBuf = NativeBuffer.Alloc((long)itemCount * sizeof(long));
        using var gCompBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var gRatersBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var gMeanBuf = NativeBuffer.Alloc((long)itemCount * sizeof(float));
        using var slotCountsBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var offsetsBuf = NativeBuffer.Alloc((long)(itemCount + 1) * sizeof(int));
        using var eCohortBuf = NativeBuffer.Alloc(entryCount);
        using var eCompBuf = NativeBuffer.Alloc((long)entryCount * sizeof(int));
        using var eRatersBuf = NativeBuffer.Alloc((long)entryCount * sizeof(int));
        using var eMeanBuf = NativeBuffer.Alloc((long)entryCount * sizeof(float));

        var ids = idsBuf.AsSpan<long>(itemCount);
        var gComp = gCompBuf.AsSpan<int>(itemCount);
        var gRaters = gRatersBuf.AsSpan<int>(itemCount);
        var gMean = gMeanBuf.AsSpan<float>(itemCount);
        var slotCounts = slotCountsBuf.AsSpan<int>(itemCount);
        var offsets = offsetsBuf.AsSpan<int>(itemCount + 1);
        var eCohort = eCohortBuf.AsSpan<byte>(entryCount);
        var eComp = eCompBuf.AsSpan<int>(entryCount);
        var eRaters = eRatersBuf.AsSpan<int>(entryCount);
        var eMean = eMeanBuf.AsSpan<float>(entryCount);

        ReadDeltaIds(reader, ids);
        ReadVarIntCounts(reader, gComp, long.MaxValue);
        ReadVarIntCounts(reader, gRaters, long.MaxValue);
        var sumSlotCounts = ReadVarIntCounts(reader, slotCounts, entryCount);
        if (sumSlotCounts != entryCount)
        {
            throw new InvalidDataException($"cohort row count sum {sumSlotCounts} does not match header entryCount {entryCount}");
        }

        reader.BaseStream.ReadExactly(eCohort);
        ReadVarIntCounts(reader, eComp, long.MaxValue);
        ReadVarIntCounts(reader, eRaters, long.MaxValue);

        if (useDict)
        {
            var dictCount = ReadBoundedInt(reader, 0, ushort.MaxValue, "meanDictCount");
            using var dictBuf = NativeBuffer.Alloc((long)dictCount * sizeof(float));
            var dict = dictBuf.AsSpan<float>(dictCount);
            if (dictCount > 0)
            {
                ReadTransposedFloat(reader, dict);
            }

            for (var i = 0; i < dictCount; i++)
            {
                if (!float.IsFinite(dict[i]) || dict[i] <= 0f || dict[i] > 100f)
                {
                    throw new InvalidDataException("downloaded file has cohort means outside the 1-100 score range");
                }
            }

            ReadMeanIndicesTransposed(reader, dict, gMean);
            ReadMeanIndicesTransposed(reader, dict, eMean);
        }
        else
        {
            ReadTransposedFloat(reader, gMean);
            ReadTransposedFloat(reader, eMean);
            ValidateRawMeans(gMean);
            ValidateRawMeans(eMean);
        }

        RequireTrailerAndEof(reader);

        offsets[0] = 0;
        for (var i = 0; i < itemCount; i++)
        {
            offsets[i + 1] = checked(offsets[i] + slotCounts[i]);
        }

        for (var i = 0; i < entryCount; i++)
        {
            if (eCohort[i] >= cohortCount)
            {
                throw new InvalidDataException($"cohort id {eCohort[i]} out of range (cohorts={cohortCount})");
            }

            if (eComp[i] <= 0)
            {
                throw new InvalidDataException("downloaded file has cohort rows with no completions behind them");
            }
        }

        using (var durable = BeginDurableWrite(outDurablePath, durableMagic))
        {
            ReaderCohortIndex.WriteCompact(
                durable.Writer,
                ids,
                gComp,
                gRaters,
                gMean,
                offsets,
                eCohort,
                eComp,
                eRaters,
                eMean,
                cohortReaders,
                completionP99,
                header.GeneratedAt);
            durable.Finish();
        }

        VerifyDurableRead(outDurablePath, durableMagic, ReaderCohortIndex.ReadFrom, "reader cohorts");
        return entryCount;
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static SqliteConnection OpenReadOnly(string path)
    {
        var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False");
        conn.Open();
        return conn;
    }

    private static Dictionary<string, string> ReadMetaMap(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND LOWER(name) = 'meta'";
        if (check.ExecuteScalar() is null)
        {
            return map;
        }

        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM meta";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!r.IsDBNull(0) && !r.IsDBNull(1))
            {
                map[r.GetString(0)] = r.GetValue(1)?.ToString() ?? string.Empty;
            }
        }

        return map;
    }

    private static int ParseFormatVersion(Dictionary<string, string> meta)
    {
        if (!meta.TryGetValue("formatVersion", out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return 1;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed < 1)
        {
            throw new InvalidOperationException($"Invalid meta.formatVersion '{raw}'.");
        }

        return parsed;
    }

    private static DateTime? ParseGeneratedAt(Dictionary<string, string> meta) =>
        meta.TryGetValue("generatedAt", out var raw)
        && DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToUniversalTime()
            : null;

    private static bool IsFoldLimited(string? trainingFold) =>
        !string.IsNullOrWhiteSpace(trainingFold)
        && !trainingFold.Trim().Equals("all", StringComparison.OrdinalIgnoreCase);

    private static void WriteHeader(BinaryWriter writer, WireHeader h)
    {
        writer.Write(WireMagic);
        writer.Write((byte)h.Kind);
        writer.Write((byte)h.WireVersion);
        writer.Write((ushort)0); // flags
        writer.Write(h.FormatVersion);
        writer.Write(h.GeneratedAt?.ToBinary() ?? 0L);
        writer.Write(h.GeneratedAt.HasValue);
        writer.Write(h.TrainingFold);
        writer.Write(h.ReserveSpec);
        writer.Write(h.BundleVersion);
        writer.Write(h.Extra1);
        writer.Write(h.Extra2);
    }

    private static WireHeader ReadAndValidateHeader(
        BinaryReader reader, CompactArtifactKind expectedKind, int maxSupportedFormatVersion, string what)
    {
        if (reader.BaseStream.Length < 32 || reader.ReadUInt64() != WireMagic)
        {
            throw new InvalidDataException($"downloaded {what} is not a valid compact wire file");
        }

        var kind = (CompactArtifactKind)reader.ReadByte();
        if (kind != expectedKind)
        {
            throw new InvalidDataException($"downloaded {what} carries artifact kind {kind}, expected {expectedKind}");
        }

        var wireVersion = reader.ReadByte();
        if (wireVersion < 1 || wireVersion > CurrentWireVersion)
        {
            throw new InvalidOperationException(
                $"downloaded {what} uses wire version {wireVersion}, but this build supports up to {CurrentWireVersion}");
        }

        var flags = reader.ReadUInt16();
        if (flags != 0)
        {
            throw new InvalidOperationException($"downloaded {what} sets unsupported wire flags 0x{flags:X4}");
        }

        var formatVersion = reader.ReadInt32();
        if (formatVersion < 1 || formatVersion > maxSupportedFormatVersion)
        {
            throw new InvalidOperationException(
                $"downloaded {what} requires formatVersion {formatVersion}, but this build supports up to {maxSupportedFormatVersion}");
        }

        var genBin = reader.ReadInt64();
        var hasGen = reader.ReadBoolean();
        var generatedAt = hasGen ? DateTime.FromBinary(genBin) : (DateTime?)null;
        var trainingFold = reader.ReadString();
        var reserveSpec = reader.ReadString();
        var bundleVersion = reader.ReadString();
        var extra1 = reader.ReadString();
        var extra2 = reader.ReadString();

        if (ArtifactChecks.IsManifestReserveLimited(reserveSpec))
        {
            throw new InvalidOperationException(
                $"downloaded {what} declares reserveSpec='{reserveSpec}' (reserve-excluded build) and cannot be installed");
        }

        return new WireHeader(kind, wireVersion, formatVersion, generatedAt, trainingFold, reserveSpec, bundleVersion, extra1, extra2);
    }

    private static int ReadBoundedInt(BinaryReader reader, int min, int max, string name)
    {
        var value = reader.ReadInt32();
        if (value < min || value > max)
        {
            throw new InvalidDataException($"wire field {name}={value} outside [{min}, {max}]");
        }

        return value;
    }

    private static void ValidateCountFloor(long count, long minFloor, long advertised, string unit, string what)
    {
        if (count < minFloor)
        {
            throw new InvalidOperationException($"downloaded {what} holds only {count} {unit}");
        }

        if (advertised > 0 && count < advertised * 0.95)
        {
            throw new InvalidOperationException(
                $"downloaded {what} holds {count} {unit}, well short of the {advertised} advertised");
        }
    }

    private static void RequireTrailerAndEof(BinaryReader reader)
    {
        if (reader.BaseStream.Position + sizeof(ulong) != reader.BaseStream.Length
            || reader.ReadUInt64() != WireTrailer)
        {
            throw new InvalidDataException("compact wire file is truncated or has trailing garbage");
        }
    }

    private static DurableWriter BeginDurableWrite(string outPath, ulong magic)
    {
        var fs = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, StreamBufferSize);
        var writer = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: true);
        writer.Write(magic);
        writer.Write(DurableSnapshotKey);
        return new DurableWriter(fs, writer);
    }

    private sealed class DurableWriter(FileStream stream, BinaryWriter writer) : IDisposable
    {
        public BinaryWriter Writer => writer;

        public void Finish()
        {
            writer.Write(0x2E444E4549584449UL); // SnapshotFile.Trailer ("IDXIEND.")
            writer.Flush();
            stream.Flush();
        }

        public void Dispose()
        {
            writer.Dispose();
            stream.Dispose();
        }
    }

    private static void VerifyDurableRead<T>(
        string durablePath, ulong magic, Func<BinaryReader, T?> readFrom, string what) where T : class
    {
        // Verify via copy-read (no long-lived mapping left on the staging file so File.Move succeeds on Windows).
        using var fs = new FileStream(durablePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamBufferSize, FileOptions.SequentialScan);
        using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
        if (fs.Length < 16 || reader.ReadUInt64() != magic || reader.ReadString() != DurableSnapshotKey)
        {
            throw new InvalidDataException($"decoded durable {what} failed header verification");
        }

        var loaded = readFrom(reader);
        if (loaded is null || reader.ReadUInt64() != 0x2E444E4549584449UL || fs.Position != fs.Length)
        {
            throw new InvalidDataException($"decoded durable {what} failed integrity verification");
        }
    }

    private static void WriteDeltaIds(BinaryWriter writer, ReadOnlySpan<long> ids)
    {
        if (ids.Length == 0)
        {
            return;
        }

        writer.Write(ids[0]);
        for (var i = 1; i < ids.Length; i++)
        {
            var delta = ids[i] - ids[i - 1];
            if (delta <= 0)
            {
                throw new InvalidOperationException("IDs must be strictly ascending.");
            }

            WriteVarUInt64(writer, (ulong)delta);
        }
    }

    private static void ReadDeltaIds(BinaryReader reader, Span<long> ids)
    {
        if (ids.Length == 0)
        {
            return;
        }

        ids[0] = reader.ReadInt64();
        for (var i = 1; i < ids.Length; i++)
        {
            var delta = ReadVarUInt64(reader);
            if (delta == 0 || delta > (ulong)(long.MaxValue - ids[i - 1]))
            {
                throw new InvalidDataException("IDs are not strictly ascending or overflowed Int64.");
            }

            ids[i] = ids[i - 1] + (long)delta;
        }
    }

    private static void WriteVarIntCounts(BinaryWriter writer, ReadOnlySpan<int> counts)
    {
        for (var i = 0; i < counts.Length; i++)
        {
            if (counts[i] < 0)
            {
                throw new InvalidOperationException("Negative count.");
            }

            WriteVarUInt32(writer, (uint)counts[i]);
        }
    }

    private static long ReadVarIntCounts(BinaryReader reader, Span<int> counts, long maxSum)
    {
        long total = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            var v = ReadVarUInt32(reader);
            if (v > int.MaxValue)
            {
                throw new InvalidDataException("Count overflows Int32.");
            }

            counts[i] = (int)v;
            total += v;
            if (total > maxSum)
            {
                throw new InvalidDataException($"Count sum exceeded limit {maxSum}.");
            }
        }

        return total;
    }

    private static void WriteVarUInt32(BinaryWriter writer, uint value)
    {
        while (value >= 0x80)
        {
            writer.Write((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        writer.Write((byte)value);
    }

    private static uint ReadVarUInt32(BinaryReader reader)
    {
        uint result = 0;
        var shift = 0;
        while (true)
        {
            var b = reader.ReadByte();
            if (shift == 28 && (b & 0xF0) != 0)
            {
                throw new InvalidDataException("VarUInt32 overflow.");
            }

            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static void WriteVarUInt64(BinaryWriter writer, ulong value)
    {
        while (value >= 0x80)
        {
            writer.Write((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        writer.Write((byte)value);
    }

    private static ulong ReadVarUInt64(BinaryReader reader)
    {
        ulong result = 0;
        var shift = 0;
        while (true)
        {
            var b = reader.ReadByte();
            if (shift == 63 && b > 1)
            {
                throw new InvalidDataException("VarUInt64 overflow.");
            }

            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
        }
    }

    private static void WriteTransposedU16(BinaryWriter writer, ReadOnlySpan<ushort> values) =>
        WriteTransposedBytes(writer, MemoryMarshal.AsBytes(values), stride: 2);

    private static void ReadTransposedU16(BinaryReader reader, Span<ushort> values) =>
        ReadTransposedBytes(reader, MemoryMarshal.AsBytes(values), stride: 2);

    private static void WriteTransposedHalf(BinaryWriter writer, ReadOnlySpan<Half> values) =>
        WriteTransposedBytes(writer, MemoryMarshal.AsBytes(values), stride: 2);

    private static void ReadTransposedHalf(BinaryReader reader, Span<Half> values) =>
        ReadTransposedBytes(reader, MemoryMarshal.AsBytes(values), stride: 2);

    private static void WriteTransposedU32(BinaryWriter writer, ReadOnlySpan<uint> values) =>
        WriteTransposedBytes(writer, MemoryMarshal.AsBytes(values), stride: 4);

    private static void ReadTransposedU32(BinaryReader reader, Span<uint> values) =>
        ReadTransposedBytes(reader, MemoryMarshal.AsBytes(values), stride: 4);

    private static void WriteTransposedFloat(BinaryWriter writer, ReadOnlySpan<float> values) =>
        WriteTransposedBytes(writer, MemoryMarshal.AsBytes(values), stride: 4);

    private static void ReadTransposedFloat(BinaryReader reader, Span<float> values) =>
        ReadTransposedBytes(reader, MemoryMarshal.AsBytes(values), stride: 4);

    private static void WriteTransposedBytes(BinaryWriter writer, ReadOnlySpan<byte> bytes, int stride)
    {
        var count = bytes.Length / stride;
        if (count == 0)
        {
            return;
        }

        writer.Flush();
        var stream = writer.BaseStream;
        Span<byte> chunk = stackalloc byte[8192];
        for (var lane = 0; lane < stride; lane++)
        {
            var i = 0;
            while (i < count)
            {
                var take = Math.Min(chunk.Length, count - i);
                for (var j = 0; j < take; j++)
                {
                    chunk[j] = bytes[((i + j) * stride) + lane];
                }

                stream.Write(chunk[..take]);
                i += take;
            }
        }
    }

    private static void ReadTransposedBytes(BinaryReader reader, Span<byte> bytes, int stride)
    {
        var count = bytes.Length / stride;
        if (count == 0)
        {
            return;
        }

        var stream = reader.BaseStream;
        Span<byte> chunk = stackalloc byte[8192];
        for (var lane = 0; lane < stride; lane++)
        {
            var i = 0;
            while (i < count)
            {
                var take = Math.Min(chunk.Length, count - i);
                var slice = chunk[..take];
                stream.ReadExactly(slice);
                for (var j = 0; j < take; j++)
                {
                    bytes[((i + j) * stride) + lane] = slice[j];
                }

                i += take;
            }
        }
    }

    private static bool TryBuildMeanDict(
        ReadOnlySpan<float> values, Dictionary<int, ushort> lookup, List<float> dict)
    {
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            if (!(v > 0f))
            {
                continue;
            }

            var bits = BitConverter.SingleToInt32Bits(v);
            if (!lookup.ContainsKey(bits))
            {
                if (dict.Count >= ushort.MaxValue)
                {
                    return false;
                }

                dict.Add(v);
                lookup[bits] = (ushort)dict.Count;
            }
        }

        return true;
    }

    private static void WriteMeanIndicesTransposed(
        BinaryWriter writer, ReadOnlySpan<float> values, Dictionary<int, ushort> lookup)
    {
        using var idxBuf = NativeBuffer.Alloc((long)values.Length * sizeof(ushort));
        var idx = idxBuf.AsSpan<ushort>(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var v = values[i];
            idx[i] = v > 0f ? lookup[BitConverter.SingleToInt32Bits(v)] : (ushort)0;
        }

        WriteTransposedU16(writer, idx);
    }

    private static void ReadMeanIndicesTransposed(BinaryReader reader, ReadOnlySpan<float> dict, Span<float> dest)
    {
        using var idxBuf = NativeBuffer.Alloc((long)dest.Length * sizeof(ushort));
        var idx = idxBuf.AsSpan<ushort>(dest.Length);
        ReadTransposedU16(reader, idx);
        for (var i = 0; i < dest.Length; i++)
        {
            var k = idx[i];
            if (k > dict.Length)
            {
                throw new InvalidDataException($"mean dictionary index {k} out of range (size={dict.Length})");
            }

            dest[i] = k > 0 ? dict[k - 1] : 0f;
        }
    }

    private static void ValidateRawMeans(ReadOnlySpan<float> means)
    {
        for (var i = 0; i < means.Length; i++)
        {
            var m = means[i];
            if (!float.IsFinite(m) || (m != 0f && (m <= 0f || m > 100f)))
            {
                throw new InvalidDataException("downloaded file has cohort means outside the 1-100 score range");
            }
        }
    }

    private static int Percentile90(Span<int> values)
    {
        if (values.Length == 0)
        {
            return 0;
        }

        values.Sort();
        return values[Math.Min(values.Length - 1, (int)(values.Length * 0.9))];
    }
}
