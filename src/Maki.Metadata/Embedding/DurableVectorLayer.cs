namespace Maki.Metadata.Embedding;

/// <summary>
/// Standalone durable memory-mapped item-vector layer (<c>taste-vectors.mkvec</c> or
/// <c>feel-vectors.mkvec</c>). Stored independently of <c>embeddings.vecindex</c> so updating
/// taste or feel vectors never duplicates the matrix on disk or triggers a full index rebuild.
/// </summary>
internal sealed class DurableVectorLayer(
    Column<long> ids,
    Column<float> scales,
    Column<sbyte> data,
    int dimensions)
{
    internal const ulong TasteMagic = 0x3130434556544B4D; // "MKTVEC01"
    internal const ulong FeelMagic = 0x3130434556464B4D;  // "MKFVEC01"

    public Column<long> Ids => ids;

    public Column<float> Scales => scales;

    public Column<sbyte> Data => data;

    public int Dimensions => dimensions;

    public int Count => ids.Length;

    /// <summary>Opens and validates a durable vector layer file, or returns null if unusable.</summary>
    public static DurableVectorLayer? TryRead(string path, ulong magic) =>
        SnapshotFile.Load(path, magic, CompactGraphWire.DurableSnapshotKey, ReadFrom);

    internal static DurableVectorLayer? ReadFrom(BinaryReader reader)
    {
        var dim = reader.ReadInt32();
        var loadedIds = SnapshotFile.ReadArray<long>(reader);
        var loadedScales = SnapshotFile.ReadArray<float>(reader);
        var loadedData = SnapshotFile.ReadArray<sbyte>(reader);

        if (dim <= 0 || loadedIds.Length != loadedScales.Length
            || loadedData.Length != (long)loadedIds.Length * dim
            || !IsStrictlyAscending(loadedIds.Span))
        {
            return null;
        }

        return new DurableVectorLayer(loadedIds, loadedScales, loadedData, dim);
    }

    /// <summary>
    /// Projects this layer onto <paramref name="indexIds"/> by building only the per-row slot
    /// index array, referencing the memory-mapped vector matrix and scales directly with zero copy.
    /// </summary>
    public TasteLayer? ProjectOnto(ReadOnlySpan<long> indexIds, out int covered)
    {
        covered = 0;
        if (indexIds.IsEmpty || ids.Length == 0)
        {
            return null;
        }

        var slots = new int[indexIds.Length];
        Array.Fill(slots, -1);

        var layerIds = ids.Span;
        var layerScales = scales.Span;

        if (VectorIndex.IsSorted(indexIds))
        {
            var i = 0;
            var j = 0;
            while (i < indexIds.Length && j < layerIds.Length)
            {
                var idxId = indexIds[i];
                var layerId = layerIds[j];
                if (idxId == layerId)
                {
                    var scale = layerScales[j];
                    if (float.IsFinite(scale) && scale > 0)
                    {
                        slots[i] = j;
                        covered++;
                    }

                    i++;
                    j++;
                }
                else if (idxId < layerId)
                {
                    i++;
                }
                else
                {
                    j++;
                }
            }
        }
        else
        {
            for (var i = 0; i < indexIds.Length; i++)
            {
                var j = layerIds.BinarySearch(indexIds[i]);
                if (j >= 0)
                {
                    var scale = layerScales[j];
                    if (float.IsFinite(scale) && scale > 0)
                    {
                        slots[i] = j;
                        covered++;
                    }
                }
            }
        }

        return covered == 0 ? null : new TasteLayer(slots, data, scales, dimensions, covered);
    }

    private static bool IsStrictlyAscending(ReadOnlySpan<long> values)
    {
        for (var i = 1; i < values.Length; i++)
        {
            if (values[i] <= values[i - 1])
            {
                return false;
            }
        }

        return true;
    }
}
