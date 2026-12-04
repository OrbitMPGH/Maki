using System.Runtime.InteropServices;

namespace Maki.Core.Images.Upscaling;

public static class UpscalePixels
{
    private const int MaxSamples = 1 << 16;
    private const int ColourSpread = 16;
    private const int MaxMeanSpread = 6;
    private const int TintSpread = 8;
    private const int TintShare = 500;
    private const int TintLean = 6;

    /// <summary>
    /// True when interleaved 8-bit RGB is grey. Up to 65536 pixels are sampled, one at a jittered
    /// position in each equal run so the samples cannot line up with columns. The page is colour when
    /// more than 1 in 2000 samples has a channel spread (max minus min) over 16, so a small saturated
    /// title still counts, or when the mean spread is over 6, so an even tint such as sepia counts too.
    /// It is also colour when at least 1 in 500 samples away from black and white has a spread of 8 or
    /// more and those samples lean the same way, 6 levels or more on average: a webtoon slice whose only
    /// colour is dark brown hair. JPEG noise on a grey scan has no common direction and averages out.
    /// </summary>
    public static bool IsGreyscale(ReadOnlySpan<byte> rgb)
    {
        var pixels = rgb.Length / 3;
        if (pixels == 0)
        {
            return true;
        }

        var step = Math.Max(1, pixels / MaxSamples);
        var samples = (pixels + step - 1) / step;
        var allowed = samples / 2000;
        var colour = 0;
        long spreadSum = 0;
        var tinted = 0;
        long leanRed = 0, leanBlue = 0;
        var jitter = 0x9E3779B9u;
        for (var start = 0; start < pixels; start += step)
        {
            jitter ^= jitter << 13;
            jitter ^= jitter >> 17;
            jitter ^= jitter << 5;
            var p = Math.Min(pixels - 1, start + (int)(jitter % (uint)step));
            int r = rgb[p * 3], g = rgb[p * 3 + 1], b = rgb[p * 3 + 2];
            var spread = Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));
            spreadSum += spread;
            if (spread > ColourSpread && ++colour > allowed)
            {
                return false;
            }

