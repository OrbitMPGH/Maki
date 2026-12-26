using System.Buffers;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Maki.Metadata.Ease;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Pure vector helpers for the embedding pipeline: L2 normalization, cosine similarity,
/// float[]↔blob codec, and the hybrid recommendation score. Kept dependency-free and
/// unit-tested so the scoring is verifiable without a model.
/// </summary>
public static class EmbeddingMath
{
    /// <summary>Normalizes a vector to unit length in place (no-op for a zero vector).</summary>
    public static void NormalizeInPlace(float[] vec)
    {
        var norm = MathF.Sqrt(TensorPrimitives.Dot(vec, vec));
        if (norm <= 1e-8f)
        {
            return;
        }

        for (var i = 0; i < vec.Length; i++)
        {
            vec[i] /= norm;
        }
    }

    /// <summary>Cosine similarity. Assumes both vectors are already unit-normalized (dot == cosine).</summary>
    public static float Cosine(float[] a, float[] b) =>
        a.Length == b.Length ? TensorPrimitives.Dot(a, b) : 0f;

    /// <summary>
    /// Dot product of a float query vector against an int8-quantized vector without retaining a
    /// dequantized <c>float[]</c>. Dequantizes into a small stack/pooled scratch span and runs
    /// <see cref="TensorPrimitives.Dot{T}"/> so results are bit-identical to
    /// <c>Cosine(query, FromQuantizedBlob(quantized, scale))</c>.
    /// </summary>
    internal static float DotFloatSbyte(ReadOnlySpan<float> query, ReadOnlySpan<sbyte> quantized, float scale)
    {
        if (query.Length != quantized.Length)
        {
            return 0f;
        }

        if (query.Length == 0)
        {
            return 0f;
        }

        float[]? rented = null;
        Span<float> scratch = query.Length <= 1024
            ? stackalloc float[query.Length]
            : (rented = ArrayPool<float>.Shared.Rent(query.Length)).AsSpan(0, query.Length);
        try
        {
            var i = 0;
            if (Vector256.IsHardwareAccelerated)
            {
                for (; i <= quantized.Length - 16; i += 16)
                {
                    var wide = Vector256.WidenLower(Vector128.Create(quantized.Slice(i, 16)).ToVector256());
                    (Vector256.ConvertToSingle(Vector256.WidenLower(wide)) * scale).CopyTo(scratch[i..]);
                    (Vector256.ConvertToSingle(Vector256.WidenUpper(wide)) * scale).CopyTo(scratch[(i + 8)..]);
                }
            }

            for (; i < quantized.Length; i++)
            {
                scratch[i] = quantized[i] * scale;
            }

            return TensorPrimitives.Dot(query, scratch);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<float>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Index of the seed vector most similar to <paramref name="candidate"/> (highest cosine);
    /// -1 if <paramref name="seeds"/> is empty. Used to attribute a semantic pick to the one
    /// seed whose "feel" drove it.
    /// </summary>
    public static int MostSimilar(float[] candidate, IReadOnlyList<float[]> seeds)
    {
        var best = -1;
        var bestSim = float.NegativeInfinity;
        for (var i = 0; i < seeds.Count; i++)
        {
            var sim = Cosine(candidate, seeds[i]);
            if (sim > bestSim)
            {
                bestSim = sim;
                best = i;
            }
        }

        return best;
    }

    /// <summary>Mean of several unit vectors, re-normalized — the seed vector for a set of series.</summary>
    public static float[]? Mean(IReadOnlyList<float[]> vectors)
    {
        if (vectors.Count == 0)
        {
            return null;
        }

        var dim = vectors[0].Length;
        var sum = new float[dim];
        foreach (var v in vectors)
        {
            if (v.Length != dim)
            {
                continue;
            }

            TensorPrimitives.Add(sum, v, sum);
        }

        NormalizeInPlace(sum);
        return sum;
    }

    /// <summary>
    /// Weighted mean of several unit vectors, re-normalized. Each vector contributes in proportion
    /// to its weight (a highly-rated seed pulls the seed vector toward its "feel"); non-positive or
    /// mismatched-dimension entries are skipped. Null when nothing contributes.
    /// </summary>
    public static float[]? WeightedMean(IReadOnlyList<(float[] Vec, double Weight)> weighted)
    {
        if (weighted.Count == 0)
        {
            return null;
        }

        var dim = weighted[0].Vec.Length;
        var sum = new float[dim];
        var contributed = false;
        foreach (var (v, weight) in weighted)
        {
            if (v.Length != dim || weight <= 0)
            {
                continue;
            }

            for (var i = 0; i < dim; i++)
            {
                sum[i] += v[i] * (float)weight;
            }

            contributed = true;
        }

        if (!contributed)
        {
            return null;
        }

        NormalizeInPlace(sum);
        return sum;
    }

    /// <summary>
    /// Quantizes a vector to int8 with a per-vector scale, for the in-memory search index
    /// (<see cref="VectorIndex"/>) — a quarter of float32's memory, and on unit vectors the
    /// cosine error stays well under the gap between adjacent search results. Returns the scale
    /// the integer dot product has to be multiplied by; <paramref name="dest"/> must be at least
    /// as long as <paramref name="vec"/>.
    /// </summary>
    public static float Quantize(ReadOnlySpan<float> vec, Span<sbyte> dest)
    {
        var max = MathF.Abs(TensorPrimitives.MaxMagnitude(vec));
        if (max <= 1e-8f)
        {
            dest[..vec.Length].Clear();
            return 0f;
        }

        var scale = max / 127f;
        for (var i = 0; i < vec.Length; i++)
        {
            dest[i] = (sbyte)Math.Clamp((int)MathF.Round(vec[i] / scale), -127, 127);
        }

        return scale;
    }

    /// <summary>
    /// Dot product of two <see cref="Quantize"/>d vectors, staying in integers the whole way.
    /// Both are unit-normalized, so this is the cosine.
    /// <para>
    /// The query is quantized once per search (<see cref="QuantizeQuery"/>) so a scan never widens
    /// a row back to float: the previous shape converted each row into a 768-float scratch buffer
    /// and dotted that, which is ~6 KB of L1 traffic per row on top of the 768 bytes the row
    /// actually is. Quantizing the query too roughly doubles the cosine's error — still ~3 decimal
    /// digits on unit vectors, far finer than the gap between neighbouring results, which is the
    /// same trade the stored rows already make.
    /// </para>
    /// </summary>
    public static float QuantizedDot(
        ReadOnlySpan<sbyte> query, float queryScale, ReadOnlySpan<sbyte> row, float rowScale) =>
        query.Length == row.Length ? IntegerDot(query, row) * queryScale * rowScale : 0f;

    /// <summary>
    /// Quantizes a query vector so it can be dotted against stored rows without leaving integers.
    /// Same codec as <see cref="Quantize"/>; separate name because the lifetime is different — a
    /// query is packed once and reused across every row of a scan.
    /// </summary>
    public static sbyte[] QuantizeQuery(ReadOnlySpan<float> query, out float scale)
    {
        var packed = new sbyte[query.Length];
        scale = Quantize(query, packed);
        return packed;
    }

    /// <summary>
    /// Levels either side of zero in a packed element. Four bits hold -8..7; the codec is symmetric
    /// like <see cref="Quantize"/>, so -8 is left unused rather than giving the negative side a
    /// step the positive side has no answer for.
    /// </summary>
    public const int PackedLevels = 7;

    /// <summary>
    /// Narrowest vector that is packed. Below it rows are stored one int8 per byte, unchanged.
    ///
    /// <para>
    /// Packing is only free because the per-element error averages out across the dot product, so
    /// it gets safer as vectors get wider and the floor is the honest expression of that. Measured:
    /// free at 768, free at 256 (the width that ships: -0.0010 nDCG@40, 95% [-0.0028, +0.0007],
    /// single seed against MangaUpdates, and +0.0010 [-0.0010, +0.0031] on held-out reading lists,
    /// against the same 256-dim rows at int8), and at 128, the behavioural layer, the same change
    /// cost -0.0015, 95% [-0.0032, +0.0001], which is not a result but is not nothing either. So the
    /// floor is the narrowest width measured free, and the behavioural layer stays below it.
    /// </para>
    /// </summary>
    public const int PackMinimumDimensions = 256;

    /// <summary>Whether a row this wide is stored as 4-bit levels rather than int8.</summary>
    public static bool ShouldPack(int dimensions) => dimensions >= PackMinimumDimensions;

    /// <summary>Bytes a stored row of <paramref name="dimensions"/> elements occupies.</summary>
    public static int PackedStride(int dimensions) =>
        ShouldPack(dimensions) ? (dimensions + 1) / 2 : dimensions;

    private static readonly byte[] PackLowLut = BuildPackLut(high: false);
    private static readonly byte[] PackHighLut = BuildPackLut(high: true);

    private static byte[] BuildPackLut(bool high)
    {
        var step = 127f / PackedLevels;
        var lut = new byte[256];
        for (var b = 0; b < 256; b++)
        {
            var level = Math.Clamp((int)MathF.Round((sbyte)b / step), -PackedLevels, PackedLevels);
            lut[b] = (byte)(high ? (level << 4) : (level & 0x0F));
        }

        return lut;
    }

    /// <summary>
    /// Packs an int8 row into 4-bit levels, two to a byte, and returns the factor the row's scale
    /// has to be multiplied by for a level to still stand for the same number.
    ///
    /// <para>
    /// Halves what the index holds and measured free at both widths it has run at. At 768 (93 MB
    /// against 46 MB at catalogue scale): over 500 held-out reader libraries with the behavioural
    /// channel off, nDCG@40 moved +0.0010, bootstrap 95% [-0.0009, +0.0030], and over 400 requests
    /// on the independent MangaUpdates grader -0.0003, 95% [-0.0011, +0.0004]. At 256, the width
    /// that ships (31 MB against 16 MB), see <see cref="PackMinimumDimensions"/>. The width is what
    /// makes it free: the per-element error averages out of a wide dot product. Do NOT extend this
    /// to the behavioural vectors, which are 128 and where the same change measured -0.0015, 95%
    /// [-0.0032, +0.0001].
    /// </para>
    ///
    /// <para>
    /// An odd final element packs into the low nibble of the last byte and leaves the high one
    /// zero, which unpacks as a zero contribution rather than reading past the row.
    /// </para>
    /// </summary>
    public static float PackQuantized(ReadOnlySpan<sbyte> row, Span<byte> dest)
    {
        var expected = PackedStride(row.Length);
        if (dest.Length != expected)
        {
            throw new ArgumentException(
                $"Destination length ({dest.Length}) must equal PackedStride({row.Length}) ({expected}).",
                nameof(dest));
        }

        if (!ShouldPack(row.Length))
        {
            MemoryMarshal.AsBytes(row).CopyTo(dest);
            return 1f;
        }

        // Byte i holds element i in the low nibble and element i + dest.Length in the high one,
        // rather than the adjacent pair. Both halves of an unpacked row are then contiguous runs of
        // one nibble each, which is what lets UnpackQuantized do it in vector lanes instead of
        // interleaved scalar writes.
        var step = 127f / PackedLevels;
        var half = expected;
        var fullPairs = Math.Min(half, row.Length - half);
        var bytes = MemoryMarshal.AsBytes(row);
        ref var srcRef = ref MemoryMarshal.GetReference(bytes);
        ref var dstRef = ref MemoryMarshal.GetReference(dest);
        ref var loRef = ref MemoryMarshal.GetArrayDataReference(PackLowLut);
        ref var hiRef = ref MemoryMarshal.GetArrayDataReference(PackHighLut);
        for (var i = 0; i < fullPairs; i++)
        {
            Unsafe.Add(ref dstRef, i) = (byte)(
                Unsafe.Add(ref loRef, Unsafe.Add(ref srcRef, i))
                | Unsafe.Add(ref hiRef, Unsafe.Add(ref srcRef, i + half)));
        }

        for (var i = fullPairs; i < half; i++)
        {
            Unsafe.Add(ref dstRef, i) = Unsafe.Add(ref loRef, Unsafe.Add(ref srcRef, i));
        }

        return step;
    }

    /// <summary>
    /// Expands a packed row into one sbyte per dimension. The values are LEVELS, not the int8s they
    /// came from, so they are only meaningful against a scale that has been through
    /// <see cref="PackQuantized"/>.
    /// </summary>
    public static void UnpackQuantized(ReadOnlySpan<byte> packed, Span<sbyte> dest)
    {
        if (!ShouldPack(dest.Length))
        {
            packed.CopyTo(MemoryMarshal.AsBytes(dest));
            return;
        }

        var half = packed.Length;
        var signed = MemoryMarshal.Cast<byte, sbyte>(packed);
        var i = 0;
        var width = Vector<sbyte>.Count;
        if (Vector.IsHardwareAccelerated && packed.Length >= width)
        {
            // Shifting left then arithmetic-right is what sign-extends a nibble; the high half only
            // needs the arithmetic shift. Both halves are whole lanes because of the layout
            // PackQuantized writes.
            for (; i <= packed.Length - width && i + half + width <= dest.Length; i += width)
            {
                var v = new Vector<sbyte>(signed.Slice(i, width));
                Vector.ShiftRightArithmetic(Vector.ShiftLeft(v, 4), 4).CopyTo(dest.Slice(i, width));
                Vector.ShiftRightArithmetic(v, 4).CopyTo(dest.Slice(i + half, width));
            }
        }

        for (; i < packed.Length; i++)
        {
            var b = packed[i];
            // Through sbyte in both halves: an int shift would not sign-extend a nibble, and every
            // negative level would read back as a large positive one.
            dest[i] = (sbyte)((sbyte)(b << 4) >> 4);
            if (i + half < dest.Length)
            {
                dest[i + half] = (sbyte)((sbyte)b >> 4);
            }
        }
    }

    /// <summary>
    /// Widens int8 values into int16 once so a row or query can be dotted against many counterparts
    /// with <see cref="IntegerDotShort"/> without re-widening on every inner dot product.
    /// </summary>
    internal static void WidenSbytesToShorts(ReadOnlySpan<sbyte> src, Span<short> dst)
    {
        var len = src.Length;
        var i = 0;
        if (len > 0)
        {
            ref var srcRef = ref MemoryMarshal.GetReference(src);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);

            if (Avx2.IsSupported && len >= 16)
            {
                for (; i <= len - 16; i += 16)
                {
                    var v = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref srcRef, (nuint)i));
                    v.StoreUnsafe(ref dstRef, (nuint)i);
                }
            }
            else if (Sse41.IsSupported && len >= 8)
            {
                WidenSbytesToShortsSse41(src, dst);
                return;
            }
            else if (AdvSimd.IsSupported && len >= 16)
            {
                for (; i <= len - 16; i += 16)
                {
                    var v = Vector128.LoadUnsafe(ref srcRef, (nuint)i);
                    AdvSimd.SignExtendWideningLower(v.GetLower()).StoreUnsafe(ref dstRef, (nuint)i);
                    AdvSimd.SignExtendWideningUpper(v).StoreUnsafe(ref dstRef, (nuint)(i + 8));
                }
            }
        }

