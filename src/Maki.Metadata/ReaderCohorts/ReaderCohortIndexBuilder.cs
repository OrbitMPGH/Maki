using System.Runtime.CompilerServices;
using Maki.Metadata.Catalogue;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata.ReaderCohorts;

/// <summary>
/// The single copy of the fold from loose rows into <see cref="ReaderCohortIndex"/>'s CSR. Kept
/// apart from the cache for the same reason <c>PairGraphBuilder</c> is: the tests build an index
/// without going near a file, and two copies of a layout are two chances for them to disagree.
/// </summary>
public static class ReaderCohortIndexBuilder
{
    /// <param name="globalRows">One per series, over every reader.</param>
    /// <param name="cohortRows">
    /// Zero or more per series. A row naming a cohort outside <paramref name="cohortReaders"/> is
    /// dropped rather than trusted, since it would index past the end of the weight array on the
    /// serving side.
    /// </param>
    public static ReaderCohortIndex Build(
        IReadOnlyList<(long Id, int Completions, int Raters, float? Mean)> globalRows,
        IReadOnlyList<(long Id, int Cohort, int Completions, int Raters, float? Mean)> cohortRows,
        int[] cohortReaders,
        int completionP99,
        DateTime? generatedAt)
    {
        // The cohort id is packed into a byte, one per row, because there are two dozen of them and
        // 191,000 rows. A build that wanted more than 255 groups would need that column widened,
        // and silently truncating one into another cohort's aggregate is not an acceptable failure.
        if (cohortReaders.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cohortReaders),
                $"{cohortReaders.Length} cohorts exceeds the {byte.MaxValue} the row layout packs into a byte");
        }

        // The id space is the union: the taste page reads global rows for series no cohort cleared
        // its floor on, and the rail reads cohort rows for series the global floor happened to
        // admit. Neither table is a subset of the other. Slots follow id order, so the index finds
        // one by binary search; nothing reading it depends on the order slots are visited in.
        var union = new HashSet<long>(globalRows.Count + 64);
        foreach (var row in globalRows)
        {
            union.Add(row.Id);
        }

        foreach (var row in cohortRows)
        {
            if (row.Cohort >= 0 && row.Cohort < cohortReaders.Length)
            {
                union.Add(row.Id);
            }
        }

        var ids = union.ToArray();
        Array.Sort(ids);
        var count = ids.Length;

        var globalCompletions = new int[count];
        var globalRaters = new int[count];
        var globalMean = new float[count];
        foreach (var (id, completions, raters, mean) in globalRows)
        {
            var slot = Array.BinarySearch(ids, id);
            globalCompletions[slot] = completions;
            globalRaters[slot] = raters;
            globalMean[slot] = mean is { } m && m > 0 ? m : 0;
        }

        // Two counting passes, the same shape as PairGraphBuilder: degrees into offsets, prefix
        // sum, then fill through a per-slot cursor.
        var offsets = new int[count + 1];
        foreach (var row in cohortRows)
        {
            if (row.Cohort >= 0 && row.Cohort < cohortReaders.Length)
            {
                offsets[Array.BinarySearch(ids, row.Id) + 1]++;
            }
        }

        for (var slot = 0; slot < count; slot++)
        {
            offsets[slot + 1] += offsets[slot];
        }

        var total = offsets[count];
        var entryCohort = new byte[total];
        var entryCompletions = new int[total];
        var entryRaters = new int[total];
        var entryMean = new float[total];

        var cursor = new int[count];
        foreach (var (id, cohort, completions, raters, mean) in cohortRows)
        {
            if (cohort < 0 || cohort >= cohortReaders.Length)
            {
                continue;
            }

            var slot = Array.BinarySearch(ids, id);
            var at = offsets[slot] + cursor[slot]++;
            entryCohort[at] = (byte)cohort;
            entryCompletions[at] = completions;
            entryRaters[at] = raters;
            entryMean[at] = mean is { } m && m > 0 ? m : 0;
        }

        return new ReaderCohortIndex(
            ids, globalCompletions, globalRaters, globalMean,
            offsets, entryCohort, entryCompletions, entryRaters, entryMean,
            cohortReaders, completionP99, generatedAt);
    }

    /// <summary>
    /// Reads each source once into native column buffers and streams exact
    /// <see cref="ReaderCohortIndex.WriteTo"/> layout straight into <paramref name="writer"/>,
    /// avoiding Large Object Heap allocations and repeated SQLite scans. Returns false when
    /// <paramref name="globalRows"/> yields no rows.
    /// </summary>
    internal static bool WriteSnapshotStreamed(
        BinaryWriter writer,
        IEnumerable<(long Id, int Completions, int Raters, float? Mean)> globalRows,
        IEnumerable<(long Id, int Cohort, int Completions, int Raters, float? Mean)> cohortRows,
        int[] cohortReaders,
        int completionP99,
        DateTime? generatedAt)
    {
        if (cohortReaders.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cohortReaders),
                $"{cohortReaders.Length} cohorts exceeds the {byte.MaxValue} the row layout packs into a byte");
        }

        var union = new ShardedLongMap<byte>();
        using var gIds = new NativeList<long>(16_384);
        using var gCompletions = new NativeList<int>(16_384);
        using var gRaters = new NativeList<int>(16_384);
        using var gMean = new NativeList<float>(16_384);

        foreach (var (id, completions, raters, mean) in globalRows)
        {
            union.TryAdd(id, 0);
            gIds.Add(id);
            gCompletions.Add(completions);
            gRaters.Add(raters);
            gMean.Add(mean is { } m && m > 0 ? m : 0);
        }

        if (gIds.Count == 0)
        {
            return false;
        }

        using var cIds = new NativeList<long>(32_768);
        using var cCohort = new NativeList<byte>(32_768);
        using var cCompletions = new NativeList<int>(32_768);
        using var cRaters = new NativeList<int>(32_768);
        using var cMean = new NativeList<float>(32_768);

        foreach (var (id, cohort, completions, raters, mean) in cohortRows)
        {
            if (cohort < 0 || cohort >= cohortReaders.Length)
            {
                continue;
            }

            union.TryAdd(id, 0);
            cIds.Add(id);
            cCohort.Add((byte)cohort);
            cCompletions.Add(completions);
            cRaters.Add(raters);
            cMean.Add(mean is { } m && m > 0 ? m : 0);
        }

        var count = union.Count;
        using var idsBuf = NativeBuffer.Alloc((long)count * sizeof(long));
        var ids = idsBuf.AsSpan<long>(count);
        union.CopyKeysTo(ids);
        union.Clear();
        ids.Sort();

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)ids);

        // Project and stream global columns, then free both raw and projected global buffers immediately.
        using (var globalCompletionsBuf = NativeBuffer.Alloc((long)count * sizeof(int)))
        using (var globalRatersBuf = NativeBuffer.Alloc((long)count * sizeof(int)))
        using (var globalMeanBuf = NativeBuffer.Alloc((long)count * sizeof(float)))
        {
            var globalCompletions = globalCompletionsBuf.AsSpan<int>(count);
            var globalRaters = globalRatersBuf.AsSpan<int>(count);
            var globalMean = globalMeanBuf.AsSpan<float>(count);
            globalCompletions.Clear();
            globalRaters.Clear();
            globalMean.Clear();

            var rawGIds = gIds.AsSpan();
            var rawGComp = gCompletions.AsSpan();
            var rawGRaters = gRaters.AsSpan();
            var rawGMean = gMean.AsSpan();
            for (var i = 0; i < rawGIds.Length; i++)
            {
                var slot = ids.BinarySearch(rawGIds[i]);
                globalCompletions[slot] = rawGComp[i];
                globalRaters[slot] = rawGRaters[i];
                globalMean[slot] = rawGMean[i];
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)globalCompletions);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)globalRaters);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)globalMean);
        }

        gIds.Dispose();
        gCompletions.Dispose();
        gRaters.Dispose();
        gMean.Dispose();

        var total = cIds.Count;
        var rawCIds = cIds.AsSpan();
        using var cSlotsBuf = NativeBuffer.Alloc((long)total * sizeof(int));
        var cSlots = cSlotsBuf.AsSpan<int>(total);

        using var offsetsBuf = NativeBuffer.Alloc((long)(count + 1) * sizeof(int));
        var offsets = offsetsBuf.AsSpan<int>(count + 1);
        offsets.Clear();
        for (var i = 0; i < total; i++)
        {
            var slot = ids.BinarySearch(rawCIds[i]);
            cSlots[i] = slot;
            offsets[slot + 1]++;
        }

        cIds.Dispose();
        idsBuf.Dispose();

        for (var slot = 0; slot < count; slot++)
        {
            offsets[slot + 1] = checked(offsets[slot + 1] + offsets[slot]);
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets);

        using var entryCohortBuf = NativeBuffer.Alloc(total);
        using var entryCompletionsBuf = NativeBuffer.Alloc((long)total * sizeof(int));
        using var entryRatersBuf = NativeBuffer.Alloc((long)total * sizeof(int));
        using var entryMeanBuf = NativeBuffer.Alloc((long)total * sizeof(float));
        using var cursorBuf = NativeBuffer.Alloc((long)count * sizeof(int));

        var entryCohort = entryCohortBuf.AsSpan<byte>(total);
        var entryCompletions = entryCompletionsBuf.AsSpan<int>(total);
        var entryRaters = entryRatersBuf.AsSpan<int>(total);
        var entryMean = entryMeanBuf.AsSpan<float>(total);
        var cursor = cursorBuf.AsSpan<int>(count);
        cursor.Clear();

        var rawCCohort = cCohort.AsSpan();
        var rawCComp = cCompletions.AsSpan();
        var rawCRaters = cRaters.AsSpan();
        var rawCMean = cMean.AsSpan();
        for (var i = 0; i < total; i++)
        {
            var slot = cSlots[i];
            var at = offsets[slot] + cursor[slot]++;
            entryCohort[at] = rawCCohort[i];
            entryCompletions[at] = rawCComp[i];
            entryRaters[at] = rawCRaters[i];
            entryMean[at] = rawCMean[i];
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<byte>)entryCohort);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)entryCompletions);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)entryRaters);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)entryMean);
        SnapshotFile.WriteArray<int>(writer, cohortReaders);
        writer.Write(completionP99);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
        return true;
    }

    /// <summary>
    /// Reads <c>item_global</c> and <c>cohort_item</c> directly via <c>SQLitePCL.raw</c> into
    /// native buffers with dense id remapping (zero binary searches, zero LOH allocations) and
    /// writes the exact <see cref="ReaderCohortIndex.WriteTo"/> layout into <paramref name="writer"/>.
    /// </summary>
    internal static bool WriteSnapshotStreamedFromSqlite(
        BinaryWriter writer,
        SqliteConnection conn,
        int[] cohortReaders,
        int completionP99,
        DateTime? generatedAt,
        CancellationToken ct)
    {
        if (cohortReaders.Length > byte.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cohortReaders),
                $"{cohortReaders.Length} cohorts exceeds the {byte.MaxValue} the row layout packs into a byte");
        }

        var handle = conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");
        raw.sqlite3_busy_timeout(handle, 120_000);

        using var idMap = new NativeLongIntMap(16_384);
        using var denseIds = new NativeList<long>(16_384);
        using var gCompletions = new NativeList<int>(16_384);
        using var gRaters = new NativeList<int>(16_384);
        using var gMean = new NativeList<float>(16_384);

        var prepRc = raw.sqlite3_prepare_v2(handle, "SELECT id, completions, raters, mean FROM item_global", out var gStmt);
        if (prepRc != raw.SQLITE_OK)
        {
            throw new SqliteException(raw.sqlite3_errmsg(handle).utf8_to_string(), prepRc);
        }

        var hasGlobal = false;
        try
        {
            int stepRc;
            while ((stepRc = raw.sqlite3_step(gStmt)) == raw.SQLITE_ROW)
            {
                ct.ThrowIfCancellationRequested();
                hasGlobal = true;
                var id = raw.sqlite3_column_int64(gStmt, 0);
                var completions = raw.sqlite3_column_int(gStmt, 1);
                var raters = raw.sqlite3_column_int(gStmt, 2);
                var mean = raw.sqlite3_column_type(gStmt, 3) == raw.SQLITE_NULL
                    ? 0f
                    : (float)raw.sqlite3_column_double(gStmt, 3);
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
                    // Last row wins if a duplicate global id appears, matching Build().
                    gCompletions.RefAt(dense) = completions;
                    gRaters.RefAt(dense) = raters;
                    gMean.RefAt(dense) = mean;
                }
            }

            if (stepRc != raw.SQLITE_DONE)
            {
                throw new SqliteException(raw.sqlite3_errmsg(handle).utf8_to_string(), stepRc);
            }
        }
        finally
        {
            gStmt.Dispose();
        }

        if (!hasGlobal)
        {
            return false;
        }

        var globalCount = denseIds.Count;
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

        prepRc = raw.sqlite3_prepare_v2(handle, "SELECT id, cohort, completions, raters, mean FROM cohort_item", out var cStmt);
        if (prepRc != raw.SQLITE_OK)
        {
            throw new SqliteException(raw.sqlite3_errmsg(handle).utf8_to_string(), prepRc);
        }

        try
        {
            int stepRc;
            while ((stepRc = raw.sqlite3_step(cStmt)) == raw.SQLITE_ROW)
            {
                ct.ThrowIfCancellationRequested();
                var cohort = raw.sqlite3_column_int(cStmt, 1);
                if (cohort < 0 || cohort >= cohortReaders.Length)
                {
                    continue;
                }

                var id = raw.sqlite3_column_int64(cStmt, 0);
                var dense = idMap.GetOrAddDense(id, out var added);
                if (added)
                {
                    denseIds.Add(id);
                    degrees.Add(0);
                }

                degrees.RefAt(dense)++;
                cDense.Add(dense);
                cCohort.Add((byte)cohort);
                cCompletions.Add(raw.sqlite3_column_int(cStmt, 2));
                cRaters.Add(raw.sqlite3_column_int(cStmt, 3));
                var mean = raw.sqlite3_column_type(cStmt, 4) == raw.SQLITE_NULL
                    ? 0f
                    : (float)raw.sqlite3_column_double(cStmt, 4);
                cMean.Add(mean > 0f ? mean : 0f);
            }

            if (stepRc != raw.SQLITE_DONE)
            {
                throw new SqliteException(raw.sqlite3_errmsg(handle).utf8_to_string(), stepRc);
            }
        }
        finally
        {
            cStmt.Dispose();
        }

        idMap.Dispose();

        var count = denseIds.Count;
        using var orderBuf = NativeBuffer.Alloc((long)count * sizeof(int));
        var order = orderBuf.AsSpan<int>(count);
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
        }

        unsafe
        {
            order.Sort(new DenseIdOrder(denseIds.Pointer));
        }

        // Write sorted ids, then global columns in sorted id order without any binary searches.
        using (var sortedIdsBuf = NativeBuffer.Alloc((long)count * sizeof(long)))
        {
            var sortedIds = sortedIdsBuf.AsSpan<long>(count);
            var rawIds = denseIds.AsSpan();
            for (var slot = 0; slot < count; slot++)
            {
                sortedIds[slot] = rawIds[order[slot]];
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)sortedIds);
        }

        denseIds.Dispose();

        using (var globalCompletionsBuf = NativeBuffer.Alloc((long)count * sizeof(int)))
        using (var globalRatersBuf = NativeBuffer.Alloc((long)count * sizeof(int)))
        using (var globalMeanBuf = NativeBuffer.Alloc((long)count * sizeof(float)))
        {
            var globalCompletions = globalCompletionsBuf.AsSpan<int>(count);
            var globalRaters = globalRatersBuf.AsSpan<int>(count);
            var globalMean = globalMeanBuf.AsSpan<float>(count);
            var rawGComp = gCompletions.AsSpan();
            var rawGRaters = gRaters.AsSpan();
            var rawGMean = gMean.AsSpan();
            for (var slot = 0; slot < count; slot++)
            {
                var dense = order[slot];
                if (dense < globalCount)
                {
                    globalCompletions[slot] = rawGComp[dense];
                    globalRaters[slot] = rawGRaters[dense];
                    globalMean[slot] = rawGMean[dense];
                }
                else
                {
                    globalCompletions[slot] = 0;
                    globalRaters[slot] = 0;
                    globalMean[slot] = 0f;
                }
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)globalCompletions);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)globalRaters);
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)globalMean);
        }

        gCompletions.Dispose();
        gRaters.Dispose();
        gMean.Dispose();

        using var rankBuf = NativeBuffer.Alloc((long)count * sizeof(int));
        var rank = rankBuf.AsSpan<int>(count);
        using var offsetsBuf = NativeBuffer.Alloc((long)(count + 1) * sizeof(int));
        var offsets = offsetsBuf.AsSpan<int>(count + 1);
        offsets[0] = 0;
        var rawDegrees = degrees.AsSpan();
        var running = 0;
        for (var slot = 0; slot < count; slot++)
        {
            var dense = order[slot];
            rank[dense] = slot;
            running = checked(running + rawDegrees[dense]);
            offsets[slot + 1] = running;
        }

        degrees.Dispose();
        orderBuf.Dispose();

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets);

        var total = cDense.Count;
        using var entryCohortBuf = NativeBuffer.Alloc(total);
        using var entryCompletionsBuf = NativeBuffer.Alloc((long)total * sizeof(int));
        using var entryRatersBuf = NativeBuffer.Alloc((long)total * sizeof(int));
        using var entryMeanBuf = NativeBuffer.Alloc((long)total * sizeof(float));
        using var cursorBuf = NativeBuffer.Alloc((long)count * sizeof(int));

        var entryCohort = entryCohortBuf.AsSpan<byte>(total);
        var entryCompletions = entryCompletionsBuf.AsSpan<int>(total);
        var entryRaters = entryRatersBuf.AsSpan<int>(total);
        var entryMean = entryMeanBuf.AsSpan<float>(total);
        var cursor = cursorBuf.AsSpan<int>(count);
        cursor.Clear();

        var rawCDense = cDense.AsSpan();
        var rawCCohort = cCohort.AsSpan();
        var rawCComp = cCompletions.AsSpan();
        var rawCRaters = cRaters.AsSpan();
        var rawCMean = cMean.AsSpan();
        for (var i = 0; i < total; i++)
        {
            var slot = rank[rawCDense[i]];
            var at = offsets[slot] + cursor[slot]++;
            entryCohort[at] = rawCCohort[i];
            entryCompletions[at] = rawCComp[i];
            entryRaters[at] = rawCRaters[i];
            entryMean[at] = rawCMean[i];
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<byte>)entryCohort);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)entryCompletions);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)entryRaters);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)entryMean);
        SnapshotFile.WriteArray<int>(writer, cohortReaders);
        writer.Write(completionP99);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
        return true;
    }

    private readonly unsafe struct DenseIdOrder(long* ids) : IComparer<int>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Compare(int a, int b) => ids[a].CompareTo(ids[b]);
    }
}
