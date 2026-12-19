using Maki.Metadata.Catalogue;

namespace Maki.Metadata.RecoGraph;

internal static class PairGraphBuilder
{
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
        if (nodeCount == 0 || pairCount == 0) return false;
        var edges = checked(pairCount * 2);

        using var byProvBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)nodeCount * sizeof(int));
        using var offsetsBuf = NativeBuffer.Alloc((long)(nodeCount + 1) * sizeof(int));
        var byProv = byProvBuf.AsSpan<int>(nodeCount);
        for (var i = 0; i < nodeCount; i++) byProv[i] = i;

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
