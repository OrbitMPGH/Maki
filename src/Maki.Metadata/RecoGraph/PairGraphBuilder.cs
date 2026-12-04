using Maki.Metadata.Catalogue;

namespace Maki.Metadata.RecoGraph;

/// <summary>
/// Folds a list of unordered pairs into a <see cref="PairGraphIndex"/>. Shared by both graph
/// caches: the artifacts differ in what their weight means and in how it is read off the file, but
/// the adjacency they build is identical, and two copies of this would be two copies to keep in
/// step.
/// </summary>
internal static class PairGraphBuilder
{
    /// <summary>
    /// Materializes both directions of every pair into CSR form, in two passes over
    /// <paramref name="pairs"/>: one for the ids and their degrees, one to fill the slices. The
    /// source is enumerated twice so a caller can stream a table straight into the final arrays;
    /// collecting the co-read graph's two million pairs first cost a 48 MB list, doubled while it grew.
    /// </summary>
    public static PairGraphIndex Build(Func<IEnumerable<(long A, long B, float Weight)>> pairs, DateTime? generatedAt)
    {
        var degrees = new Dictionary<long, int>();
        var edges = 0;
        foreach (var (a, b, _) in pairs())
        {
            degrees[a] = degrees.GetValueOrDefault(a) + 1;
            degrees[b] = degrees.GetValueOrDefault(b) + 1;
            edges += 2;
        }

        var ids = degrees.Keys.ToArray();
        Array.Sort(ids);

        var offsets = new int[ids.Length + 1];
        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            offsets[i + 1] = offsets[i] + degrees[id];
            // Reuse the degree map as the node-id lookup instead of allocating a second dictionary.
            degrees[id] = i;
        }

        var narrow = ids.Length <= ushort.MaxValue + 1 ? new ushort[edges] : null;
        var wide = narrow is null ? new int[edges] : null;
        var weights = new Half[edges];
        var cursor = new int[ids.Length];

        foreach (var (a, b, weight) in pairs())
        {
            var na = degrees[a];
            var nb = degrees[b];
            var stored = (Half)Math.Min(weight, (float)Half.MaxValue);

            var slotA = offsets[na] + cursor[na]++;
            var slotB = offsets[nb] + cursor[nb]++;
            if (narrow is not null)
            {
                narrow[slotA] = (ushort)nb;
                narrow[slotB] = (ushort)na;
            }
            else
            {
                wide![slotA] = nb;
                wide[slotB] = na;
            }

            weights[slotA] = stored;
            weights[slotB] = stored;
        }

