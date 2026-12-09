using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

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
    private const byte ChromaBinShift = 2; // log2(ChromaQuantum * ChromaQuantum / ChromaBins)
    private const int SmoothBandRows = 32;
    private static readonly float[] SmoothChromaWeights = Enumerable.Range(0, (int)(9 * 2 * SmoothChroma * SmoothChroma) * ChromaBins)
        .Select(i => (float)Math.Exp(-(double)i / ChromaBins / (2 * SmoothChroma * SmoothChroma))).ToArray();

    private static readonly short[] ChromaCbLut = Enumerable.Range(-255, 511)
        .Select(d => (short)MathF.Round(0.564f * d * ChromaQuantum)).ToArray();

    private static readonly short[] ChromaCrLut = Enumerable.Range(-255, 511)
        .Select(d => (short)MathF.Round(0.713f * d * ChromaQuantum)).ToArray();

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

    internal static unsafe void ChromaRow(ReadOnlySpan<byte> source, Span<short> chroma, int width, int y, int chromaTop)
    {
        var srcStart = checked(y * width * 3);
        var dstStart = checked((y - chromaTop) * width * 2);
        var srcRow = source.Slice(srcStart, checked(width * 3));
        var dstRow = chroma.Slice(dstStart, checked(width * 2));
        fixed (byte* pSrc = srcRow)
        fixed (short* pDst = dstRow)
        fixed (short* pCbLut = ChromaCbLut)
        fixed (short* pCrLut = ChromaCrLut)
        {
            var cbZero = pCbLut + 255;
            var crZero = pCrLut + 255;
            var s = pSrc;
            var d = pDst;
            for (var x = 0; x < width; x++, s += 3, d += 2)
            {
                int r = s[0], g = s[1], b = s[2];
                var l = LumaFast(r, g, b);
                d[0] = cbZero[b - l];
                d[1] = crZero[r - l];
            }
        }
    }

    /// <summary>
    /// Smooths source rows <paramref name="from"/> up to <paramref name="end"/>. Chroma rows are held from
    /// <paramref name="chromaTop"/>, smoothed rows from <paramref name="smoothTop"/>; the guide is the whole page.
    /// </summary>
    internal static unsafe void SmoothRows(ReadOnlySpan<short> chroma, int chromaTop, ReadOnlySpan<byte> guide, Span<float> smooth, int smoothTop, int width,
        int height, int from, int end)
    {
        if (SmoothReach != 2 || SmoothStep != 2 || (1 << ChromaBinShift) != ChromaQuantum * ChromaQuantum / ChromaBins)
        {
            throw new InvalidOperationException("SmoothRows expects SmoothReach == 2, SmoothStep == 2, and ChromaBinShift == 2.");
        }

        if (end <= from || width <= 0 || height <= 0)
        {
            return;
        }

        const int side = 2 * SmoothReach + 1;
        const int reach = SmoothReach * SmoothStep;
        if (from < 0 || end > height)
        {
            throw new ArgumentOutOfRangeException(nameof(from));
        }

        var minSrcRow = Math.Max(0, from - reach);
        var maxSrcRow = Math.Min(height - 1, end - 1 + reach);
        if (from < smoothTop || minSrcRow < chromaTop
            || guide.Length < checked((maxSrcRow + 1) * width)
            || chroma.Length < checked((maxSrcRow - chromaTop + 1) * width * 2)
            || smooth.Length < checked((end - smoothTop) * width * 2))
        {
            throw new ArgumentOutOfRangeException(nameof(smooth));
        }

        var chromaWLen = SmoothChromaWeights.Length;
        const int binShift = ChromaBinShift;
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

                var ix = interiorStart;
                if (Avx2.IsSupported && interiorEnd - ix >= 8)
                {
                    var vChromaWLen = Vector256.Create(chromaWLen);
                    var vCbDiv = Vector256.Create(ChromaQuantum * 0.564f);
                    var vCrDiv = Vector256.Create(ChromaQuantum * 0.713f);
                    var vOne = Vector256.Create(1f);
                    var limit = interiorEnd - 8;
                    for (; ix <= limit; ix += 8)
                    {
                        var vY0 = Avx2.ConvertToVector256Int32(gCenterRow + ix);
                        var vCenter = Vector256.Load(cCenterRow + ix * 2).AsInt32();
                        var vCb0 = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(vCenter, 16), 16);
                        var vCr0 = Avx2.ShiftRightArithmetic(vCenter, 16);
                        var vSumCb = Vector256<float>.Zero;
                        var vSumCr = Vector256<float>.Zero;
                        var vSumW = Vector256<float>.Zero;

                        AccumulateRow5Avx2(gRow0, cRow0, ix, vY0, vCb0, vCr0, vChromaWLen, pTapW, pChromaW,
                            ref vSumCb, ref vSumCr, ref vSumW);
                        AccumulateRow5Avx2(gRow1, cRow1, ix, vY0, vCb0, vCr0, vChromaWLen, pTapW + 5 * 256, pChromaW,
                            ref vSumCb, ref vSumCr, ref vSumW);
                        AccumulateCenterRow5Avx2(gRow2, cRow2, ix, vY0, vCb0, vCr0, vChromaWLen, pTapW + 10 * 256, pChromaW, vOne,
                            ref vSumCb, ref vSumCr, ref vSumW);
                        AccumulateRow5Avx2(gRow3, cRow3, ix, vY0, vCb0, vCr0, vChromaWLen, pTapW + 15 * 256, pChromaW,
                            ref vSumCb, ref vSumCr, ref vSumW);
                        AccumulateRow5Avx2(gRow4, cRow4, ix, vY0, vCb0, vCr0, vChromaWLen, pTapW + 20 * 256, pChromaW,
                            ref vSumCb, ref vSumCr, ref vSumW);

                        var vOutCb = (vSumCb / vSumW) / vCbDiv;
                        var vOutCr = (vSumCr / vSumW) / vCrDiv;
                        var lo = Avx.UnpackLow(vOutCb, vOutCr);
                        var hi = Avx.UnpackHigh(vOutCb, vOutCr);
                        var p0 = Avx2.Permute2x128(lo, hi, 0x20);
                        var p1 = Avx2.Permute2x128(lo, hi, 0x31);
                        p0.Store(smoothRow + ix * 2);
                        p1.Store(smoothRow + ix * 2 + 8);
                    }
                }

                for (; ix < interiorEnd; ix++)
                {
                    int cb0 = cCenterRow[ix * 2], cr0 = cCenterRow[ix * 2 + 1], y0 = gCenterRow[ix];
                    float sumCb = 0, sumCr = 0, sumW = 0;
                    AccumulateRow5(gRow0, cRow0, ix, y0, cb0, cr0, binShift, chromaWLen, pTapW, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow1, cRow1, ix, y0, cb0, cr0, binShift, chromaWLen, pTapW + 5 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow2, cRow2, ix, y0, cb0, cr0, binShift, chromaWLen, pTapW + 10 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow3, cRow3, ix, y0, cb0, cr0, binShift, chromaWLen, pTapW + 15 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);
                    AccumulateRow5(gRow4, cRow4, ix, y0, cb0, cr0, binShift, chromaWLen, pTapW + 20 * 256, pChromaW, ref sumCb, ref sumCr, ref sumW);

                    smoothRow[ix * 2] = sumCb / sumW / (ChromaQuantum * 0.564f);
                    smoothRow[ix * 2 + 1] = sumCr / sumW / (ChromaQuantum * 0.713f);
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AccumulateTapAvx2(
        byte* gRow, short* cRow, int nx, Vector256<int> vY0, Vector256<int> vCb0, Vector256<int> vCr0,
        Vector256<int> vChromaWLen, float* tapLut, float* pChromaW,
        ref Vector256<float> vSumCb, ref Vector256<float> vSumCr, ref Vector256<float> vSumW)
    {
        var vN = Vector256.Load(cRow + nx * 2).AsInt32();
        var vCb = Avx2.ShiftRightArithmetic(Avx2.ShiftLeftLogical(vN, 16), 16);
        var vCr = Avx2.ShiftRightArithmetic(vN, 16);
        var vDcb = vCb - vCb0;
        var vDcr = vCr - vCr0;
        var vBin = Avx2.ShiftRightArithmetic(vDcb * vDcb + vDcr * vDcr, ChromaBinShift);
        var vMask = Vector256.BitwiseAnd(
            Vector256.GreaterThanOrEqual(vBin, Vector256<int>.Zero),
            Vector256.LessThan(vBin, vChromaWLen));
        if (vMask == Vector256<int>.Zero)
        {
            return;
        }

        var vMaskF = vMask.AsSingle();
        var vGn = Avx2.ConvertToVector256Int32(gRow + nx);
        var vDl = Avx2.Abs(vGn - vY0).AsInt32();
        var vWChroma = Avx2.GatherMaskVector256(Vector256<float>.Zero, pChromaW, vBin, vMaskF, 4);
        var vWTap = Avx2.GatherMaskVector256(Vector256<float>.Zero, tapLut, vDl, vMaskF, 4);
        var vW = vWTap * vWChroma;
        vSumCb += Vector256.BitwiseAnd(vMaskF, vW * Vector256.ConvertToSingle(vCb));
        vSumCr += Vector256.BitwiseAnd(vMaskF, vW * Vector256.ConvertToSingle(vCr));
        vSumW += Vector256.BitwiseAnd(vMaskF, vW);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AccumulateRow5Avx2(
        byte* gRow, short* cRow, int x, Vector256<int> vY0, Vector256<int> vCb0, Vector256<int> vCr0,
        Vector256<int> vChromaWLen, float* tapRow, float* pChromaW,
        ref Vector256<float> vSumCb, ref Vector256<float> vSumCr, ref Vector256<float> vSumW)
    {
        AccumulateTapAvx2(gRow, cRow, x - 4, vY0, vCb0, vCr0, vChromaWLen, tapRow, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        AccumulateTapAvx2(gRow, cRow, x - 2, vY0, vCb0, vCr0, vChromaWLen, tapRow + 256, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        AccumulateTapAvx2(gRow, cRow, x, vY0, vCb0, vCr0, vChromaWLen, tapRow + 512, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        AccumulateTapAvx2(gRow, cRow, x + 2, vY0, vCb0, vCr0, vChromaWLen, tapRow + 768, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        AccumulateTapAvx2(gRow, cRow, x + 4, vY0, vCb0, vCr0, vChromaWLen, tapRow + 1024, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AccumulateCenterRow5Avx2(
        byte* gRow, short* cRow, int x, Vector256<int> vY0, Vector256<int> vCb0, Vector256<int> vCr0,
        Vector256<int> vChromaWLen, float* tapRow, float* pChromaW, Vector256<float> vOne,
        ref Vector256<float> vSumCb, ref Vector256<float> vSumCr, ref Vector256<float> vSumW)
    {
        AccumulateTapAvx2(gRow, cRow, x - 4, vY0, vCb0, vCr0, vChromaWLen, tapRow, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        AccumulateTapAvx2(gRow, cRow, x - 2, vY0, vCb0, vCr0, vChromaWLen, tapRow + 256, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        // Center tap (ty=2, tx=2): dx=0, dy=0, dl=0, bin=0 -> tapW[0] * chromaW[0] = 1f * 1f = 1f.
        vSumCb += Vector256.ConvertToSingle(vCb0);
        vSumCr += Vector256.ConvertToSingle(vCr0);
        vSumW += vOne;
        AccumulateTapAvx2(gRow, cRow, x + 2, vY0, vCb0, vCr0, vChromaWLen, tapRow + 768, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
        AccumulateTapAvx2(gRow, cRow, x + 4, vY0, vCb0, vCr0, vChromaWLen, tapRow + 1024, pChromaW, ref vSumCb, ref vSumCr, ref vSumW);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

            if (scale == 2 && sourceWidth >= 2 && width == sourceWidth * 2 && width <= (1 << 22))
            {
                ColourRowScale2(pRow, sTop, sBot, sourceWidth, fy, oneMinusFy);
                return;
            }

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
                var l = LumaFast(pRow[o], pRow[o + 1], pRow[o + 2]);
                pRow[o] = (byte)Math.Clamp((int)MathF.Round(l + dr), 0, 255);
                pRow[o + 1] = (byte)Math.Clamp((int)MathF.Round(l + dg), 0, 255);
                pRow[o + 2] = (byte)Math.Clamp((int)MathF.Round(l + db), 0, 255);
            }
        }
    }

    private static unsafe void ColourRowScale2(byte* pRow, float* sTop, float* sBot, int sourceWidth, float fy, float oneMinusFy)
    {
        // x = 0: sx = 0, x0 = 0, x1 = 1, fx = 0 (keep multiply-by-zero for exact IEEE-754 parity on NaN/Inf)
        ColourSinglePixel(
            pRow,
            (sTop[0] * 1f + sTop[2] * 0f) * oneMinusFy + (sBot[0] * 1f + sBot[2] * 0f) * fy,
            (sTop[1] * 1f + sTop[3] * 0f) * oneMinusFy + (sBot[1] * 1f + sBot[3] * 0f) * fy);

        var i = 0;
        var pairs = sourceWidth - 1;
        if (Avx.IsSupported && pairs >= 4)
        {
            var v075 = Vector256.Create(0.75f);
            var v025 = Vector256.Create(0.25f);
            var vFy = Vector256.Create(fy);
            var vOneMinusFy = Vector256.Create(oneMinusFy);
            var v0299 = Vector256.Create(0.299f);
            var v0114 = Vector256.Create(0.114f);
            var v0587 = Vector256.Create(0.587f);
            var vZero = Vector256<float>.Zero;
            var v255 = Vector256.Create(255f);
            var lumas = stackalloc float[8];
            var rOut = stackalloc int[8];
            var gOut = stackalloc int[8];
            var bOut = stackalloc int[8];

            var limit = pairs - 4;
            for (; i <= limit; i += 4)
            {
                var off = i * 2;
                var t0 = Vector256.Load(sTop + off);
                var t1 = Vector256.Load(sTop + off + 2);
                var b0 = Vector256.Load(sBot + off);
                var b1 = Vector256.Load(sBot + off + 2);

                // odd: x = 2i+1, 2i+3, 2i+5, 2i+7 (fx = 0.25); even: x = 2i+2, 2i+4, 2i+6, 2i+8 (fx = 0.75)
                var odd = (t0 * v075 + t1 * v025) * vOneMinusFy + (b0 * v075 + b1 * v025) * vFy;
                var even = (t0 * v025 + t1 * v075) * vOneMinusFy + (b0 * v025 + b1 * v075) * vFy;

                // De-interleave (db, dr) into 8 sequential output pixels: [odd0, even0, odd1, even1, odd2, even2, odd3, even3]
                // odd  = [db1, dr1, db3, dr3 | db5, dr5, db7, dr7]
                // even = [db2, dr2, db4, dr4 | db6, dr6, db8, dr8]
                var dbShuf = Avx.Shuffle(odd, even, 0b10_00_10_00); // [db1, db3, db2, db4 | db5, db7, db6, db8]
                var drShuf = Avx.Shuffle(odd, even, 0b11_01_11_01); // [dr1, dr3, dr2, dr4 | dr5, dr7, dr6, dr8]
                var vDb = Avx.Permute(dbShuf, 0b11_01_10_00);       // [db1, db2, db3, db4 | db5, db6, db7, db8]
                var vDr = Avx.Permute(drShuf, 0b11_01_10_00);       // [dr1, dr2, dr3, dr4 | dr5, dr6, dr7, dr8]
                var vDg = Vector256.Negate(v0299 * vDr + v0114 * vDb) / v0587;

                var p = pRow + (2 * i + 1) * 3;
                for (var k = 0; k < 8; k++)
                {
                    var o = k * 3;
                    lumas[k] = LumaFast(p[o], p[o + 1], p[o + 2]);
                }

                var vL = Vector256.Load(lumas);
                Vector256.ConvertToInt32(Vector256.Clamp(Vector256.Round(vL + vDr), vZero, v255)).Store(rOut);
                Vector256.ConvertToInt32(Vector256.Clamp(Vector256.Round(vL + vDg), vZero, v255)).Store(gOut);
                Vector256.ConvertToInt32(Vector256.Clamp(Vector256.Round(vL + vDb), vZero, v255)).Store(bOut);

                for (var k = 0; k < 8; k++)
                {
                    var o = k * 3;
                    p[o] = (byte)rOut[k];
                    p[o + 1] = (byte)gOut[k];
                    p[o + 2] = (byte)bOut[k];
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && pairs >= 2)
        {
            var v075 = Vector128.Create(0.75f);
            var v025 = Vector128.Create(0.25f);
            var vFy = Vector128.Create(fy);
            var vOneMinusFy = Vector128.Create(oneMinusFy);
            var v0299 = Vector128.Create(0.299f);
            var v0114 = Vector128.Create(0.114f);
            var v0587 = Vector128.Create(0.587f);
            var vZero = Vector128<float>.Zero;
            var v255 = Vector128.Create(255f);
            var rOut = stackalloc int[4];
            var gOut = stackalloc int[4];
            var bOut = stackalloc int[4];

            var limit = pairs - 2;
            for (; i <= limit; i += 2)
            {
                var off = i * 2;
                var t0 = Vector128.Load(sTop + off);
                var t1 = Vector128.Load(sTop + off + 2);
                var b0 = Vector128.Load(sBot + off);
                var b1 = Vector128.Load(sBot + off + 2);

                var odd = (t0 * v075 + t1 * v025) * vOneMinusFy + (b0 * v075 + b1 * v025) * vFy;
                var even = (t0 * v025 + t1 * v075) * vOneMinusFy + (b0 * v025 + b1 * v075) * vFy;

                var vDb = Vector128.Create(odd.GetElement(0), even.GetElement(0), odd.GetElement(2), even.GetElement(2));
                var vDr = Vector128.Create(odd.GetElement(1), even.GetElement(1), odd.GetElement(3), even.GetElement(3));
                var vDg = Vector128.Negate(v0299 * vDr + v0114 * vDb) / v0587;

                var p = pRow + (2 * i + 1) * 3;
                var vL = Vector128.Create(
                    (float)LumaFast(p[0], p[1], p[2]),
                    LumaFast(p[3], p[4], p[5]),
                    LumaFast(p[6], p[7], p[8]),
                    LumaFast(p[9], p[10], p[11]));
                Vector128.ConvertToInt32(Vector128.Clamp(Vector128.Round(vL + vDr), vZero, v255)).Store(rOut);
                Vector128.ConvertToInt32(Vector128.Clamp(Vector128.Round(vL + vDg), vZero, v255)).Store(gOut);
                Vector128.ConvertToInt32(Vector128.Clamp(Vector128.Round(vL + vDb), vZero, v255)).Store(bOut);

                for (var k = 0; k < 4; k++)
                {
                    var o = k * 3;
                    p[o] = (byte)rOut[k];
                    p[o + 1] = (byte)gOut[k];
                    p[o + 2] = (byte)bOut[k];
                }
            }
        }

        for (; i < pairs; i++)
        {
            var x02 = i * 2;
            var x12 = x02 + 2;
            var tDb0 = sTop[x02];
            var tDr0 = sTop[x02 + 1];
            var tDb1 = sTop[x12];
            var tDr1 = sTop[x12 + 1];
            var bDb0 = sBot[x02];
            var bDr0 = sBot[x02 + 1];
            var bDb1 = sBot[x12];
            var bDr1 = sBot[x12 + 1];

            var db1 = (tDb0 * 0.75f + tDb1 * 0.25f) * oneMinusFy + (bDb0 * 0.75f + bDb1 * 0.25f) * fy;
            var dr1 = (tDr0 * 0.75f + tDr1 * 0.25f) * oneMinusFy + (bDr0 * 0.75f + bDr1 * 0.25f) * fy;
            ColourSinglePixel(pRow + (2 * i + 1) * 3, db1, dr1);

            var db2 = (tDb0 * 0.25f + tDb1 * 0.75f) * oneMinusFy + (bDb0 * 0.25f + bDb1 * 0.75f) * fy;
            var dr2 = (tDr0 * 0.25f + tDr1 * 0.75f) * oneMinusFy + (bDr0 * 0.25f + bDr1 * 0.75f) * fy;
            ColourSinglePixel(pRow + (2 * i + 2) * 3, db2, dr2);
        }

        // x = width - 1: sx = lastX, x0 = lastX, x1 = lastX, fx = 0
        var lastOff = (sourceWidth - 1) * 2;
        ColourSinglePixel(
            pRow + (sourceWidth * 2 - 1) * 3,
            (sTop[lastOff] * 1f + sTop[lastOff] * 0f) * oneMinusFy + (sBot[lastOff] * 1f + sBot[lastOff] * 0f) * fy,
            (sTop[lastOff + 1] * 1f + sTop[lastOff + 1] * 0f) * oneMinusFy + (sBot[lastOff + 1] * 1f + sBot[lastOff + 1] * 0f) * fy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void ColourSinglePixel(byte* p, float db, float dr)
    {
        var dg = -(0.299f * dr + 0.114f * db) / 0.587f;
        var l = LumaFast(p[0], p[1], p[2]);
        p[0] = (byte)Math.Clamp((int)MathF.Round(l + dr), 0, 255);
        p[1] = (byte)Math.Clamp((int)MathF.Round(l + dg), 0, 255);
        p[2] = (byte)Math.Clamp((int)MathF.Round(l + db), 0, 255);
    }

    /// <summary>Exact Rec. 601 luma for 8-bit channels using multiplicative inverse of 1000 (exact for 0..255500).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int LumaFast(int r, int g, int b) =>
        (int)(((ulong)(uint)(299 * r + 587 * g + 114 * b + 500) * 274877907UL) >> 38);

    /// <summary>Rec. 601 luma, rounded. For a grey pixel it returns that grey.</summary>
    public static int Luma(int r, int g, int b) => (299 * r + 587 * g + 114 * b + 500) / 1000;

    /// <summary>
    /// True when every pixel of interleaved RGB has R = G = B, as a one-band JPEG or PNG decodes.
    /// For such a page <see cref="TakeColourFrom"/> followed by <see cref="ToSingleBand"/> gives
    /// exactly the <see cref="Luma"/> of the model output, so the output can be stitched as luma.
    /// </summary>
    public static bool IsExactGrey(ReadOnlySpan<byte> rgb)
    {
        var i = 0;
        var length = rgb.Length;
        if (Vector256.IsHardwareAccelerated && length >= 33)
        {
            // Compare adjacent bytes (R vs G, G vs B) across 10 RGB pixels (30 bytes) per step, masking out B vs next-R.
            var mask = Vector256.Create(
                (byte)0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0x00, 0xFF, 0xFF,
                0x00, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0x00, 0xFF,
                0xFF, 0x00, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0x00,
                0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0x00, 0x00, 0x00);
            ref var src = ref MemoryMarshal.GetReference(rgb);
            var limit4 = length - 123;
            for (; i <= limit4; i += 120)
            {
                var d0 = (Vector256.LoadUnsafe(ref src, (nuint)i) ^ Vector256.LoadUnsafe(ref src, (nuint)(i + 1))) & mask;
                var d1 = (Vector256.LoadUnsafe(ref src, (nuint)(i + 30)) ^ Vector256.LoadUnsafe(ref src, (nuint)(i + 31))) & mask;
                var d2 = (Vector256.LoadUnsafe(ref src, (nuint)(i + 60)) ^ Vector256.LoadUnsafe(ref src, (nuint)(i + 61))) & mask;
                var d3 = (Vector256.LoadUnsafe(ref src, (nuint)(i + 90)) ^ Vector256.LoadUnsafe(ref src, (nuint)(i + 91))) & mask;
                if (((d0 | d1) | (d2 | d3)) != Vector256<byte>.Zero)
                {
                    return false;
                }
            }

            var limit = length - 33;
            for (; i <= limit; i += 30)
            {
                var diff = (Vector256.LoadUnsafe(ref src, (nuint)i) ^ Vector256.LoadUnsafe(ref src, (nuint)(i + 1))) & mask;
                if (diff != Vector256<byte>.Zero)
                {
                    return false;
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && length >= 17)
        {
            var mask = Vector128.Create(
                (byte)0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0x00, 0xFF, 0xFF,
                0x00, 0xFF, 0xFF, 0x00, 0xFF, 0xFF, 0x00, 0x00);
            ref var src = ref MemoryMarshal.GetReference(rgb);
            var limit = length - 17;
            for (; i <= limit; i += 15)
            {
                var diff = (Vector128.LoadUnsafe(ref src, (nuint)i) ^ Vector128.LoadUnsafe(ref src, (nuint)(i + 1))) & mask;
                if (diff != Vector128<byte>.Zero)
                {
                    return false;
                }
            }
        }

        for (; i + 2 < length; i += 3)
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
