using System.Buffers;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Maki.Metadata.Embedding;

public static class EmbeddingMath
{
    public static void NormalizeInPlace(float[] vec)
    {
        var norm = MathF.Sqrt(TensorPrimitives.Dot(vec, vec));
        if (norm <= 1e-8f) return;
        for (var i = 0; i < vec.Length; i++) vec[i] /= norm;
    }

    public static float Cosine(float[] a, float[] b) =>
        a.Length == b.Length ? TensorPrimitives.Dot(a, b) : 0f;

    internal static float DotFloatSbyte(ReadOnlySpan<float> query, ReadOnlySpan<sbyte> quantized, float scale)
    {
        if (query.Length != quantized.Length) return 0f;
        if (query.Length == 0) return 0f;
        float[]? rented = null;
        Span<float> scratch = query.Length <= 1024
            ? stackalloc float[query.Length]
            : (rented = ArrayPool<float>.Shared.Rent(query.Length)).AsSpan(0, query.Length);
        try
        {
            for (var i = 0; i < quantized.Length; i++) scratch[i] = quantized[i] * scale;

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

    public static float[]? Mean(IReadOnlyList<float[]> vectors)
    {
        if (vectors.Count == 0) return null;
        var dim = vectors[0].Length;
        var sum = new float[dim];
        foreach (var v in vectors)
        {
            if (v.Length != dim) continue;
            TensorPrimitives.Add(sum, v, sum);
        }

        NormalizeInPlace(sum);
        return sum;
    }

    public static float[]? WeightedMean(IReadOnlyList<(float[] Vec, double Weight)> weighted)
    {
        if (weighted.Count == 0) return null;
        var dim = weighted[0].Vec.Length;
        var sum = new float[dim];
        var contributed = false;
        foreach (var (v, weight) in weighted)
        {
            if (v.Length != dim || weight <= 0) continue;
            for (var i = 0; i < dim; i++) sum[i] += v[i] * (float)weight;

            contributed = true;
        }

        if (!contributed) return null;
        NormalizeInPlace(sum);
        return sum;
    }

    public static float Quantize(ReadOnlySpan<float> vec, Span<sbyte> dest)
    {
        var max = MathF.Abs(TensorPrimitives.MaxMagnitude(vec));
        if (max <= 1e-8f)
        {
            dest[..vec.Length].Clear();
            return 0f;
        }

        var scale = max / 127f;
        for (var i = 0; i < vec.Length; i++) dest[i] = (sbyte)Math.Clamp((int)MathF.Round(vec[i] / scale), -127, 127);

        return scale;
    }

    public static float QuantizedDot(
        ReadOnlySpan<sbyte> query, float queryScale, ReadOnlySpan<sbyte> row, float rowScale) =>
        query.Length == row.Length ? IntegerDot(query, row) * queryScale * rowScale : 0f;

    public static sbyte[] QuantizeQuery(ReadOnlySpan<float> query, out float scale)
    {
        var packed = new sbyte[query.Length];
        scale = Quantize(query, packed);
        return packed;
    }

    public const int PackedLevels = 7;
    public const int PackMinimumDimensions = 256;
    public static bool ShouldPack(int dimensions) => dimensions >= PackMinimumDimensions;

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

        for (; i < len; i++) dst[i] = src[i];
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

        for (; i < len; i++) dst[i] = src[i];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotShort(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        var len = a.Length;
        if (len != b.Length || len == 0) return 0;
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
        else if (Sse2.IsSupported && len >= 8) return IntegerDotShortSse2(a, b);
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

        for (; i < len; i++) sum += a[i] * b[i];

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

        for (; i < len; i++) sum += a[i] * b[i];

        return sum;
    }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static float QuantizedDotShortSbyte(
        ReadOnlySpan<short> wideQuery, float queryScale, ReadOnlySpan<sbyte> row, float rowScale) =>
        wideQuery.Length == row.Length ? IntegerDotShortSbyte(wideQuery, row) * queryScale * rowScale : 0f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int IntegerDotShortSbyte(ReadOnlySpan<short> wideQuery, ReadOnlySpan<sbyte> row)
    {
        var len = wideQuery.Length;
        if (len != row.Length || len == 0) return 0;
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
        else if (Sse41.IsSupported && len >= 8) return IntegerDotShortSbyteSse41(wideQuery, row);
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

        for (; i < len; i++) sum += wideQuery[i] * row[i];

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

        for (; i < len; i++) sum += wideQuery[i] * row[i];

        return sum;
    }

    internal static int IntegerDot(ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b)
    {
        var len = a.Length;
        if (len == 0) return 0;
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
        else if (Sse41.IsSupported && len >= 8) return IntegerDotSse41(a, b);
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

        for (; i < len; i++) sum += a[i] * b[i];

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

        for (; i < len; i++) sum += a[i] * b[i];

        return sum;
    }

    public static IReadOnlyList<int> SelectDiverse(
        IReadOnlyList<double> relevance, Func<int, int, double> similarity, int take, double lambda)
    {
        take = Math.Min(take, relevance.Count);
        if (take <= 0) return [];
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
                for (var i = 0; i < take; i++) fast.Add(i);

                return fast;
            }

            order = new List<int>(relevance.Count);
            for (var i = 0; i < relevance.Count; i++) order.Add(i);
        }
        else
        {
            order = Enumerable.Range(0, relevance.Count).OrderByDescending(i => relevance[i]).ToList();
            if (lambda <= 0) return order.Take(take).ToList();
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
                maxSimilarity[i] = Math.Max(maxSimilarity[i], similarity(remaining[i], chosen));
        }

        return picked;
    }

    public static byte[] ToBlob(float[] vec) => MemoryMarshal.AsBytes(vec.AsSpan()).ToArray();

    public static float[]? FromBlob(byte[] blob)
    {
        if (blob.Length == 0 || blob.Length % sizeof(float) != 0) return null;
        var vec = new float[blob.Length / sizeof(float)];
        Buffer.BlockCopy(blob, 0, vec, 0, blob.Length);
        return vec;
    }

    public static float[]? FromQuantizedBlob(byte[] blob, float scale)
    {
        if (blob.Length == 0 || scale <= 0 || float.IsNaN(scale) || float.IsInfinity(scale)) return null;
        var vec = new float[blob.Length];
        for (var i = 0; i < blob.Length; i++) vec[i] = (sbyte)blob[i] * scale;

        return vec;
    }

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
        double Score = 0);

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
        // The EASE item-item channel (Maki.Metadata.Ease). Set from EaseTuning.Weight only when its
        // table returned evidence, like Graph and CoRead, so it is 0 here and 4 on a request that has it.
        double Ease = 0.0);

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