        return new PairGraphIndex(ids, offsets, narrow, wide, weights, generatedAt);
    }

    /// <summary>
    /// Builds both directions of every pair in native memory and writes exact
    /// <see cref="PairGraphIndex.WriteTo"/> layout straight into <paramref name="writer"/>,
    /// avoiding Large Object Heap allocations during cold snapshot builds. Returns false when
    /// <paramref name="pairs"/> yields no edges.
    /// </summary>
    public static bool WriteSnapshotStreamed(
        BinaryWriter writer, Func<IEnumerable<(long A, long B, float Weight)>> pairs, DateTime? generatedAt)
    {
        var nodeMap = new ShardedLongMap<int>();
        var edges = 0;
        foreach (var (a, b, _) in pairs())
        {
            ref var degA = ref nodeMap.GetValueRefOrAddDefault(a, out _);
            degA++;
            ref var degB = ref nodeMap.GetValueRefOrAddDefault(b, out _);
            degB++;
            edges = checked(edges + 2);
        }

        var nodeCount = nodeMap.Count;
        if (nodeCount == 0 || edges == 0)
        {
            return false;
        }

        using var idsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(long));
        var ids = idsBuf.AsSpan<long>(nodeCount);
        nodeMap.CopyKeysTo(ids);
        ids.Sort();

        using var offsetsBuf = NativeBuffer.Alloc((long)(nodeCount + 1) * sizeof(int));
        var offsets = offsetsBuf.AsSpan<int>(nodeCount + 1);
        offsets[0] = 0;
        for (var i = 0; i < nodeCount; i++)
        {
            var id = ids[i];
            ref var slot = ref nodeMap.GetValueRefOrAddDefault(id, out _);
            offsets[i + 1] = checked(offsets[i] + slot);
            slot = i;
        }

        var isNarrow = nodeCount <= ushort.MaxValue + 1;
        using var narrowBuf = isNarrow ? NativeBuffer.Alloc((long)edges * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)edges * sizeof(int));
        using var weightsBuf = NativeBuffer.Alloc((long)edges * sizeof(ushort));
        using var cursorBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));

        var narrow = isNarrow ? narrowBuf.AsSpan<ushort>(edges) : default;
        var wide = isNarrow ? default : wideBuf.AsSpan<int>(edges);
        var weights = weightsBuf.AsSpan<Half>(edges);
        var cursor = cursorBuf.AsSpan<int>(nodeCount);
        cursor.Clear();

        foreach (var (a, b, weight) in pairs())
        {
            if (!nodeMap.TryGetValue(a, out var na) || !nodeMap.TryGetValue(b, out var nb))
            {
                throw new InvalidDataException("Pair graph source changed between passes");
            }

            var stored = (Half)Math.Min(weight, (float)Half.MaxValue);
            var posA = cursor[na]++;
            var posB = cursor[nb]++;
            var slotA = offsets[na] + posA;
            var slotB = offsets[nb] + posB;
            if (slotA >= offsets[na + 1] || slotB >= offsets[nb + 1])
            {
                throw new InvalidDataException("Pair graph source changed between passes");
            }

            if (isNarrow)
            {
                narrow[slotA] = (ushort)nb;
                narrow[slotB] = (ushort)na;
            }
            else
            {
                wide[slotA] = nb;
                wide[slotB] = na;
            }

            weights[slotA] = stored;
            weights[slotB] = stored;
        }

        for (var i = 0; i < nodeCount; i++)
        {
            if (cursor[i] != offsets[i + 1] - offsets[i])
            {
                throw new InvalidDataException("Pair graph source changed between passes");
            }
        }

        nodeMap.Clear();
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)ids);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets);
        writer.Write(isNarrow);
        if (isNarrow)
        {
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<ushort>)narrow);
        }
        else
        {
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)wide);
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<Half>)weights);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
        return true;
    }

    /// <summary>
    /// Single-SQLite-pass overload for <see cref="RecoGraphCache"/>: folds native parallel pair
    /// buffers (already read once from SQLite to compute the vote scale ratio) straight into a
    /// snapshot without re-scanning the database.
    /// </summary>
    public static bool WriteSnapshotStreamedFromNative(
        BinaryWriter writer,
        ReadOnlySpan<long> aCol,
        ReadOnlySpan<long> bCol,
        ReadOnlySpan<int> aniCol,
        ReadOnlySpan<int> malCol,
        double ratio,
        DateTime? generatedAt)
    {
        var pairCount = aCol.Length;
        if (pairCount == 0)
        {
            return false;
        }

        var nodeMap = new ShardedLongMap<int>();
        for (var i = 0; i < pairCount; i++)
        {
            ref var degA = ref nodeMap.GetValueRefOrAddDefault(aCol[i], out _);
            degA++;
            ref var degB = ref nodeMap.GetValueRefOrAddDefault(bCol[i], out _);
            degB++;
        }

        var nodeCount = nodeMap.Count;
        var edges = checked(pairCount * 2);

        using var idsBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(long));
        var ids = idsBuf.AsSpan<long>(nodeCount);
        nodeMap.CopyKeysTo(ids);
        ids.Sort();

        using var offsetsBuf = NativeBuffer.Alloc((long)(nodeCount + 1) * sizeof(int));
        var offsets = offsetsBuf.AsSpan<int>(nodeCount + 1);
        offsets[0] = 0;
        for (var i = 0; i < nodeCount; i++)
        {
            var id = ids[i];
            ref var slot = ref nodeMap.GetValueRefOrAddDefault(id, out _);
            offsets[i + 1] = checked(offsets[i] + slot);
            slot = i;
        }

        var isNarrow = nodeCount <= ushort.MaxValue + 1;
        using var narrowBuf = isNarrow ? NativeBuffer.Alloc((long)edges * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)edges * sizeof(int));
        using var weightsBuf = NativeBuffer.Alloc((long)edges * sizeof(ushort));
        using var cursorBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));

        var narrow = isNarrow ? narrowBuf.AsSpan<ushort>(edges) : default;
        var wide = isNarrow ? default : wideBuf.AsSpan<int>(edges);
        var weights = weightsBuf.AsSpan<Half>(edges);
        var cursor = cursorBuf.AsSpan<int>(nodeCount);
        cursor.Clear();

        for (var i = 0; i < pairCount; i++)
        {
            nodeMap.TryGetValue(aCol[i], out var na);
            nodeMap.TryGetValue(bCol[i], out var nb);
            var weight = aniCol[i] + (float)Math.Round(malCol[i] * ratio);
            var stored = (Half)Math.Min(weight, (float)Half.MaxValue);

            var slotA = offsets[na] + cursor[na]++;
            var slotB = offsets[nb] + cursor[nb]++;
            if (isNarrow)
            {
                narrow[slotA] = (ushort)nb;
                narrow[slotB] = (ushort)na;
            }
            else
            {
                wide[slotA] = nb;
                wide[slotB] = na;
            }

            weights[slotA] = stored;
            weights[slotB] = stored;
        }

        nodeMap.Clear();
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)ids);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets);
        writer.Write(isNarrow);
        if (isNarrow)
        {
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<ushort>)narrow);
        }
        else
        {
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)wide);
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<Half>)weights);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
        return true;
    }

    /// <summary>
    /// Folds already-indexed provisional dense node ids (<c>0..ids.Length-1</c>) and Half weights
    /// into sorted CSR arrays and writes <see cref="PairGraphIndex.WriteTo"/> layout straight into
    /// <paramref name="writer"/> with zero pass-2 hash lookups and zero LOH allocations.
    /// <paramref name="ids"/> is sorted in place.
    /// </summary>
    public static bool WriteSnapshotStreamedFromDense(
        BinaryWriter writer,
        Span<long> ids,
        ReadOnlySpan<int> degrees,
        ReadOnlySpan<int> provA,
        ReadOnlySpan<int> provB,
        ReadOnlySpan<Half> edgeWeights,
        DateTime? generatedAt)
    {
        var nodeCount = ids.Length;
        var pairCount = provA.Length;
        if (nodeCount == 0 || pairCount == 0)
        {
            return false;
        }

        var edges = checked(pairCount * 2);

        using var byProvBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var offsetsBuf = NativeBuffer.Alloc((long)(nodeCount + 1) * sizeof(int));
        var byProv = byProvBuf.AsSpan<int>(nodeCount);
        for (var i = 0; i < nodeCount; i++)
        {
            byProv[i] = i;
        }

        ids.Sort(byProv);

        var rank = rankBuf.AsSpan<int>(nodeCount);
        var offsets = offsetsBuf.AsSpan<int>(nodeCount + 1);
        offsets[0] = 0;
        for (var i = 0; i < nodeCount; i++)
        {
            var p = byProv[i];
            rank[p] = i;
            offsets[i + 1] = checked(offsets[i] + degrees[p]);
        }

        var isNarrow = nodeCount <= ushort.MaxValue + 1;
        using var narrowBuf = isNarrow ? NativeBuffer.Alloc((long)edges * sizeof(ushort)) : NativeBuffer.Alloc(0);
        using var wideBuf = isNarrow ? NativeBuffer.Alloc(0) : NativeBuffer.Alloc((long)edges * sizeof(int));
        using var weightsBuf = NativeBuffer.Alloc((long)edges * sizeof(ushort));
        using var cursorBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));

        var narrow = isNarrow ? narrowBuf.AsSpan<ushort>(edges) : default;
        var wide = isNarrow ? default : wideBuf.AsSpan<int>(edges);
        var weights = weightsBuf.AsSpan<Half>(edges);
        var cursor = cursorBuf.AsSpan<int>(nodeCount);
        cursor.Clear();

        if (isNarrow)
        {
            for (var i = 0; i < pairCount; i++)
            {
                var na = rank[provA[i]];
                var nb = rank[provB[i]];
                var w = edgeWeights[i];
                var slotA = offsets[na] + cursor[na]++;
                var slotB = offsets[nb] + cursor[nb]++;
                narrow[slotA] = (ushort)nb;
                narrow[slotB] = (ushort)na;
                weights[slotA] = w;
                weights[slotB] = w;
            }
        }
        else
        {
            for (var i = 0; i < pairCount; i++)
            {
                var na = rank[provA[i]];
                var nb = rank[provB[i]];
                var w = edgeWeights[i];
                var slotA = offsets[na] + cursor[na]++;
                var slotB = offsets[nb] + cursor[nb]++;
                wide[slotA] = nb;
                wide[slotB] = na;
                weights[slotA] = w;
                weights[slotB] = w;
            }
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)ids);
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets);
        writer.Write(isNarrow);
        if (isNarrow)
        {
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<ushort>)narrow);
        }
        else
        {
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)wide);
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<Half>)weights);
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
        return true;
    }
}
