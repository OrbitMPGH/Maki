using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Several int8 queries dotted against stored rows without unpacking a row once per query. The sums
/// are the exact integers <see cref="EmbeddingMath.IntegerDotShortSbyte"/> gives, so scores built from
/// them are bit-identical.
/// </summary>
internal sealed class PackedDots
{
    /// <summary>Added to a nibble's level so it is unsigned, which is what the byte multiply needs.</summary>
    private const int Bias = 8;

    private readonly sbyte[] _queries;
    private readonly short[] _wide;
    private readonly int[] _biasSums;
    private readonly int _dimensions;
    private readonly int _step;

    public PackedDots(IReadOnlyList<float[]> queries, int dimensions)
    {
        Count = queries.Count;
        Scales = new float[Count];
        _dimensions = dimensions;
        _queries = new sbyte[Count * dimensions];
        _biasSums = new int[Count];
        for (var q = 0; q < Count; q++)
        {
            EmbeddingMath.QuantizeQuery(queries[q], out Scales[q]).CopyTo(_queries, q * dimensions);
            foreach (var level in _queries.AsSpan(q * dimensions, dimensions))
            {
                _biasSums[q] += Bias * level;
            }
        }

        var half = EmbeddingMath.PackedStride(dimensions);
        var packed = EmbeddingMath.ShouldPack(dimensions) && half * 2 == dimensions;
        _step = packed && Avx2.IsSupported && half % 32 == 0 ? 32
            : packed && Ssse3.IsSupported && half % 16 == 0 ? 16
            : 0;
        _wide = new short[_step == 0 ? _queries.Length : 0];
        if (_step == 0)
        {
            EmbeddingMath.WidenSbytesToShorts(_queries, _wide);
        }
    }

    public int Count { get; }

    /// <summary>Each query's quantization scale.</summary>
    public float[] Scales { get; }

    /// <summary>Writes one integer dot per query. <paramref name="scratch"/> holds one unpacked row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Dot(ReadOnlySpan<byte> row, Span<sbyte> scratch, Span<int> sums)
    {
        if (_step == 32)
        {
            Dot256(row, sums);
        }
        else if (_step == 16)
        {
            Dot128(row, sums);
        }
        else
        {
            EmbeddingMath.UnpackQuantized(row, scratch);
            for (var q = 0; q < Count; q++)
            {
                sums[q] = EmbeddingMath.IntegerDotShortSbyte(_wide.AsSpan(q * _dimensions, _dimensions), scratch);
            }
        }
    }

    // A pair of products is at most 2 x 15 x 128, so eight of them fit an int16 lane before it has to
    // be widened: four steps, as each step adds a low and a high nibble product.
    private const int StepsPerLane = 4;

    private void Dot256(ReadOnlySpan<byte> row, Span<int> sums)
    {
        var half = row.Length;
        var mask = Vector256.Create((byte)0x0F);
        var bias = Vector256.Create((byte)Bias);
        var ones = Vector256.Create((short)1);
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var all = ref MemoryMarshal.GetArrayDataReference(_queries);
        for (var q = 0; q < Count; q++)
        {
            ref var lowQuery = ref Unsafe.Add(ref all, q * _dimensions);
            ref var highQuery = ref Unsafe.Add(ref lowQuery, half);
            var total = Vector256<int>.Zero;
            for (var start = 0; start < half; start += 32 * StepsPerLane)
            {
                var lane = Vector256<short>.Zero;
                var end = Math.Min(half, start + (32 * StepsPerLane));
                for (var i = start; i < end; i += 32)
                {
                    var v = Vector256.LoadUnsafe(ref r, (nuint)i);
                    var low = (v & mask) ^ bias;
                    var high = (Avx2.ShiftRightLogical(v.AsUInt16(), 4).AsByte() & mask) ^ bias;
                    lane += Avx2.MultiplyAddAdjacent(low, Vector256.LoadUnsafe(ref lowQuery, (nuint)i));
                    lane += Avx2.MultiplyAddAdjacent(high, Vector256.LoadUnsafe(ref highQuery, (nuint)i));
                }

                total += Avx2.MultiplyAddAdjacent(lane, ones);
            }

            sums[q] = Vector256.Sum(total) - _biasSums[q];
        }
    }

    private void Dot128(ReadOnlySpan<byte> row, Span<int> sums)
    {
        var half = row.Length;
        var mask = Vector128.Create((byte)0x0F);
        var bias = Vector128.Create((byte)Bias);
        var ones = Vector128.Create((short)1);
        ref var r = ref MemoryMarshal.GetReference(row);
        ref var all = ref MemoryMarshal.GetArrayDataReference(_queries);
        for (var q = 0; q < Count; q++)
        {
            ref var lowQuery = ref Unsafe.Add(ref all, q * _dimensions);
            ref var highQuery = ref Unsafe.Add(ref lowQuery, half);
            var total = Vector128<int>.Zero;
            for (var start = 0; start < half; start += 16 * StepsPerLane)
            {
                var lane = Vector128<short>.Zero;
                var end = Math.Min(half, start + (16 * StepsPerLane));
                for (var i = start; i < end; i += 16)
                {
                    var v = Vector128.LoadUnsafe(ref r, (nuint)i);
                    var low = (v & mask) ^ bias;
                    var high = (Sse2.ShiftRightLogical(v.AsUInt16(), 4).AsByte() & mask) ^ bias;
                    lane += Ssse3.MultiplyAddAdjacent(low, Vector128.LoadUnsafe(ref lowQuery, (nuint)i));
                    lane += Ssse3.MultiplyAddAdjacent(high, Vector128.LoadUnsafe(ref highQuery, (nuint)i));
                }

                total += Sse2.MultiplyAddAdjacent(lane, ones);
            }

            sums[q] = Vector128.Sum(total) - _biasSums[q];
        }
    }
}