        for (; i < len; i++)
        {
            dst[i] = src[i];
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WidenSbytesToShortsSse41(ReadOnlySpan<sbyte> src, Span<short> dst)
    {
        var len = src.Length;
        var i = 0;
        if (len >= 8)
        {
            ref var srcRef = ref MemoryMarshal.GetReference(src);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);
            for (; i <= len - 8; i += 8)
            {
                var v = Sse41.ConvertToVector128Int16(Vector64.LoadUnsafe(ref srcRef, (nuint)i).ToVector128Unsafe());
                v.StoreUnsafe(ref dstRef, (nuint)i);
            }
        }

        for (; i < len; i++)
        {
            dst[i] = src[i];
        }
    }

    /// <summary>
    /// Exact int32 dot product of two pre-widened int16 vectors (originating from int8 values in
    /// [-128, 127], so pairwise products fit well within int32). Uses AVX2 <c>vpmaddwd</c>,
    /// SSE2 <c>pmaddwd</c>, or ARM64 <c>smlal</c> with a scalar tail.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotShort(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        var len = a.Length;
        if (len != b.Length || len == 0)
        {
            return 0;
        }

        var sum = 0;
        var i = 0;
        ref var aRef = ref MemoryMarshal.GetReference(a);
        ref var bRef = ref MemoryMarshal.GetReference(b);

