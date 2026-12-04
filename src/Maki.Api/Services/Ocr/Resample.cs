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
    /// <summary>
    /// Resizes interleaved RGB directly into a normalized BGR CHW detection tensor without an
    /// intermediate RGB copy, preserving exact byte-rounded arithmetic.
    /// </summary>
    public static void ResizeToDetectionTensor(
        ReadOnlySpan<byte> source, int width, int height, int newWidth, int newHeight,
        Span<float> destination, ReadOnlySpan<float> mean, ReadOnlySpan<float> std, ResampleScratch scratch)
    {
        var maxWindow = Prepare(width, height, newWidth, newHeight, scratch);
        var rowStride = newWidth * 3;
        var acc = scratch.RentVerticalAcc(rowStride);
        var plane = newWidth * newHeight;
        var plane0 = destination.Slice(0, plane);
        var plane1 = destination.Slice(plane, plane);
        var plane2 = destination.Slice(plane * 2, plane);
        float mean0 = mean[0], mean1 = mean[1], mean2 = mean[2];
        float std0 = std[0], std1 = std[1], std2 = std[2];

        for (var y = 0; y < newHeight; y++)
        {
            AccumulateVerticalRow(source, width, newWidth, y, maxWindow, scratch, acc);
            var dstRowBase = y * newWidth;
            for (var x = 0; x < newWidth; x++)
            {
                var px = x * 3;
                var r = (byte)Math.Clamp(MathF.Round(acc[px]), 0, 255);
                var g = (byte)Math.Clamp(MathF.Round(acc[px + 1]), 0, 255);
                var b = (byte)Math.Clamp(MathF.Round(acc[px + 2]), 0, 255);
                var idx = dstRowBase + x;
                plane0[idx] = (b / 255f - mean0) / std0;
                plane1[idx] = (g / 255f - mean1) / std1;
                plane2[idx] = (r / 255f - mean2) / std2;
            }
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
        var maxWindow = Prepare(width, height, newWidth, newHeight, scratch);
        var rowStride = newWidth * 3;
        var acc = scratch.RentVerticalAcc(rowStride);
        var plane = newHeight * strideWidth;
        var plane0 = destination.Slice(0, plane);
        var plane1 = destination.Slice(plane, plane);
        var plane2 = destination.Slice(plane * 2, plane);

        for (var y = 0; y < newHeight; y++)
        {
            AccumulateVerticalRow(source, width, newWidth, y, maxWindow, scratch, acc);
            var dstRowBase = y * strideWidth;
            for (var x = 0; x < newWidth; x++)
            {
                var px = x * 3;
                var r = (byte)Math.Clamp(MathF.Round(acc[px]), 0, 255);
                var g = (byte)Math.Clamp(MathF.Round(acc[px + 1]), 0, 255);
                var b = (byte)Math.Clamp(MathF.Round(acc[px + 2]), 0, 255);
                var idx = dstRowBase + x;
                plane0[idx] = b / 127.5f - 1f;
                plane1[idx] = g / 127.5f - 1f;
                plane2[idx] = r / 127.5f - 1f;
            }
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

        var w0 = rowWeights[rowWOff];
        var src0 = rowRing.AsSpan((rowStart % maxWindow) * rowStride, rowStride);
        for (var i = 0; i < rowStride; i++)
        {
            acc[i] = src0[i] * w0;
        }

        for (var k = 1; k < rowCount; k++)
        {
            var wk = rowWeights[rowWOff + k];
            var srck = rowRing.AsSpan(((rowStart + k) % maxWindow) * rowStride, rowStride);
            for (var i = 0; i < rowStride; i++)
            {
                acc[i] += srck[i] * wk;
            }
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

        for (var k = 0; k < rowCount; k++)
        {
            var sy = rowStart + k;
            var slot = sy % maxWindow;
            if (slotRow[slot] == sy)
            {
                continue;
            }

            var srcRowBase = sy * srcWidth * 3;
            var dstRow = rowRing.AsSpan(slot * rowStride, rowStride);
            for (var x = 0; x < newWidth; x++)
            {
                var cStart = colStarts[x];
                var cCount = colCounts[x];
                var cOff = colOffsets[x];
                float r = 0, g = 0, b = 0;
                var srcAt = srcRowBase + cStart * 3;
                for (var j = 0; j < cCount; j++)
                {
                    var w = colWeights[cOff + j];
                    r += source[srcAt] * w;
                    g += source[srcAt + 1] * w;
                    b += source[srcAt + 2] * w;
                    srcAt += 3;
                }

                var to = x * 3;
                dstRow[to] = r;
                dstRow[to + 1] = g;
                dstRow[to + 2] = b;
            }

            slotRow[slot] = sy;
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