            if (spread >= TintSpread)
            {
                var l = Luma(r, g, b);
                if (l is >= 16 and <= 240)
                {
                    tinted++;
                    leanRed += r - l;
                    leanBlue += b - l;
                }
            }
        }

        if (spreadSum > (long)samples * MaxMeanSpread)
        {
            return false;
        }

        return tinted < Math.Max(1, samples / TintShare)
            || Math.Sqrt((double)leanRed * leanRed + (double)leanBlue * leanBlue) < (double)TintLean * tinted;
    }

    internal const int SmoothReach = 2;    // taps each side: a 5 x 5 grid
    internal const int SmoothStep = 2;     // source px between taps, so the grid spans an 8 px JPEG block
    private const double SmoothSpace = 4;  // source px
    private const double SmoothLuma = 4;   // luma levels
    private const double SmoothChroma = 3; // Cb/Cr levels
    private const int ChromaQuantum = 4;   // stored Cb/Cr steps per level
    private const int ChromaBins = 4;      // LUT bins per squared Cb/Cr level
    private const int SmoothBandRows = 32;
    private static readonly float[] SmoothChromaWeights = Enumerable.Range(0, (int)(9 * 2 * SmoothChroma * SmoothChroma) * ChromaBins)
        .Select(i => (float)Math.Exp(-(double)i / ChromaBins / (2 * SmoothChroma * SmoothChroma))).ToArray();

    /// <summary>Distance weight times luma weight, by tap and by luma difference.</summary>
    private static readonly float[] SmoothTapWeights = Enumerable.Range(0, (2 * SmoothReach + 1) * (2 * SmoothReach + 1) * 256)
        .Select(i =>
        {
            var tap = i / 256;
            var dy = (tap / (2 * SmoothReach + 1) - SmoothReach) * SmoothStep;
            var dx = (tap % (2 * SmoothReach + 1) - SmoothReach) * SmoothStep;
            var dl = i % 256;
            return (float)Math.Exp(-(dx * dx + dy * dy) / (2 * SmoothSpace * SmoothSpace) - dl * dl / (2 * SmoothLuma * SmoothLuma));
        }).ToArray();

    /// <summary>
    /// Keeps the brightness (Rec. 601 luma) of interleaved RGB <paramref name="output"/> and takes its
    /// colour from <paramref name="source"/>, the original page, whose size times a whole scale is the
    /// output's. The models tint flat screentone; with this a grey page comes out exactly grey and a
    /// colour page keeps its colour.
    ///
    /// <para>
    /// The source's colour is smoothed on the way, at the source's own size: each pixel takes a mean of
    /// its neighbours' colour, weighted by distance, by how close their brightness is in the model output
    /// (shrunk to the source's size) and by how close their colour already is. A JPEG's 8 px blocks each
    /// carry their own slight tint, which the grain hides in the source; once a model removes the grain
    /// they show as boxes, worst in dark fills on an OLED. Block steps are small and average out, while
    /// colour edges and line edges are large steps and stay. The colour is then sampled up bilinearly.
    /// </para>
    /// </summary>
    public static unsafe void TakeColourFrom(byte[] output, int width, int height, byte[] source, int sourceWidth, int sourceHeight,
        int threads)
    {
        fixed (byte* ptr = output)
        {
            TakeColourFrom((IntPtr)ptr, output.Length, width, height, source, sourceWidth, sourceHeight, threads);
        }
    }

    public static unsafe void TakeColourFrom(IntPtr output, long outputLength, int width, int height, byte[] source, int sourceWidth,
        int sourceHeight, int threads)
    {
        fixed (byte* srcPtr = source)
        {
            TakeColourFrom(output, outputLength, width, height, (IntPtr)srcPtr, source.Length, sourceWidth, sourceHeight, threads);
        }
    }

    public static unsafe void TakeColourFrom(IntPtr output, long outputLength, int width, int height, IntPtr source, long sourceLength,
        int sourceWidth, int sourceHeight, int threads)
    {
        var scale = sourceWidth > 0 ? width / sourceWidth : 0;
        if (scale < 1 || width != sourceWidth * scale || height != sourceHeight * scale
            || outputLength < (long)width * height * 3 || sourceLength != (long)sourceWidth * sourceHeight * 3)
        {
            throw new ArgumentException("The output must be the source's size times a whole scale.", nameof(source));
        }

        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        var guideLength = sourceWidth * sourceHeight;
        var guidePtr = Marshal.AllocHGlobal(guideLength);
        try
        {
            Parallel.For(0, sourceHeight, options, y =>
            {
                var outBase = (byte*)output;
                var gBase = (byte*)guidePtr;
                for (var x = 0; x < sourceWidth; x++)
                {
                    var sum = 0;
                    for (var dy = 0; dy < scale; dy++)
                    {
                        var o = ((long)(y * scale + dy) * width + x * scale) * 3;
                        for (var dx = 0; dx < scale; dx++, o += 3)
                        {
                            sum += Luma(outBase[o], outBase[o + 1], outBase[o + 2]);
                        }
                    }

                    gBase[y * sourceWidth + x] = (byte)((sum + scale * scale / 2) / (scale * scale));
                }
            });

            var reach = SmoothReach * SmoothStep;
            var count = (sourceHeight + SmoothBandRows - 1) / SmoothBandRows;
            var starts = new int[count + 1];
            for (int band = 1, y = 0; band <= count; band++)
            {
                while (y < height && (int)SourceY(y, scale, sourceHeight) < Math.Min(sourceHeight, band * SmoothBandRows))
                {
                    y++;
                }

                starts[band] = y;
            }

            var chromaLen = (SmoothBandRows + 1 + 2 * reach) * sourceWidth * 2;
            var smoothLen = (SmoothBandRows + 1) * sourceWidth * 2;
            Parallel.For(0, count, options,
                () =>
                {
                    var chromaPtr = Marshal.AllocHGlobal((nint)(chromaLen * sizeof(short)));
                    try
                    {
                        var smoothPtr = Marshal.AllocHGlobal((nint)(smoothLen * sizeof(float)));
                        return (Chroma: chromaPtr, Smooth: smoothPtr);
                    }
                    catch
                    {
                        Marshal.FreeHGlobal(chromaPtr);
                        throw;
                    }
                },
                (band, _, buffers) =>
                {
                    var top = band * SmoothBandRows;
                    var last = Math.Min(sourceHeight - 1, top + SmoothBandRows);
                    var chromaTop = Math.Max(0, top - reach);
                    var sourceSpan = new ReadOnlySpan<byte>((void*)source, (int)sourceLength);
                    var chromaSpan = new Span<short>((void*)buffers.Chroma, chromaLen);
                    var smoothSpan = new Span<float>((void*)buffers.Smooth, smoothLen);
                    for (var y = chromaTop; y < Math.Min(sourceHeight, last + reach + 1); y++)
                    {
                        ChromaRow(sourceSpan, chromaSpan, sourceWidth, y, chromaTop);
                    }

                    var guideSpan = new ReadOnlySpan<byte>((void*)guidePtr, guideLength);
                    SmoothRows(chromaSpan, chromaTop, guideSpan, smoothSpan, top, sourceWidth, sourceHeight, top, last + 1);
                    var rowBytes = width * 3;
                    for (var y = starts[band]; y < starts[band + 1]; y++)
                    {
                        var row = new Span<byte>((byte*)output + (long)y * rowBytes, rowBytes);
                        ColourRow(row, width, smoothSpan, top, sourceWidth, sourceHeight, scale, y);
                    }

                    return buffers;
                },
                buffers =>
                {
                    Marshal.FreeHGlobal(buffers.Chroma);
                    Marshal.FreeHGlobal(buffers.Smooth);
                });
        }
        finally
        {
            Marshal.FreeHGlobal(guidePtr);
        }
    }

    internal static void ChromaRow(byte[] source, short[] chroma, int width, int y, int chromaTop) =>
        ChromaRow(source.AsSpan(), chroma.AsSpan(), width, y, chromaTop);

    internal static void ChromaRow(ReadOnlySpan<byte> source, Span<short> chroma, int width, int y, int chromaTop)
    {
        for (var x = 0; x < width; x++)
        {
            var p = y * width + x;
            var c = ((y - chromaTop) * width + x) * 2;
            int r = source[p * 3], g = source[p * 3 + 1], b = source[p * 3 + 2];
            var l = Luma(r, g, b);
            chroma[c] = (short)MathF.Round(0.564f * (b - l) * ChromaQuantum);
            chroma[c + 1] = (short)MathF.Round(0.713f * (r - l) * ChromaQuantum);
        }
    }

    /// <summary>
    /// Smooths source rows <paramref name="from"/> up to <paramref name="end"/>. Chroma rows are held from
    /// <paramref name="chromaTop"/>, smoothed rows from <paramref name="smoothTop"/>; the guide is the whole page.
    /// </summary>
    internal static unsafe void SmoothRows(ReadOnlySpan<short> chroma, int chromaTop, ReadOnlySpan<byte> guide, Span<float> smooth, int smoothTop, int width,
        int height, int from, int end)
    {
        if (SmoothReach != 2 || SmoothStep != 2)
        {
            throw new InvalidOperationException("SmoothRows expects SmoothReach == 2 and SmoothStep == 2.");
        }

        const int side = 2 * SmoothReach + 1;
        const int reach = SmoothReach * SmoothStep;
        var chromaWLen = SmoothChromaWeights.Length;
        var binShift = (int)Math.Log2(ChromaQuantum * ChromaQuantum / ChromaBins);
        var chromaBase = chromaTop * width;
        Span<int> rows = stackalloc int[side];
        Span<int> cols = stackalloc int[side];

        fixed (short* pChroma = chroma)
        fixed (byte* pGuide = guide)
        fixed (float* pSmooth = smooth)
        fixed (float* pTapW = SmoothTapWeights)
        fixed (float* pChromaW = SmoothChromaWeights)
        {
            var interiorStart = Math.Min(reach, width);
            var interiorEnd = Math.Max(interiorStart, width - reach);

            for (var y = from; y < end; y++)
            {
                for (var t = 0; t < side; t++)
                {
                    rows[t] = Math.Clamp(y + (t - SmoothReach) * SmoothStep, 0, height - 1) * width;
                }

                var rowOff = y * width;
                var smoothRow = pSmooth + (y - smoothTop) * width * 2;
                var r0 = rows[0];
                var r1 = rows[1];
                var r2 = rows[2];
                var r3 = rows[3];
                var r4 = rows[4];

                // Left border (clamped x)
                for (var x = 0; x < interiorStart; x++)
                {
                    SmoothBorderPixel(x, rowOff, chromaBase, width, binShift, chromaWLen, rows, cols,
                        pChroma, pGuide, pTapW, pChromaW, smoothRow);
                }

                // Interior (no x clamping needed: x - 4 .. x + 4 are all in [0, width))
                var gRow0 = pGuide + r0;
                var gRow1 = pGuide + r1;
                var gRow2 = pGuide + r2;
                var gRow3 = pGuide + r3;
                var gRow4 = pGuide + r4;
                var cRow0 = pChroma + (r0 - chromaBase) * 2;
                var cRow1 = pChroma + (r1 - chromaBase) * 2;
                var cRow2 = pChroma + (r2 - chromaBase) * 2;
                var cRow3 = pChroma + (r3 - chromaBase) * 2;
                var cRow4 = pChroma + (r4 - chromaBase) * 2;
                var gCenterRow = pGuide + rowOff;
                var cCenterRow = pChroma + (rowOff - chromaBase) * 2;

                for (var x = interiorStart; x < interiorEnd; x++)
                {
                    int cb0 = cCenterRow[x * 2], cr0 = cCenterRow[x * 2 + 1], y0 = gCenterRow[x];
                    float sumCb = 0, sumCr = 0, sumW = 0;
                    AccumulateRow5(gRow0, cRow0, x, y0, cb0, cr0, binShift, chromaWLen, pTapW, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow1, cRow1, x, y0, cb0, cr0, binShift, chromaWLen, pTapW + 5 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow2, cRow2, x, y0, cb0, cr0, binShift, chromaWLen, pTapW + 10 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow3, cRow3, x, y0, cb0, cr0, binShift, chromaWLen, pTapW + 15 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow4, cRow4, x, y0, cb0, cr0, binShift, chromaWLen, pTapW + 20 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);

                    smoothRow[x * 2] = sumCb / sumW / (ChromaQuantum * 0.564f);
                    smoothRow[x * 2 + 1] = sumCr / sumW / (ChromaQuantum * 0.713f);
                }

                // Right border (clamped x)
                for (var x = interiorEnd; x < width; x++)
                {
                    SmoothBorderPixel(x, rowOff, chromaBase, width, binShift, chromaWLen, rows, cols,
                        pChroma, pGuide, pTapW, pChromaW, smoothRow);
                }
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static unsafe void AccumulateRow5(
        byte* gRow, short* cRow, int x, int y0, int cb0, int cr0, int binShift, int chromaWLen,
        float* tapRow, float* pChromaW, ref float sumCb, ref float sumCr, ref float sumW)
    {
        for (var tx = 0; tx < 5; tx++)
        {
            var nx = x + (tx - 2) * 2;
            var c = nx * 2;
            int cb = cRow[c], cr = cRow[c + 1];
            var dcb = cb - cb0;
            var dcr = cr - cr0;
            var bin = (dcb * dcb + dcr * dcr) >> binShift;
            if ((uint)bin < (uint)chromaWLen)
            {
                var dl = gRow[nx] - y0;
                if (dl < 0) dl = -dl;
                var w = tapRow[tx * 256 + dl] * pChromaW[bin];
                sumCb += w * cb;
                sumCr += w * cr;
                sumW += w;
            }
        }
    }

    private static unsafe void SmoothBorderPixel(
        int x, int rowOff, int chromaBase, int width, int binShift, int chromaWLen,
        Span<int> rows, Span<int> cols, short* pChroma, byte* pGuide, float* pTapW, float* pChromaW,
        float* smoothRow)
    {
        const int side = 2 * SmoothReach + 1;
        var p = rowOff + x;
        for (var t = 0; t < side; t++)
        {
            cols[t] = Math.Clamp(x + (t - SmoothReach) * SmoothStep, 0, width - 1);
        }

        var c0 = (p - chromaBase) * 2;
        int cb0 = pChroma[c0], cr0 = pChroma[c0 + 1], y0 = pGuide[p];
        float sumCb = 0, sumCr = 0, sumW = 0;
        for (var ty = 0; ty < side; ty++)
        {
            var r = rows[ty];
            var tapBase = ty * side * 256;
            for (var tx = 0; tx < side; tx++)
            {
                var n = r + cols[tx];
                var c = (n - chromaBase) * 2;
                int cb = pChroma[c], cr = pChroma[c + 1];
                var dcb = cb - cb0;
                var dcr = cr - cr0;
                var bin = (dcb * dcb + dcr * dcr) >> binShift;
                if ((uint)bin >= (uint)chromaWLen)
                {
                    continue;
                }

                var dl = pGuide[n] - y0;
                if (dl < 0) dl = -dl;
                var w = pTapW[tapBase + tx * 256 + dl] * pChromaW[bin];
                sumCb += w * cb;
                sumCr += w * cr;
                sumW += w;
            }
        }

        smoothRow[x * 2] = sumCb / sumW / (ChromaQuantum * 0.564f);
        smoothRow[x * 2 + 1] = sumCr / sumW / (ChromaQuantum * 0.713f);
    }

    /// <summary>Where output row <paramref name="y"/> samples the source, in source rows.</summary>
    internal static float SourceY(int y, int scale, int sourceHeight) => Math.Clamp((y + 0.5f) / scale - 0.5f, 0, sourceHeight - 1);

    /// <summary>
    /// Output row <paramref name="y"/> (<paramref name="row"/>): its own luma plus the smoothed colour (blue and red
    /// minus luma) sampled up bilinearly. <paramref name="smooth"/> holds source rows from <paramref name="smoothTop"/>.
    /// </summary>
    internal static unsafe void ColourRow(Span<byte> row, int width, ReadOnlySpan<float> smooth, int smoothTop, int sourceWidth, int sourceHeight,
        int scale, int y)
    {
        var sy = SourceY(y, scale, sourceHeight);
        var y0 = (int)sy;
        var y1 = Math.Min(y0 + 1, sourceHeight - 1);
        var fy = sy - y0;
        var oneMinusFy = 1f - fy;
        var topOff = (y0 - smoothTop) * sourceWidth * 2;
        var botOff = (y1 - smoothTop) * sourceWidth * 2;
        row = row[..checked(width * 3)];
        var requiredSmooth = checked((y1 - smoothTop + 1) * sourceWidth * 2);
        if (y0 < smoothTop || smooth.Length < requiredSmooth)
        {
            throw new ArgumentOutOfRangeException(nameof(smooth));
        }

        var isPow2Scale = scale > 0 && (scale & (scale - 1)) == 0;
        var invScale = isPow2Scale ? 1f / scale : 0f;

        fixed (byte* pRow = row)
        fixed (float* pSmooth = smooth)
        {
            var sTop = pSmooth + topOff;
            var sBot = pSmooth + botOff;
            var lastX = sourceWidth - 1;
            for (var x = 0; x < width; x++)
            {
                var sx = isPow2Scale
                    ? (x + 0.5f) * invScale - 0.5f
                    : (x + 0.5f) / scale - 0.5f;
                if (sx < 0f) sx = 0f;
                else if (sx > lastX) sx = lastX;
                var x0 = (int)sx;
                var x1 = x0 < lastX ? x0 + 1 : lastX;
                var fx = sx - x0;
                var oneMinusFx = 1f - fx;
                var x02 = x0 * 2;
                var x12 = x1 * 2;
                var db = (sTop[x02] * oneMinusFx + sTop[x12] * fx) * oneMinusFy + (sBot[x02] * oneMinusFx + sBot[x12] * fx) * fy;
                var dr = (sTop[x02 + 1] * oneMinusFx + sTop[x12 + 1] * fx) * oneMinusFy + (sBot[x02 + 1] * oneMinusFx + sBot[x12 + 1] * fx) * fy;
                var dg = -(0.299f * dr + 0.114f * db) / 0.587f;
                var o = x * 3;
                var l = (299 * pRow[o] + 587 * pRow[o + 1] + 114 * pRow[o + 2] + 500) / 1000;
                pRow[o] = (byte)Math.Clamp((int)MathF.Round(l + dr), 0, 255);
                pRow[o + 1] = (byte)Math.Clamp((int)MathF.Round(l + dg), 0, 255);
                pRow[o + 2] = (byte)Math.Clamp((int)MathF.Round(l + db), 0, 255);
            }
        }
    }

    /// <summary>Rec. 601 luma, rounded. For a grey pixel it returns that grey.</summary>
    public static int Luma(int r, int g, int b) => (299 * r + 587 * g + 114 * b + 500) / 1000;

    /// <summary>
    /// True when every pixel of interleaved RGB has R = G = B, as a one-band JPEG or PNG decodes.
    /// For such a page <see cref="TakeColourFrom"/> followed by <see cref="ToSingleBand"/> gives
    /// exactly the <see cref="Luma"/> of the model output, so the output can be stitched as luma.
    /// </summary>
    public static bool IsExactGrey(ReadOnlySpan<byte> rgb)
    {
        for (var i = 0; i + 2 < rgb.Length; i += 3)
        {
            if (rgb[i] != rgb[i + 1] || rgb[i] != rgb[i + 2])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>One band per pixel, the rounded mean of the three channels.</summary>
    public static byte[] ToSingleBand(ReadOnlySpan<byte> rgb)
    {
        var grey = new byte[rgb.Length / 3];
        for (var p = 0; p < grey.Length; p++)
        {
            grey[p] = (byte)((rgb[p * 3] + rgb[p * 3 + 1] + rgb[p * 3 + 2] + 1) / 3);
        }

        return grey;
    }

    /// <summary>Folds interleaved RGB into one band per pixel in the front third of the same buffer.</summary>
    public static unsafe void FoldToSingleBandInPlace(IntPtr rgb, long pixels)
    {
        var ptr = (byte*)rgb;
        for (long p = 0; p < pixels; p++)
        {
            var o = p * 3;
            ptr[p] = (byte)((ptr[o] + ptr[o + 1] + ptr[o + 2] + 1) / 3);
        }
    }
}
