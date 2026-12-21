using System.Runtime.CompilerServices;
using Maki.Metadata.Embedding;

namespace Maki.Metadata.SearchProfiles;

/// <summary>
/// Compact in-memory store of v10 descriptive search profile vectors (4-bit packed at 256+ dims,
/// ~10.4 MB for 81k series) plus each row's <c>thin_input</c> flag.
///
/// <para>
/// Kept as its own cache rather than inside <see cref="VectorIndex"/> so installing or swapping
/// <c>search-profiles.db</c> never invalidates <c>embeddings.vecindex</c>. Alignment to any
/// <see cref="VectorIndex"/> is computed once and held in a <see cref="ConditionalWeakTable{TKey, TValue}"/>
/// so it drops automatically when either index unloads.
/// </para>
/// </summary>
public sealed class SearchProfileIndex
{
    private readonly long[] _ids;
    private readonly byte[] _packed;
    private readonly float[] _scales;
    private readonly bool[] _thin;
    private readonly int _stride;
    private readonly Dictionary<long, int> _idToSlot;
    private readonly ConditionalWeakTable<VectorIndex, int[]> _rowMaps = new();

    public SearchProfileIndex(
        long[] ids,
        byte[] packed,
        float[] scales,
        bool[] thin,
        int dimensions,
        string modelVersion)
    {
        _ids = ids;
        _packed = packed;
        _scales = scales;
        _thin = thin;
        Dimensions = dimensions;
        ModelVersion = modelVersion;
        _stride = EmbeddingMath.PackedStride(dimensions);
        _idToSlot = new Dictionary<long, int>(ids.Length);
        for (var i = 0; i < ids.Length; i++)
        {
            _idToSlot[ids[i]] = i;
        }
    }

    public int Count => _ids.Length;

    public int Dimensions { get; }

    public string ModelVersion { get; }

    public bool IsThinAt(int slot) => _thin[slot];

    public float ScaleAt(int slot) => _scales[slot];

    public bool TryGetSlot(long seriesId, out int slot) => _idToSlot.TryGetValue(seriesId, out slot);

    public void UnpackSlot(int slot, Span<sbyte> dest) =>
        EmbeddingMath.UnpackQuantized(_packed.AsSpan(slot * _stride, _stride), dest);

    /// <summary>
    /// Row-aligned map from <paramref name="index"/> row to profile slot (<c>-1</c> when unprofiled).
    /// Cached weakly per <see cref="VectorIndex"/> instance.
    /// </summary>
    public int[] GetRowToSlotMap(VectorIndex index) =>
        _rowMaps.GetValue(index, idx =>
        {
            var map = new int[idx.Count];
            for (var r = 0; r < idx.Count; r++)
            {
                map[r] = _idToSlot.TryGetValue(idx.IdAt(r), out var slot) ? slot : -1;
            }

            return map;
        });

    /// <summary>
    /// Scores all rows allowed by <paramref name="plan"/> in <paramref name="index"/> using
    /// per-query mean/std alignment of profile cosines onto the synopsis cosine scale:
    /// <c>max(synopsisCos, mu_s + (profileCos - mu_p) * (sd_s / sd_p) - thinPenalty)</c>.
    /// Unprofiled rows keep their raw synopsis cosine on the identical scale.
    /// </summary>
    public float[] ComputeAlignedDenseScores(
        VectorIndex index,
        FilterPlan plan,
        short[] wideQuery,
        float queryScale,
        float thinPenalty = 0.025f,
        CancellationToken ct = default)
    {
        var count = index.Count;
        var dim = index.Dimensions;
        var scores = new float[count];
        var profileScores = new float[count];
        var rowToSlot = GetRowToSlotMap(index);
        var hasMatch = Dimensions == dim && Count > 0;

        var parallelOpts = new ParallelOptions { CancellationToken = ct };
        var blockCount = (count + 63) >> 6;

        Parallel.For(0, blockCount, parallelOpts, b =>
        {
            var start = b << 6;
            var len = Math.Min(64, count - start);
            Span<sbyte> unpacked = dim <= 1024 ? stackalloc sbyte[dim] : new sbyte[dim];
            var wideSpan = wideQuery.AsSpan();

            for (var i = 0; i < len; i++)
            {
                var row = start + i;
                if (!index.Matches(row, plan))
                {
                    scores[row] = float.NegativeInfinity;
                    profileScores[row] = float.NegativeInfinity;
                    continue;
                }

                index.UnpackRow(row, unpacked);
                scores[row] = EmbeddingMath.QuantizedDotShortSbyte(
                    wideSpan, queryScale, unpacked, index.ScaleAt(row));

                var slot = hasMatch ? rowToSlot[row] : -1;
                if (slot >= 0)
                {
                    UnpackSlot(slot, unpacked);
                    profileScores[row] = EmbeddingMath.QuantizedDotShortSbyte(
                        wideSpan, queryScale, unpacked, ScaleAt(slot));
                }
                else
                {
                    profileScores[row] = float.NegativeInfinity;
                }
            }
        });

        if (!hasMatch)
        {
            return scores;
        }

        // Fit mean and std on allowed, non-thin profiled rows so unprofiled (e.g. adult) rows stay
        // directly comparable to profiled rows without a cosine-baseline bias.
        double sumS = 0, sumS2 = 0, sumP = 0, sumP2 = 0;
        var refCount = 0;
        for (var row = 0; row < count; row++)
        {
            var slot = rowToSlot[row];
            if (slot < 0 || _thin[slot])
            {
                continue;
            }

            var s = scores[row];
            var p = profileScores[row];
            if (float.IsNegativeInfinity(s) || float.IsNegativeInfinity(p))
            {
                continue;
            }

            sumS += s;
            sumS2 += (double)s * s;
            sumP += p;
            sumP2 += (double)p * p;
            refCount++;
        }

        float muS, sdS, muP, sdP;
        if (refCount > 100)
        {
            muS = (float)(sumS / refCount);
            muP = (float)(sumP / refCount);
            var varS = (sumS2 / refCount) - ((double)muS * muS);
            var varP = (sumP2 / refCount) - ((double)muP * muP);
            sdS = MathF.Max(MathF.Sqrt((float)Math.Max(varS, 0)), 1e-4f);
            sdP = MathF.Max(MathF.Sqrt((float)Math.Max(varP, 0)), 1e-4f);
        }
        else
        {
            muS = 0f;
            muP = 0.05f;
            sdS = 1f;
            sdP = 1f;
        }

        var ratio = sdS / sdP;
        for (var row = 0; row < count; row++)
        {
            var slot = rowToSlot[row];
            if (slot < 0)
            {
                continue;
            }

            var p = profileScores[row];
            if (float.IsNegativeInfinity(p))
            {
                continue;
            }

            var aligned = muS + ((p - muP) * ratio) - (_thin[slot] ? thinPenalty : 0f);
            if (aligned > scores[row])
            {
                scores[row] = aligned;
            }
        }

        return scores;
    }
}
