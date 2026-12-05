using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Maki.Api.Services.Ocr;

/// <summary>
/// Bilinear resize of interleaved RGB the way Pillow's <c>Image.resize(BILINEAR)</c> does it: a
/// triangle filter whose support widens with the scale when shrinking, so a downscale averages
/// instead of skipping pixels. The OCR models were checked against Pillow's resampling.
/// <para>
/// Horizontally resampled source rows are computed on demand into a small sliding ring buffer so
/// even a tall tile never allocates a full intermediate <c>height * newWidth * 3</c> float buffer.
/// </para>
/// </summary>
internal static class Resample
{
    private static readonly float[] RecognitionLut = BuildRecognitionLut();

    private static float[] BuildRecognitionLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            lut[i] = i / 127.5f - 1f;
        }

        return lut;
    }

    /// <summary>
    /// Resizes interleaved RGB directly into a normalized BGR CHW detection tensor without an
    /// intermediate RGB copy, preserving exact byte-rounded arithmetic.
    /// </summary>
    public static void ResizeToDetectionTensor(
        ReadOnlySpan<byte> source, int width, int height, int newWidth, int newHeight,
        Span<float> destination, ReadOnlySpan<float> mean, ReadOnlySpan<float> std, ResampleScratch scratch)
    {
        ValidateBuffers(source.Length, width, height, newWidth, newHeight, newWidth, destination.Length);
        var maxWindow = Prepare(width, height, newWidth, newHeight, scratch);
        var rowStride = newWidth * 3;
        var acc = scratch.RentVerticalAcc(rowStride);
        var (lut0, lut1, lut2) = scratch.GetDetectionLuts(mean[0], mean[1], mean[2], std[0], std[1], std[2]);
        var plane = newWidth * newHeight;
        var plane0 = destination.Slice(0, plane);
        var plane1 = destination.Slice(plane, plane);
        var plane2 = destination.Slice(plane * 2, plane);

        for (var y = 0; y < newHeight; y++)
        {
            AccumulateVerticalRow(source, width, newWidth, y, maxWindow, scratch, acc);
            var dstRowBase = y * newWidth;
            WriteNormalizedBgrRow(
                acc, newWidth,
                plane0.Slice(dstRowBase, newWidth),
                plane1.Slice(dstRowBase, newWidth),
                plane2.Slice(dstRowBase, newWidth),
                lut0, lut1, lut2);
        }
    }

    /// <summary>
    /// Resizes a cropped interleaved RGB line directly into one batch item's BGR CHW slice
    /// (<c>3 * newHeight * strideWidth</c> floats), preserving exact byte-rounded arithmetic.
    /// Caller must zero any right-padding beyond <paramref name="newWidth"/>.
    /// </summary>
    public static void ResizeToRecognitionTensor(
        ReadOnlySpan<byte> source, int width, int height, int newWidth, int newHeight, int strideWidth,
        Span<float> destination, ResampleScratch scratch)
    {
        ValidateBuffers(source.Length, width, height, newWidth, newHeight, strideWidth, destination.Length);
        var maxWindow = Prepare(width, height, newWidth, newHeight, scratch);
        var rowStride = newWidth * 3;
        var acc = scratch.RentVerticalAcc(rowStride);
        var lut = RecognitionLut;
        var plane = newHeight * strideWidth;
        var plane0 = destination.Slice(0, plane);
        var plane1 = destination.Slice(plane, plane);
        var plane2 = destination.Slice(plane * 2, plane);

        for (var y = 0; y < newHeight; y++)
        {
            AccumulateVerticalRow(source, width, newWidth, y, maxWindow, scratch, acc);
            var dstRowBase = y * strideWidth;
            WriteNormalizedBgrRow(
                acc, newWidth,
                plane0.Slice(dstRowBase, newWidth),
                plane1.Slice(dstRowBase, newWidth),
                plane2.Slice(dstRowBase, newWidth),
                lut, lut, lut);
        }
    }

    private static void ValidateBuffers(
        int sourceLength, int width, int height, int newWidth, int newHeight, int strideWidth, int destinationLength)
    {
        if (width <= 0 || height <= 0 || newWidth <= 0 || newHeight <= 0 || strideWidth < newWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(width));
        }

        if (sourceLength < checked(width * height * 3))
        {
            throw new ArgumentException("Source buffer is smaller than width * height * 3.", nameof(sourceLength));
        }

        if (destinationLength < checked(3 * newHeight * strideWidth))
        {
            throw new ArgumentException("Destination buffer is smaller than 3 * newHeight * strideWidth.", nameof(destinationLength));
        }
    }

    private static void WriteNormalizedBgrRow(
        ReadOnlySpan<float> acc, int width,
        Span<float> bDst, Span<float> gDst, Span<float> rDst,
        float[] lutB, float[] lutG, float[] lutR)
    {
        ref var accRef = ref MemoryMarshal.GetReference(acc);
        ref var bRef = ref MemoryMarshal.GetReference(bDst);
        ref var gRef = ref MemoryMarshal.GetReference(gDst);
        ref var rRef = ref MemoryMarshal.GetReference(rDst);
        ref var lutBRef = ref MemoryMarshal.GetArrayDataReference(lutB);
        ref var lutGRef = ref MemoryMarshal.GetArrayDataReference(lutG);
        ref var lutRRef = ref MemoryMarshal.GetArrayDataReference(lutR);

        var x = 0;
        if (Avx.IsSupported && width >= 8)
        {
            var zero = Vector256<float>.Zero;
            var max = Vector256.Create(255f);
            Span<int> idx = stackalloc int[24];
            ref var idxRef = ref MemoryMarshal.GetReference(idx);
            var limit = width - 8;
            for (; x <= limit; x += 8)
            {
                var px = x * 3;
                var v0 = Avx.ConvertToVector256Int32(Vector256.Min(Vector256.Max(Vector256.LoadUnsafe(ref accRef, (nuint)px), zero), max));
                var v1 = Avx.ConvertToVector256Int32(Vector256.Min(Vector256.Max(Vector256.LoadUnsafe(ref accRef, (nuint)(px + 8)), zero), max));
                var v2 = Avx.ConvertToVector256Int32(Vector256.Min(Vector256.Max(Vector256.LoadUnsafe(ref accRef, (nuint)(px + 16)), zero), max));
                v0.StoreUnsafe(ref idxRef, 0);
                v1.StoreUnsafe(ref idxRef, 8);
                v2.StoreUnsafe(ref idxRef, 16);

                for (var i = 0; i < 8; i++)
                {
                    var o = i * 3;
                    var dx = x + i;
                    var r = Unsafe.Add(ref idxRef, o);
                    var g = Unsafe.Add(ref idxRef, o + 1);
                    var b = Unsafe.Add(ref idxRef, o + 2);
                    // acc holds weighted sums of finite bytes with finite normalized weights, so indices stay in [0, 255].
                    Debug.Assert((uint)r < 256u && (uint)g < 256u && (uint)b < 256u);
                    Unsafe.Add(ref rRef, dx) = Unsafe.Add(ref lutRRef, r);
                    Unsafe.Add(ref gRef, dx) = Unsafe.Add(ref lutGRef, g);
                    Unsafe.Add(ref bRef, dx) = Unsafe.Add(ref lutBRef, b);
                }
            }
        }
        else if ((Sse2.IsSupported || AdvSimd.IsSupported) && width >= 4)
        {
            var zero = Vector128<float>.Zero;
            var max = Vector128.Create(255f);
            Span<int> idx = stackalloc int[12];
            ref var idxRef = ref MemoryMarshal.GetReference(idx);
            var limit = width - 4;
            for (; x <= limit; x += 4)
            {
                var px = x * 3;
                var f0 = Vector128.Min(Vector128.Max(Vector128.LoadUnsafe(ref accRef, (nuint)px), zero), max);
                var f1 = Vector128.Min(Vector128.Max(Vector128.LoadUnsafe(ref accRef, (nuint)(px + 4)), zero), max);
                var f2 = Vector128.Min(Vector128.Max(Vector128.LoadUnsafe(ref accRef, (nuint)(px + 8)), zero), max);
                var v0 = Sse2.IsSupported ? Sse2.ConvertToVector128Int32(f0) : AdvSimd.ConvertToInt32RoundToEven(f0);
                var v1 = Sse2.IsSupported ? Sse2.ConvertToVector128Int32(f1) : AdvSimd.ConvertToInt32RoundToEven(f1);
                var v2 = Sse2.IsSupported ? Sse2.ConvertToVector128Int32(f2) : AdvSimd.ConvertToInt32RoundToEven(f2);
                v0.StoreUnsafe(ref idxRef, 0);
                v1.StoreUnsafe(ref idxRef, 4);
                v2.StoreUnsafe(ref idxRef, 8);

                for (var i = 0; i < 4; i++)
                {
                    var o = i * 3;
                    var dx = x + i;
                    Unsafe.Add(ref rRef, dx) = Unsafe.Add(ref lutRRef, Unsafe.Add(ref idxRef, o));
                    Unsafe.Add(ref gRef, dx) = Unsafe.Add(ref lutGRef, Unsafe.Add(ref idxRef, o + 1));
                    Unsafe.Add(ref bRef, dx) = Unsafe.Add(ref lutBRef, Unsafe.Add(ref idxRef, o + 2));
                }
            }
        }

        for (; x < width; x++)
        {
            var px = x * 3;
            var r = (int)Math.Clamp(MathF.Round(Unsafe.Add(ref accRef, px)), 0f, 255f);
            var g = (int)Math.Clamp(MathF.Round(Unsafe.Add(ref accRef, px + 1)), 0f, 255f);
            var b = (int)Math.Clamp(MathF.Round(Unsafe.Add(ref accRef, px + 2)), 0f, 255f);
            Unsafe.Add(ref bRef, x) = Unsafe.Add(ref lutBRef, b);
            Unsafe.Add(ref gRef, x) = Unsafe.Add(ref lutGRef, g);
            Unsafe.Add(ref rRef, x) = Unsafe.Add(ref lutRRef, r);
        }
    }

    private static void AccumulateVerticalRow(
        ReadOnlySpan<byte> source, int width, int newWidth, int y, int maxWindow,
        ResampleScratch scratch, Span<float> acc)
    {
        var rowStride = newWidth * 3;
        var rowStart = scratch.RowStarts[y];
        var rowCount = scratch.RowCounts[y];
        var rowWOff = scratch.RowOffsets[y];
        EnsureRows(source, width, newWidth, rowStart, rowCount, maxWindow, scratch);

        var rowRing = scratch.RowRing;
        var rowWeights = scratch.RowWeights;
        ref var accRef = ref MemoryMarshal.GetReference(acc);
        ref var ringRef = ref MemoryMarshal.GetArrayDataReference(rowRing);

        var slot = rowStart % maxWindow;
        var w0 = rowWeights[rowWOff];
        ScaleRow(ref Unsafe.Add(ref ringRef, slot * rowStride), ref accRef, rowStride, w0);

        for (var k = 1; k < rowCount; k++)
        {
            if (++slot == maxWindow)
            {
                slot = 0;
            }

            var wk = rowWeights[rowWOff + k];
            AccumulateRow(ref Unsafe.Add(ref ringRef, slot * rowStride), ref accRef, rowStride, wk);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ScaleRow(ref float src, ref float dst, int count, float weight)
    {
        var i = 0;
        if (Vector256.IsHardwareAccelerated && count >= 8)
        {
            var vw = Vector256.Create(weight);
            var limit32 = count - 32;
            for (; i <= limit32; i += 32)
            {
                (Vector256.LoadUnsafe(ref src, (nuint)i) * vw).StoreUnsafe(ref dst, (nuint)i);
                (Vector256.LoadUnsafe(ref src, (nuint)(i + 8)) * vw).StoreUnsafe(ref dst, (nuint)(i + 8));
                (Vector256.LoadUnsafe(ref src, (nuint)(i + 16)) * vw).StoreUnsafe(ref dst, (nuint)(i + 16));
                (Vector256.LoadUnsafe(ref src, (nuint)(i + 24)) * vw).StoreUnsafe(ref dst, (nuint)(i + 24));
            }

            var limit8 = count - 8;
            for (; i <= limit8; i += 8)
            {
                (Vector256.LoadUnsafe(ref src, (nuint)i) * vw).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated && count >= 4)
        {
            var vw = Vector128.Create(weight);
            var limit4 = count - 4;
            for (; i <= limit4; i += 4)
            {
                (Vector128.LoadUnsafe(ref src, (nuint)i) * vw).StoreUnsafe(ref dst, (nuint)i);
            }
        }

        for (; i < count; i++)
        {
            Unsafe.Add(ref dst, i) = Unsafe.Add(ref src, i) * weight;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AccumulateRow(ref float src, ref float dst, int count, float weight)
    {
        var i = 0;
        if (Vector256.IsHardwareAccelerated && count >= 8)
        {
            var vw = Vector256.Create(weight);
            var limit32 = count - 32;
            for (; i <= limit32; i += 32)
            {
                (Vector256.LoadUnsafe(ref dst, (nuint)i) + Vector256.LoadUnsafe(ref src, (nuint)i) * vw).StoreUnsafe(ref dst, (nuint)i);
                (Vector256.LoadUnsafe(ref dst, (nuint)(i + 8)) + Vector256.LoadUnsafe(ref src, (nuint)(i + 8)) * vw).StoreUnsafe(ref dst, (nuint)(i + 8));
                (Vector256.LoadUnsafe(ref dst, (nuint)(i + 16)) + Vector256.LoadUnsafe(ref src, (nuint)(i + 16)) * vw).StoreUnsafe(ref dst, (nuint)(i + 16));
                (Vector256.LoadUnsafe(ref dst, (nuint)(i + 24)) + Vector256.LoadUnsafe(ref src, (nuint)(i + 24)) * vw).StoreUnsafe(ref dst, (nuint)(i + 24));
            }

            var limit8 = count - 8;
            for (; i <= limit8; i += 8)
            {
                (Vector256.LoadUnsafe(ref dst, (nuint)i) + Vector256.LoadUnsafe(ref src, (nuint)i) * vw).StoreUnsafe(ref dst, (nuint)i);
            }
        }
        else if (Vector128.IsHardwareAccelerated && count >= 4)
        {
            var vw = Vector128.Create(weight);
            var limit4 = count - 4;
            for (; i <= limit4; i += 4)
            {
                (Vector128.LoadUnsafe(ref dst, (nuint)i) + Vector128.LoadUnsafe(ref src, (nuint)i) * vw).StoreUnsafe(ref dst, (nuint)i);
            }
        }

        for (; i < count; i++)
        {
            Unsafe.Add(ref dst, i) += Unsafe.Add(ref src, i) * weight;
        }
    }

    private static int Prepare(int width, int height, int newWidth, int newHeight, ResampleScratch scratch)
    {
        BuildCoefficients(width, newWidth, ref scratch.ColStarts, ref scratch.ColCounts, ref scratch.ColOffsets, ref scratch.ColWeights);
        var maxWindow = BuildCoefficients(height, newHeight, ref scratch.RowStarts, ref scratch.RowCounts, ref scratch.RowOffsets, ref scratch.RowWeights);
        scratch.PrepareRing(maxWindow, newWidth * 3);
        return maxWindow;
    }

    private static void EnsureRows(
        ReadOnlySpan<byte> source, int srcWidth, int newWidth,
        int rowStart, int rowCount, int maxWindow, ResampleScratch scratch)
    {
        var rowStride = newWidth * 3;
        var slotRow = scratch.SlotRow;
        var rowRing = scratch.RowRing;
        var colStarts = scratch.ColStarts;
        var colCounts = scratch.ColCounts;
        var colOffsets = scratch.ColOffsets;
        var colWeights = scratch.ColWeights;

        ref var srcBaseRef = ref MemoryMarshal.GetReference(source);
        ref var ringBaseRef = ref MemoryMarshal.GetArrayDataReference(rowRing);
        ref var startsRef = ref MemoryMarshal.GetArrayDataReference(colStarts);
        ref var countsRef = ref MemoryMarshal.GetArrayDataReference(colCounts);
        ref var offsetsRef = ref MemoryMarshal.GetArrayDataReference(colOffsets);
        ref var weightsRef = ref MemoryMarshal.GetArrayDataReference(colWeights);

        var srcRowStride = srcWidth * 3;
        var slot = rowStart % maxWindow;
        for (var k = 0; k < rowCount; k++)
        {
            var sy = rowStart + k;
            if (slotRow[slot] != sy)
            {
                ref var srcRowRef = ref Unsafe.Add(ref srcBaseRef, sy * srcRowStride);
                ref var dstRowRef = ref Unsafe.Add(ref ringBaseRef, slot * rowStride);
                for (var x = 0; x < newWidth; x++)
                {
                    var cStart = Unsafe.Add(ref startsRef, x);
                    var cCount = Unsafe.Add(ref countsRef, x);
                    var cOff = Unsafe.Add(ref offsetsRef, x);
                    ref var srcAt = ref Unsafe.Add(ref srcRowRef, cStart * 3);
                    ref var wAt = ref Unsafe.Add(ref weightsRef, cOff);
                    float r, g, b;
                    if (cCount == 2)
                    {
                        var w0 = wAt;
                        var w1 = Unsafe.Add(ref wAt, 1);
                        r = srcAt * w0 + Unsafe.Add(ref srcAt, 3) * w1;
                        g = Unsafe.Add(ref srcAt, 1) * w0 + Unsafe.Add(ref srcAt, 4) * w1;
                        b = Unsafe.Add(ref srcAt, 2) * w0 + Unsafe.Add(ref srcAt, 5) * w1;
                    }
                    else
                    {
                        r = 0;
                        g = 0;
                        b = 0;
                        for (var j = 0; j < cCount; j++)
                        {
                            var w = Unsafe.Add(ref wAt, j);
                            var sOff = j * 3;
                            r += Unsafe.Add(ref srcAt, sOff) * w;
                            g += Unsafe.Add(ref srcAt, sOff + 1) * w;
                            b += Unsafe.Add(ref srcAt, sOff + 2) * w;
                        }
                    }

                    var to = x * 3;
                    Unsafe.Add(ref dstRowRef, to) = r;
                    Unsafe.Add(ref dstRowRef, to + 1) = g;
                    Unsafe.Add(ref dstRowRef, to + 2) = b;
                }

                slotRow[slot] = sy;
            }

            if (++slot == maxWindow)
            {
                slot = 0;
            }
        }
    }

    private static int BuildCoefficients(
        int size, int newSize,
        ref int[] starts, ref int[] counts, ref int[] offsets, ref float[] weights)
    {
        EnsureCapacity(ref starts, newSize);
        EnsureCapacity(ref counts, newSize);
        EnsureCapacity(ref offsets, newSize);

        var scale = (double)size / newSize;
        var filterScale = Math.Max(scale, 1.0);
        var support = filterScale;
        var estimatedWeights = (int)Math.Min((long)newSize * Math.Max(2L, (long)Math.Ceiling(2.0 * support) + 2L), 1 << 24);
        if (weights.Length < estimatedWeights)
        {
            weights = new float[estimatedWeights];
        }

        var writePos = 0;
        var maxCount = 1;

        for (var i = 0; i < newSize; i++)
        {
            var centre = (i + 0.5) * scale;
            var start = Math.Max((int)(centre - support + 0.5), 0);
            var end = Math.Min((int)(centre + support + 0.5), size);
            var span = end - start;
            var count = Math.Max(1, span);
            if (writePos + count > weights.Length)
            {
                Array.Resize(ref weights, Math.Max(writePos + count, weights.Length * 2));
            }

            double total = 0;
            for (var k = 0; k < span; k++)
            {
                var distance = Math.Abs((start + k - centre + 0.5) / filterScale);
                var weight = distance < 1 ? 1 - distance : 0;
                weights[writePos + k] = (float)weight;
                total += weight;
            }

            if (total > 0)
            {
                for (var k = 0; k < count; k++)
                {
                    weights[writePos + k] = (float)(weights[writePos + k] / total);
                }
            }
            else
            {
                start = Math.Min(start, size - 1);
                count = 1;
                weights[writePos] = 1f;
            }

            starts[i] = start;
            counts[i] = count;
            offsets[i] = writePos;
            writePos += count;
            if (count > maxCount)
            {
                maxCount = count;
            }
        }

        return maxCount;
    }

    private static void EnsureCapacity<T>(ref T[] array, int required)
    {
        if (array.Length < required)
        {
            var next = Math.Max(required, array.Length == 0 ? 64 : array.Length * 2);
            array = new T[next];
        }
    }
}

/// <summary>Reusable scratch buffers for <see cref="Resample"/>, owned behind <see cref="PageTextReader"/>'s gate.</summary>
internal sealed class ResampleScratch
{
    private const int MaxRetainedRingFloats = 256 * 1024;
    private const int MaxRetainedWeights = 64 * 1024;
    private const int MaxRetainedAxisEntries = 8192;

    public int[] ColStarts = [];
    public int[] ColCounts = [];
    public int[] ColOffsets = [];
    public float[] ColWeights = [];
    public int[] RowStarts = [];
    public int[] RowCounts = [];
    public int[] RowOffsets = [];
    public float[] RowWeights = [];
    public float[] RowRing = [];
    public int[] SlotRow = [];
    private float[] _verticalAcc = [];
    private float[]? _detLut0;
    private float[]? _detLut1;
    private float[]? _detLut2;
    private (float M0, float M1, float M2, float S0, float S1, float S2) _detLutParams;

    public (float[] Lut0, float[] Lut1, float[] Lut2) GetDetectionLuts(
        float m0, float m1, float m2, float s0, float s1, float s2)
    {
        var key = (m0, m1, m2, s0, s1, s2);
        if (_detLut0 is null || _detLut1 is null || _detLut2 is null || _detLutParams != key)
        {
            _detLut0 ??= new float[256];
            _detLut1 ??= new float[256];
            _detLut2 ??= new float[256];
            for (var i = 0; i < 256; i++)
            {
                var v = i / 255f;
                _detLut0[i] = (v - m0) / s0;
                _detLut1[i] = (v - m1) / s1;
                _detLut2[i] = (v - m2) / s2;
            }

            _detLutParams = key;
        }

        return (_detLut0, _detLut1, _detLut2);
    }

    public Span<float> RentVerticalAcc(int rowStride)
    {
        if (_verticalAcc.Length < rowStride)
        {
            _verticalAcc = new float[rowStride];
        }

        return _verticalAcc.AsSpan(0, rowStride);
    }

    public void PrepareRing(int maxWindow, int rowStride)
    {
        var neededFloats = checked(maxWindow * rowStride);
        if (RowRing.Length < neededFloats)
        {
            RowRing = new float[neededFloats];
        }

        if (SlotRow.Length < maxWindow)
        {
            SlotRow = new int[maxWindow];
        }

        SlotRow.AsSpan(0, maxWindow).Fill(-1);
    }

    public void TrimOversized()
    {
        if (RowRing.Length > MaxRetainedRingFloats) RowRing = [];
        if (_verticalAcc.Length > MaxRetainedAxisEntries * 3) _verticalAcc = [];
        if (ColWeights.Length > MaxRetainedWeights) ColWeights = [];
        if (RowWeights.Length > MaxRetainedWeights) RowWeights = [];
        if (ColStarts.Length > MaxRetainedAxisEntries)
        {
            ColStarts = [];
            ColCounts = [];
            ColOffsets = [];
        }

        if (RowStarts.Length > MaxRetainedAxisEntries)
        {
            RowStarts = [];
            RowCounts = [];
            RowOffsets = [];
        }
    }
}