        if (Avx2.IsSupported && len >= 16)
        {
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (; i <= len - 32; i += 32)
            {
                var va0 = Vector256.LoadUnsafe(ref aRef, (nuint)i);
                var vb0 = Vector256.LoadUnsafe(ref bRef, (nuint)i);
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(va0, vb0));

                var va1 = Vector256.LoadUnsafe(ref aRef, (nuint)(i + 16));
                var vb1 = Vector256.LoadUnsafe(ref bRef, (nuint)(i + 16));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(va1, vb1));
            }

            if (i <= len - 16)
            {
                var va = Vector256.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector256.LoadUnsafe(ref bRef, (nuint)i);
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(va, vb));
                i += 16;
            }

            sum = Vector256.Sum(Avx2.Add(acc0, acc1));
        }
        else if (Sse2.IsSupported && len >= 8)
        {
            return IntegerDotShortSse2(a, b);
        }
        else if (AdvSimd.IsSupported && len >= 8)
        {
            var acc0 = Vector128<int>.Zero;
            var acc1 = Vector128<int>.Zero;
            for (; i <= len - 8; i += 8)
            {
                var va = Vector128.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector128.LoadUnsafe(ref bRef, (nuint)i);
                acc0 = AdvSimd.MultiplyWideningLowerAndAdd(acc0, va.GetLower(), vb.GetLower());
                acc1 = AdvSimd.MultiplyWideningUpperAndAdd(acc1, va, vb);
            }

            sum = Vector128.Sum(AdvSimd.Add(acc0, acc1));
        }

        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotShortSse2(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        var len = a.Length;
        var sum = 0;
        var i = 0;
        if (len >= 8)
        {
            ref var aRef = ref MemoryMarshal.GetReference(a);
            ref var bRef = ref MemoryMarshal.GetReference(b);
            var acc = Vector128<int>.Zero;
            for (; i <= len - 8; i += 8)
            {
                var va = Vector128.LoadUnsafe(ref aRef, (nuint)i);
                var vb = Vector128.LoadUnsafe(ref bRef, (nuint)i);
                acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(va, vb));
            }

            sum = Vector128.Sum(acc);
        }

        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    /// <summary>
    /// Computes four exact int32 dot products of one pre-widened row against four contiguous
    /// pre-widened queries, reusing each loaded row vector four times in registers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void IntegerDotShort4(
        ReadOnlySpan<short> row,
        ReadOnlySpan<short> q0,
        ReadOnlySpan<short> q1,
        ReadOnlySpan<short> q2,
        ReadOnlySpan<short> q3,
        out int d0,
        out int d1,
        out int d2,
        out int d3)
    {
        var len = row.Length;
        var i = 0;
        int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        if (len > 0)
        {
            ref var rRef = ref MemoryMarshal.GetReference(row);
            ref var q0Ref = ref MemoryMarshal.GetReference(q0);
            ref var q1Ref = ref MemoryMarshal.GetReference(q1);
            ref var q2Ref = ref MemoryMarshal.GetReference(q2);
            ref var q3Ref = ref MemoryMarshal.GetReference(q3);

            if (Avx2.IsSupported && len >= 16)
            {
                var a0 = Vector256<int>.Zero;
                var a1 = Vector256<int>.Zero;
                var a2 = Vector256<int>.Zero;
                var a3 = Vector256<int>.Zero;
                for (; i <= len - 16; i += 16)
                {
                    var rv = Vector256.LoadUnsafe(ref rRef, (nuint)i);
                    a0 = Avx2.Add(a0, Avx2.MultiplyAddAdjacent(rv, Vector256.LoadUnsafe(ref q0Ref, (nuint)i)));
                    a1 = Avx2.Add(a1, Avx2.MultiplyAddAdjacent(rv, Vector256.LoadUnsafe(ref q1Ref, (nuint)i)));
                    a2 = Avx2.Add(a2, Avx2.MultiplyAddAdjacent(rv, Vector256.LoadUnsafe(ref q2Ref, (nuint)i)));
                    a3 = Avx2.Add(a3, Avx2.MultiplyAddAdjacent(rv, Vector256.LoadUnsafe(ref q3Ref, (nuint)i)));
                }

                s0 = Vector256.Sum(a0);
                s1 = Vector256.Sum(a1);
                s2 = Vector256.Sum(a2);
                s3 = Vector256.Sum(a3);
            }
            else if (Sse2.IsSupported && len >= 8)
            {
                IntegerDotShort4Sse2(row, q0, q1, q2, q3, out d0, out d1, out d2, out d3);
                return;
            }
            else if (AdvSimd.IsSupported && len >= 8)
            {
                var a0 = Vector128<int>.Zero;
                var a1 = Vector128<int>.Zero;
                var a2 = Vector128<int>.Zero;
                var a3 = Vector128<int>.Zero;
                for (; i <= len - 8; i += 8)
                {
                    var rv = Vector128.LoadUnsafe(ref rRef, (nuint)i);
                    var rLo = rv.GetLower();
                    var v0 = Vector128.LoadUnsafe(ref q0Ref, (nuint)i);
                    var v1 = Vector128.LoadUnsafe(ref q1Ref, (nuint)i);
                    var v2 = Vector128.LoadUnsafe(ref q2Ref, (nuint)i);
                    var v3 = Vector128.LoadUnsafe(ref q3Ref, (nuint)i);
                    a0 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(a0, rLo, v0.GetLower()), rv, v0);
                    a1 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(a1, rLo, v1.GetLower()), rv, v1);
                    a2 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(a2, rLo, v2.GetLower()), rv, v2);
                    a3 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(a3, rLo, v3.GetLower()), rv, v3);
                }

                s0 = Vector128.Sum(a0);
                s1 = Vector128.Sum(a1);
                s2 = Vector128.Sum(a2);
                s3 = Vector128.Sum(a3);
            }
        }

        for (; i < len; i++)
        {
            int r = row[i];
            s0 += r * q0[i];
            s1 += r * q1[i];
            s2 += r * q2[i];
            s3 += r * q3[i];
        }

        d0 = s0;
        d1 = s1;
        d2 = s2;
        d3 = s3;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void IntegerDotShort4Sse2(
        ReadOnlySpan<short> row,
        ReadOnlySpan<short> q0,
        ReadOnlySpan<short> q1,
        ReadOnlySpan<short> q2,
        ReadOnlySpan<short> q3,
        out int d0,
        out int d1,
        out int d2,
        out int d3)
    {
        var len = row.Length;
        var i = 0;
        int s0 = 0, s1 = 0, s2 = 0, s3 = 0;
        if (len >= 8)
        {
            ref var rRef = ref MemoryMarshal.GetReference(row);
            ref var q0Ref = ref MemoryMarshal.GetReference(q0);
            ref var q1Ref = ref MemoryMarshal.GetReference(q1);
            ref var q2Ref = ref MemoryMarshal.GetReference(q2);
            ref var q3Ref = ref MemoryMarshal.GetReference(q3);
            var a0 = Vector128<int>.Zero;
            var a1 = Vector128<int>.Zero;
            var a2 = Vector128<int>.Zero;
            var a3 = Vector128<int>.Zero;
            for (; i <= len - 8; i += 8)
            {
                var rv = Vector128.LoadUnsafe(ref rRef, (nuint)i);
                a0 = Sse2.Add(a0, Sse2.MultiplyAddAdjacent(rv, Vector128.LoadUnsafe(ref q0Ref, (nuint)i)));
                a1 = Sse2.Add(a1, Sse2.MultiplyAddAdjacent(rv, Vector128.LoadUnsafe(ref q1Ref, (nuint)i)));
                a2 = Sse2.Add(a2, Sse2.MultiplyAddAdjacent(rv, Vector128.LoadUnsafe(ref q2Ref, (nuint)i)));
                a3 = Sse2.Add(a3, Sse2.MultiplyAddAdjacent(rv, Vector128.LoadUnsafe(ref q3Ref, (nuint)i)));
            }

            s0 = Vector128.Sum(a0);
            s1 = Vector128.Sum(a1);
            s2 = Vector128.Sum(a2);
            s3 = Vector128.Sum(a3);
        }

        for (; i < len; i++)
        {
            int r = row[i];
            s0 += r * q0[i];
            s1 += r * q1[i];
            s2 += r * q2[i];
            s3 += r * q3[i];
        }

        d0 = s0;
        d1 = s1;
        d2 = s2;
        d3 = s3;
    }

    /// <summary>
    /// Quantized dot product of a single pre-widened int16 query against an int8 row, widening the
    /// row in registers without a stack scratch buffer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float QuantizedDotShortSbyte(
        ReadOnlySpan<short> wideQuery, float queryScale, ReadOnlySpan<sbyte> row, float rowScale) =>
        wideQuery.Length == row.Length ? IntegerDotShortSbyte(wideQuery, row) * queryScale * rowScale : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotShortSbyte(ReadOnlySpan<short> wideQuery, ReadOnlySpan<sbyte> row)
    {
        var len = wideQuery.Length;
        if (len != row.Length || len == 0)
        {
            return 0;
        }

        var sum = 0;
        var i = 0;
        ref var qRef = ref MemoryMarshal.GetReference(wideQuery);
        ref var rRef = ref MemoryMarshal.GetReference(row);

        if (Avx2.IsSupported && len >= 16)
        {
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (; i <= len - 32; i += 32)
            {
                var q0 = Vector256.LoadUnsafe(ref qRef, (nuint)i);
                var r0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref rRef, (nuint)i));
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(q0, r0));

                var q1 = Vector256.LoadUnsafe(ref qRef, (nuint)(i + 16));
                var r1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref rRef, (nuint)(i + 16)));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(q1, r1));
            }

            if (i <= len - 16)
            {
                var q = Vector256.LoadUnsafe(ref qRef, (nuint)i);
                var r = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref rRef, (nuint)i));
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(q, r));
                i += 16;
            }

            sum = Vector256.Sum(Avx2.Add(acc0, acc1));
        }
        else if (Sse41.IsSupported && len >= 8)
        {
            return IntegerDotShortSbyteSse41(wideQuery, row);
        }
        else if (AdvSimd.IsSupported && len >= 16)
        {
            var acc0 = Vector128<int>.Zero;
            var acc1 = Vector128<int>.Zero;
            for (; i <= len - 16; i += 16)
            {
                var rBytes = Vector128.LoadUnsafe(ref rRef, (nuint)i);
                var rLo = AdvSimd.SignExtendWideningLower(rBytes.GetLower());
                var rHi = AdvSimd.SignExtendWideningUpper(rBytes);
                var qLo = Vector128.LoadUnsafe(ref qRef, (nuint)i);
                var qHi = Vector128.LoadUnsafe(ref qRef, (nuint)(i + 8));
                acc0 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(acc0, qLo.GetLower(), rLo.GetLower()), qLo, rLo);
                acc1 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(acc1, qHi.GetLower(), rHi.GetLower()), qHi, rHi);
            }

            sum = Vector128.Sum(AdvSimd.Add(acc0, acc1));
        }

        for (; i < len; i++)
        {
            sum += wideQuery[i] * row[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotShortSbyteSse41(ReadOnlySpan<short> wideQuery, ReadOnlySpan<sbyte> row)
    {
        var len = wideQuery.Length;
        var sum = 0;
        var i = 0;
        if (len >= 8)
        {
            ref var qRef = ref MemoryMarshal.GetReference(wideQuery);
            ref var rRef = ref MemoryMarshal.GetReference(row);
            var acc = Vector128<int>.Zero;
            for (; i <= len - 8; i += 8)
            {
                var q = Vector128.LoadUnsafe(ref qRef, (nuint)i);
                var r = Sse41.ConvertToVector128Int16(Vector64.LoadUnsafe(ref rRef, (nuint)i).ToVector128Unsafe());
                acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(q, r));
            }

            sum = Vector128.Sum(acc);
        }

        for (; i < len; i++)
        {
            sum += wideQuery[i] * row[i];
        }

        return sum;
    }

    /// <summary>
    /// Sum of elementwise int8 products, accumulated in int32. A product peaks at 127×127, so even
    /// a 1024-dimension vector cannot come near overflowing — which is what lets the whole dot stay
    /// in integer lanes, four to a float's width.
    /// </summary>
    internal static int IntegerDot(ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b)
    {
        var len = a.Length;
        if (len == 0)
        {
            return 0;
        }

        var sum = 0;
        var i = 0;
        ref var aRef = ref MemoryMarshal.GetReference(a);
        ref var bRef = ref MemoryMarshal.GetReference(b);

        if (Avx2.IsSupported && len >= 16)
        {
            var acc0 = Vector256<int>.Zero;
            var acc1 = Vector256<int>.Zero;
            for (; i <= len - 32; i += 32)
            {
                var va0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref aRef, (nuint)i));
                var vb0 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref bRef, (nuint)i));
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(va0, vb0));

                var va1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref aRef, (nuint)(i + 16)));
                var vb1 = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref bRef, (nuint)(i + 16)));
                acc1 = Avx2.Add(acc1, Avx2.MultiplyAddAdjacent(va1, vb1));
            }

            if (i <= len - 16)
            {
                var va = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref aRef, (nuint)i));
                var vb = Avx2.ConvertToVector256Int16(Vector128.LoadUnsafe(ref bRef, (nuint)i));
                acc0 = Avx2.Add(acc0, Avx2.MultiplyAddAdjacent(va, vb));
                i += 16;
            }

            sum = Vector256.Sum(Avx2.Add(acc0, acc1));
        }
        else if (Sse41.IsSupported && len >= 8)
        {
            return IntegerDotSse41(a, b);
        }
        else if (AdvSimd.IsSupported && len >= 16)
        {
            var acc0 = Vector128<int>.Zero;
            var acc1 = Vector128<int>.Zero;
            for (; i <= len - 16; i += 16)
            {
                var vaBytes = Vector128.LoadUnsafe(ref aRef, (nuint)i);
                var vbBytes = Vector128.LoadUnsafe(ref bRef, (nuint)i);
                var vaLo = AdvSimd.SignExtendWideningLower(vaBytes.GetLower());
                var vbLo = AdvSimd.SignExtendWideningLower(vbBytes.GetLower());
                var vaHi = AdvSimd.SignExtendWideningUpper(vaBytes);
                var vbHi = AdvSimd.SignExtendWideningUpper(vbBytes);
                acc0 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(acc0, vaLo.GetLower(), vbLo.GetLower()), vaLo, vbLo);
                acc1 = AdvSimd.MultiplyWideningUpperAndAdd(AdvSimd.MultiplyWideningLowerAndAdd(acc1, vaHi.GetLower(), vbHi.GetLower()), vaHi, vbHi);
            }

            sum = Vector128.Sum(AdvSimd.Add(acc0, acc1));
        }
        else if (Vector.IsHardwareAccelerated && len >= Vector<sbyte>.Count)
        {
            var width = Vector<sbyte>.Count;
            var acc = Vector<int>.Zero;
            for (; i <= len - width; i += width)
            {
                Vector.Widen(new Vector<sbyte>(a.Slice(i, width)), out var aShortLow, out var aShortHigh);
                Vector.Widen(new Vector<sbyte>(b.Slice(i, width)), out var bShortLow, out var bShortHigh);
                Vector.Widen(aShortLow, out var a0, out var a1);
                Vector.Widen(aShortHigh, out var a2, out var a3);
                Vector.Widen(bShortLow, out var b0, out var b1);
                Vector.Widen(bShortHigh, out var b2, out var b3);
                acc += (a0 * b0) + (a1 * b1) + (a2 * b2) + (a3 * b3);
            }

            sum = Vector.Sum(acc);
        }

        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotSse41(ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b)
    {
        var len = a.Length;
        var sum = 0;
        var i = 0;
        if (len >= 8)
        {
            ref var aRef = ref MemoryMarshal.GetReference(a);
            ref var bRef = ref MemoryMarshal.GetReference(b);
            var acc = Vector128<int>.Zero;
            for (; i <= len - 8; i += 8)
            {
                var va = Sse41.ConvertToVector128Int16(Vector64.LoadUnsafe(ref aRef, (nuint)i).ToVector128Unsafe());
                var vb = Sse41.ConvertToVector128Int16(Vector64.LoadUnsafe(ref bRef, (nuint)i).ToVector128Unsafe());
                acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(va, vb));
            }

            sum = Vector128.Sum(acc);
        }

        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }

        return sum;
    }

    /// <summary>
    /// Maximal Marginal Relevance: picks <paramref name="take"/> candidates that are individually
    /// relevant but not near-copies of each other, which is what stops a recommendation page from
    /// being eight volumes of the same shelf.
    /// <para>
    /// Candidates are referred to by index into <paramref name="relevance"/>, which must already be
    /// normalized to [0,1] — MMR subtracts a similarity (also [0,1]) from it, so an unbounded score
    /// on one side would make <paramref name="lambda"/> mean nothing. <paramref name="lambda"/> is
    /// the diversity weight: 0 returns the plain relevance order (so it is a safe default — the
    /// feature is inert until somebody asks for it), 1 ignores relevance after the first pick.
    /// </para>
    /// <para>
    /// The running "how close is this to anything already picked" is carried forward rather than
    /// recomputed, so the cost is one similarity call per candidate per pick.
    /// </para>
    /// </summary>
    public static IReadOnlyList<int> SelectDiverse(
        IReadOnlyList<double> relevance, Func<int, int, double> similarity, int take, double lambda)
    {
        take = Math.Min(take, relevance.Count);
        if (take <= 0)
        {
            return [];
        }

        lambda = Math.Clamp(lambda, 0, 1);
        var sortedAlready = true;
        for (var i = 1; i < relevance.Count; i++)
        {
            if (relevance[i] > relevance[i - 1])
            {
                sortedAlready = false;
                break;
            }
        }

        List<int> order;
        if (sortedAlready)
        {
            if (lambda <= 0)
            {
                var fast = new List<int>(take);
                for (var i = 0; i < take; i++)
                {
                    fast.Add(i);
                }

                return fast;
            }

            order = new List<int>(relevance.Count);
            for (var i = 0; i < relevance.Count; i++)
            {
                order.Add(i);
            }
        }
        else
        {
            order = Enumerable.Range(0, relevance.Count).OrderByDescending(i => relevance[i]).ToList();
            if (lambda <= 0)
            {
                return order.Take(take).ToList();
            }
        }

        var picked = new List<int>(take) { order[0] };
        var remaining = order.Skip(1).ToList();
        var maxSimilarity = remaining.Select(c => similarity(c, picked[0])).ToList();

        while (picked.Count < take && remaining.Count > 0)
        {
            var best = 0;
            var bestValue = double.NegativeInfinity;
            for (var i = 0; i < remaining.Count; i++)
            {
                var value = ((1 - lambda) * relevance[remaining[i]]) - (lambda * maxSimilarity[i]);
                if (value > bestValue)
                {
                    bestValue = value;
                    best = i;
                }
            }

            var chosen = remaining[best];
            picked.Add(chosen);
            remaining.RemoveAt(best);
            maxSimilarity.RemoveAt(best);
            for (var i = 0; i < remaining.Count; i++)
            {
                maxSimilarity[i] = Math.Max(maxSimilarity[i], similarity(remaining[i], chosen));
            }
        }

        return picked;
    }

    /// <summary>Packs a float vector into little-endian bytes for BLOB storage.</summary>
    public static byte[] ToBlob(float[] vec) => MemoryMarshal.AsBytes(vec.AsSpan()).ToArray();

    /// <summary>Reads a float vector back from its BLOB form; null if the byte count isn't a whole number of floats.</summary>
    public static float[]? FromBlob(byte[] blob)
    {
        if (blob.Length == 0 || blob.Length % sizeof(float) != 0)
        {
            return null;
        }

        var vec = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, vec, 0, blob.Length);
        return vec;
    }

    /// <summary>Reads an int8-quantized vector back from its BLOB form.</summary>
    public static float[]? FromQuantizedBlob(byte[] blob, float scale)
    {
        if (blob.Length == 0 || scale <= 0 || float.IsNaN(scale) || float.IsInfinity(scale))
        {
            return null;
        }

        var vec = new float[blob.Length];
        for (var i = 0; i < blob.Length; i++)
        {
            vec[i] = (sbyte)blob[i] * scale;
        }

        return vec;
    }

    /// <summary>
    /// One candidate's channel values, before <see cref="HybridScore"/> collapses them into a
    /// number. Collected only when a caller asks for it, which in practice means
    /// <c>distribution/fit-weights.cs</c>: fitting the coefficients needs the terms unblended, and
    /// recomputing them outside the scorer would be a second copy of every channel.
    /// </summary>
    /// <param name="Avoid">
    /// The BLENDED avoid score, which is what the scorer subtracts.
    /// </param>
    /// <param name="AvoidTag">
    /// The contrastive tag half on its own, carried beside the blend so a fit can see which of the
    /// two halves a coefficient it likes is really following.
    /// </param>
    /// <param name="Percentile">
    /// Popularity percentile, 0 = most popular. Carried so a fit can see whether a coefficient it
    /// likes is really just fame, which is the failure every table in this codebase is read against.
    /// </param>
    /// <param name="Route">
    /// How the row entered the pool: 0 a text query pooled it, 1 the vote graph injected it, 2 co-read,
    /// 3 the taste vectors, 4 the EASE table.
    /// </param>
    /// <param name="PopularityRank">The stored global popularity rank, 0 when unknown.</param>
    /// <param name="Score">What <see cref="HybridScore"/> returned for the row.</param>
    public const byte AvailFeel = 1 << 0;
    public const byte AvailTaste = 1 << 1;
    public const byte AvailEase = 1 << 2;
    public const byte AvailCoRead = 1 << 3;
    public const byte AvailGraph = 1 << 4;

    public readonly record struct CandidateFeatures(
        long Id,
        double Semantic,
        double Genre,
        double Tag,
        double Author,
        double Quality,
        double Graph,
        double CoRead,
        double Taste,
        double Distinct,
        double Percentile,
        double Avoid,
        double AvoidTag = 0,
        double Ease = 0,
        int Route = 0,
        long PopularityRank = 0,
        double Score = 0,
        byte AvailabilityFlags = 0,
        int Year = 0,
        int Chapters = 0,
        byte TypeId = 0,
        byte StatusId = 0,
        double PageShareTerm = 0,
        double DemoteTerm = 0);

    /// <summary>
    /// Weights for the hybrid score. Semantic similarity leads; genre/tag/author/quality
    /// refine and keep it grounded; obscurity biases toward mainstream or hidden gems. Tunable.
    /// <para>
    /// <c>Tag</c> is 2.0, and <strong>it only means anything paired with
    /// <c>RecommenderTuning.TagCandidateNormPower</c></strong>, which is 0.75: damping the
    /// candidate norm roughly doubles a typical tag score, so this coefficient is a scale correction
    /// as much as a weight. Swept as a grid, 0.75/2.0 beat the undamped baseline by +0.0115 nDCG@40
    /// (95% [+0.0076, +0.0155]) while 0.75 with the weight left at 4.5 was indistinguishable and
    /// 0.5 with it left at 4.5 was worse. Change either one and re-sweep both; a value carried over
    /// from a different norm power is not a measurement of anything.
    /// </para>
    /// <para>
    /// The route here was 1.5 to 4.5 at norm power 1.0 (+0.0078, 95% [+0.0048, +0.0109]) and then
    /// back down once the norm was damped. The tag channel matters more than its coefficient
    /// suggests because premise lives in the tags (<c>Cohabitation</c>, <c>Arranged Marriage</c>)
    /// while the description embedding mostly carries tone and genre - though note that raising this
    /// alone does <em>not</em> buy premise specificity, since <see cref="TagMath.Score"/> scales
    /// signal and noise together. See <c>RecommenderTuning.TagProfileSharpening</c> for what failed.
    /// </para>
    /// <para>
    /// <c>Distinct</c> rewards a candidate one seed explains far better than the library as a whole
    /// does, measured as the gap between the best seed query's credit and the centroid's. It is the
    /// ranking half of what <c>RecommenderTuning.AttributionMargin</c> gates the label on: the margin
    /// decides which picks may say "feels like X", this decides how many such picks are on the page
    /// to begin with. Defaults to 0, which is the shipped behaviour of ranking without regard to
    /// whether any single seed stands behind a row. Its units follow
    /// <c>RecommenderTuning.QueryAttribution</c> - raw cosine difference under <c>RawCosine</c>,
    /// standard deviations once the channels are measured - so it has to be re-swept, not carried
    /// across, when that changes.
    /// </para>
    /// <para>
    /// It stays 0 against two fits that both asked for it. Both the pair-label and the reader-label
    /// regressions put a positive coefficient here, and paying it costs relevance: 0.3 measures
    /// neutral on held-out readers, 0.6 measures -0.0259, and franchise duplicates go 15% to 35%
    /// across that range. The fits are seeing something real and describing it wrong - a row only
    /// one seed explains is usually a row that seed already explained, which is a sequel.
    /// </para>
    /// <para>
    /// <c>Graph</c> and <c>CoRead</c> both default to 0 so every existing caller keeps its current
    /// behaviour: the two crowd channels are opt-in per call site, and <c>SemanticRecommender</c>
    /// is the only one that opts in (from <c>RecoGraphTuning.Weight</c> and
    /// <c>CoReadTuning.Weight</c>). It sets each one only when that graph actually returned
    /// evidence, so a missing artifact costs nothing.
    /// </para>
    /// </summary>
    public sealed record Weights(
        double Semantic = 3.0,
        double Genre = 1.0,
        double Tag = 2.0,
        double Author = 0.75,
        double Quality = 0.5,
        double Obscurity = 4.0,
        double Graph = 0.0,
        double CoRead = 0.0,
        double Distinct = 0.0,
        double Taste = 0.0,
        // 12, the `rel-p12` configuration: RecommenderTuning.AvoidNeutralize Relative,
        // AvoidBlend Product, AvoidRelativeMargin 1.0, AvoidFloor 0.45, AvoidTagMinSupport 2,
        // AvoidTagMargin 1.0. A large coefficient on a penalty that is almost always zero: the
        // Product blend fires only where a neutralized semantic score and a contrastive tag score
        // are both positive, which on a real page is a handful of rows. Measured at nDCG@40 +0.0003
        // [+0.0001, +0.0006] and median pick popularity 1,522 against the default's 1,448, the
        // first configuration in three phases inside that band. See distribution/history,
        // "v5.2: negative signals, neutralized", including what it does NOT do.
        double Avoid = 12.0,
        // The EASE item-item channel (Maki.Metadata.Ease). 0 takes EaseTuning.Weight. Either way it
        // only counts on a request its table returned evidence for, like Graph and CoRead.
        double Ease = 0.0,
        // The same when the table's factor model took part in the request.
        double EaseWithFactors = 0.0,
        // How much of the EASE score the factor model makes up. 0 takes EaseTuning.FactorShare.
        double FactorShare = 0.0,
        // The page-share weight when the factor model took part. 0 takes RecommenderTuning.CommonWeight.
        // Where it is set but no page-share table takes part, EaseWithFactors and FactorShare do not apply either.
        double CommonWithFactors = 0.0,
        // Per-surface override for RecommenderTuning.NormalizeEligibleChannels (null = use tuning).
        bool? NormalizeEligible = null)
    {
        /// <summary>Explicit weights for the single-seed series rail, isolated from personal-shelf tuning.</summary>
        public static Weights SeriesRail { get; } = new(NormalizeEligible: false);

        /// <summary>
        /// Wave 2 breadth-balanced personal-shelf blend (Genre 0.45, Tag 1.45, Author 0.60, Quality 0,
        /// Taste 2.30, eligible-only channel normalization). Explicit so the personal Recommended tab
        /// and series rail stay decoupled. Ease 8 is from v24: above it the page gains little and
        /// repeats more across readers. With the factor model it does not, so the weight doubles (v25).
        /// </summary>
        public static Weights PersonalShelf { get; } = new(
            Genre: 0.45,
            Tag: 1.45,
            Author: 0.60,
            Quality: 0.0,
            Taste: 2.30,
            Ease: 8.0,
            EaseWithFactors: 16.0,
            NormalizeEligible: true);

        /// <summary>
        /// Seeds the reader picked by hand: the default blend, with EaseTuning's own weight and factor
        /// share. A heavier page-share penalty costs agreement with what people call similar (v24).
        /// </summary>
        public static Weights ChosenSeeds { get; } = new();

        /// <summary>Recent activity and the weekly focus: rows the app seeds from what was read last (v24).</summary>
        public static Weights RecentRow { get; } = ChosenSeeds with
        {
            EaseWithFactors = EaseTuning.RowWeight,
            FactorShare = EaseTuning.RowFactorShare,
            CommonWithFactors = EaseTuning.RecentCommonWeight,
        };

        /// <summary>
        /// Side interests: <see cref="PersonalShelf"/> with a row's reader table settings. Without the
        /// factor model it keeps EaseTuning.Weight, because from 2 up the row shows too many famous
        /// titles (v24).
        /// </summary>
        public static Weights PersonalShelfRow { get; } = PersonalShelf with
        {
            Ease = 0.0,
            EaseWithFactors = EaseTuning.RowWeight,
            FactorShare = EaseTuning.RowFactorShare,
            CommonWithFactors = EaseTuning.SideCommonWeight,
        };
    }

    /// <summary>
    /// Combines the semantic cosine with the structured signals into a single rank score.
    /// <paramref name="cosine"/> is the seed↔candidate similarity; <paramref name="genreSum"/>
    /// is the summed seed-profile weight of the candidate's matched genres;
    /// <paramref name="tagScore"/> is the weighted-tag cosine ∈ [0,1] (<see cref="TagMath.Score"/>).
    /// <paramref name="obscuritySlider"/> ∈ [-1,1] (−1 mainstream … +1 hidden gems) times the
    /// candidate's popularity <paramref name="percentile"/> ∈ [0,1] (0 = most popular).
    /// <paramref name="graphScore"/> ∈ [0,1] is the co-recommendation evidence
    /// (<see cref="RecoGraph.RecoGraphScorer"/>); 0 means nobody ever paired this candidate with
    /// anything in the seed set, which is the common case and must cost the candidate nothing.
    /// <paramref name="tasteCosine"/> is the BEHAVIOURAL similarity: the cosine between the seed
    /// set's and the candidate's position in a space factorized out of real reading lists
    /// (<c>Maki.Metadata.Taste</c>). It is the only channel here that is neither what a series says
    /// about itself nor a lookup of pairs somebody was observed to share, which is why it reaches
    /// rows the crowd graphs are empty for. 0 means the artifact carries no vector for this row and
    /// must cost it nothing, exactly as with the two graph terms.
    /// <paramref name="coReadScore"/> ∈ [0,1] is the same for co-<em>reading</em>
    /// (<see cref="CoRead.CoReadScorer"/>) — what readers finished alongside the seeds rather than
    /// what they wrote recommendations about.
    /// <para>
    /// The two crowd terms are added, not combined or maxed. They answer different questions and
    /// disagree often: measured on the pilot matrix, only 27% of pairs covered by both graphs
    /// appear in both. Agreement is therefore genuine corroboration and worth paying for twice;
    /// folding them into one term would throw that away.
    /// </para>
    /// <paramref name="avoidScore"/> ∈ [0,1] is how much this candidate resembles the titles the
    /// reader said they wanted less of, and it is the only term here that SUBTRACTS. It is a
    /// separate channel rather than a negative seed weight because the seed queries are built from a
    /// weighted centroid: a negative weight there moves the centroid to a point on the sphere that
    /// stands for nothing, and every candidate is then scored against that point. 0 means no
    /// resemblance to anything avoided, which is the common case and must cost nothing.
    /// </summary>
    public static double HybridScore(
        double cosine, double genreSum, double tagScore, bool authorMatch, double rating0To100,
        double obscuritySlider, double percentile, Weights w,
        double graphScore = 0, double coReadScore = 0, double distinctiveness = 0,
        double tasteCosine = 0, double avoidScore = 0, double easeScore = 0) =>
        (w.Semantic * cosine)
        + (w.Taste * tasteCosine)
        + (w.Genre * genreSum)
        + (w.Tag * tagScore)
        + (authorMatch ? w.Author : 0)
        + (w.Quality * (rating0To100 / 100.0))
        + (w.CoRead * coReadScore)
        + (w.Obscurity * obscuritySlider * (percentile - 0.5))
        + (w.Graph * graphScore)
        + (w.Distinct * distinctiveness)
        - (w.Avoid * avoidScore)
        + (w.Ease * easeScore);
}
