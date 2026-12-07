using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;

namespace Maki.Core.Images.Upscaling;

/// <summary>
/// Pure C# SIMD separable 0.5x Lanczos3 downscaler for interleaved 8-bit RGB, matching libvips's
/// <c>VipsKernelLanczos3</c> vertical-then-horizontal pass, pixel centering, and edge clamping.
/// Even sizes (all 4x upscale tiles are multiples of 4 per side) match libvips within 1 level
/// (&gt; 55 dB PSNR on uniform noise, &gt; 60 dB on manga pages); odd sizes use exact 2.0 shrink
/// centering (<c>2 * i</c>) and stay within 2 levels (&gt; 50 dB PSNR).
/// Lets 4x upscale models halve tiles without calling libvips on tile worker threads.
/// </summary>
public static unsafe class Lanczos3
{
    private const int Shift = 14;
    private const int Half = 1 << (Shift - 1);
    private const int EvenLeftPad = 6;
    private const int EvenRightPad = 6;

    // 12 symmetric Lanczos3 taps at d = (-5.5 .. +5.5) / 2, normalized and rounded to Q14.
    // 2 * (60 + 247 - 557 - 1092 + 2220 + 7314) = 16384 = 1 << 14 exact.
    private const short W0 = 60;
    private const short W1 = 247;
    private const short W2 = -557;
    private const short W3 = -1092;
    private const short W4 = 2220;
    private const short W5 = 7314;

    // 7 non-zero symmetric Lanczos3 taps for odd-length axes (center = 2*i, shrink = 2.0):
    // offsets -5, -3, -1, 0, +1, +3, +5 (offsets -4, -2, +2, +4 have d = +-2, +-1 where Lanczos3 = 0).
    // 8216 + 2 * (4994 - 1110 + 200) = 16384 = 1 << 14 exact.
    private const short OddW0 = 200;
    private const short OddW1 = -1110;
    private const short OddW2 = 4994;
    private const short OddW3 = 8216;

    private const int MaxStackWidth = 512;

    /// <summary>The instruction set a pass runs on. Each SIMD level gives the same bytes as <see cref="Scalar"/>.</summary>
    internal enum Isa
    {
        Scalar,
        Sse41,
        Avx2,
        AdvSimd
    }

    internal static readonly Isa BestIsa =
        Avx2.IsSupported ? Isa.Avx2 : Sse41.IsSupported ? Isa.Sse41 : AdvSimd.IsSupported ? Isa.AdvSimd : Isa.Scalar;

    internal static bool IsSupported(Isa isa) => isa switch
    {
        Isa.Scalar => true,
        Isa.Sse41 => Sse41.IsSupported,
        Isa.Avx2 => Avx2.IsSupported,
        Isa.AdvSimd => AdvSimd.IsSupported,
        _ => false
    };

    /// <summary>Output length when halving <paramref name="length"/>, matching libvips <c>resize(0.5)</c>.</summary>
    public static int HalfLength(int length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1);
        return length - (length >> 1);
    }

    /// <summary>
    /// Downscales interleaved 8-bit RGB by 0.5x with Lanczos3 into <paramref name="dst"/>.
    /// <paramref name="src"/> and <paramref name="dst"/> must not overlap.
    /// Processes one output row at a time (vertical pass then horizontal pass) so the intermediate
    /// row stays in L1 cache with zero full-tile scratch allocation.
    /// </summary>
    public static (int Width, int Height) DownscaleHalfRgb(
        ReadOnlySpan<byte> src, int srcWidth, int srcHeight, Span<byte> dst) =>
        DownscaleHalfRgb(src, srcWidth, srcHeight, dst, BestIsa);

    /// <summary>As the public overload on <paramref name="isa"/>; a level the host lacks runs scalar. For parity tests.</summary>
    internal static (int Width, int Height) DownscaleHalfRgb(
        ReadOnlySpan<byte> src, int srcWidth, int srcHeight, Span<byte> dst, Isa isa)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(srcWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(srcHeight, 1);

        var outWidth = HalfLength(srcWidth);
        var outHeight = HalfLength(srcHeight);

        var maxSrcPixels = src.Length / 3;
        if (srcWidth > maxSrcPixels || srcHeight > maxSrcPixels / srcWidth)
        {
            throw new ArgumentException("The source span is smaller than width * height * 3.", nameof(src));
        }

        var maxDstPixels = dst.Length / 3;
        if (outWidth > maxDstPixels || outHeight > maxDstPixels / outWidth)
        {
            throw new ArgumentException("The destination span is smaller than the resized image.", nameof(dst));
        }

        var srcBytes = srcWidth * srcHeight * 3;
        var dstBytes = outWidth * outHeight * 3;
        if (src.Slice(0, srcBytes).Overlaps(dst.Slice(0, dstBytes)))
        {
            throw new ArgumentException("Source and destination spans must not overlap.", nameof(dst));
        }

        var evenX = (srcWidth & 1) == 0;
        var evenY = (srcHeight & 1) == 0;
        var srcStride = srcWidth * 3;
        var dstStride = outWidth * 3;
        long planeStrideLong = (long)srcWidth + EvenLeftPad + EvenRightPad;
        long totalScratchLong = (long)srcStride + 3 * planeStrideLong + 3L * outWidth;
        if (totalScratchLong > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(srcWidth), "Row width exceeds scratch buffer limits.");
        }

        var planeStride = (int)planeStrideLong;
        var totalScratch = (int)totalScratchLong;

        byte[]? rented = null;
        var scratch = srcWidth <= MaxStackWidth
            ? stackalloc byte[totalScratch]
            : (rented = ArrayPool<byte>.Shared.Rent(totalScratch)).AsSpan(0, totalScratch);

        try
        {
            fixed (byte* srcPtr = src)
            fixed (byte* dstPtr = dst)
            fixed (byte* scratchPtr = scratch)
            {
                var midRgb = scratchPtr;
                var planeR = midRgb + srcStride;
                var planeG = planeR + planeStride;
                var planeB = planeG + planeStride;
                var outR = planeB + planeStride;
                var outG = outR + outWidth;
                var outB = outG + outWidth;

                for (var dy = 0; dy < outHeight; dy++)
                {
                    if (srcHeight == 1)
                    {
                        Buffer.MemoryCopy(srcPtr, midRgb, srcStride, srcStride);
                    }
                    else if (evenY)
                    {
                        VerticalRowEven(srcPtr, srcHeight, srcStride, dy, midRgb, isa);
                    }
                    else
                    {
                        VerticalRowOdd(srcPtr, srcHeight, srcStride, dy, midRgb);
                    }

                    var dstRow = dstPtr + (long)dy * dstStride;
                    if (srcWidth == 1)
                    {
                        dstRow[0] = midRgb[0];
                        dstRow[1] = midRgb[1];
                        dstRow[2] = midRgb[2];
                    }
                    else if (evenX)
                    {
                        DeinterleavePadded(midRgb, srcWidth, planeR, planeG, planeB);
                        HorizontalPlaneEven(planeR, outWidth, outR, isa);
                        HorizontalPlaneEven(planeG, outWidth, outG, isa);
                        HorizontalPlaneEven(planeB, outWidth, outB, isa);
                        Interleave(outR, outG, outB, outWidth, dstRow);
                    }
                    else
                    {
                        HorizontalRowOdd(midRgb, srcWidth, outWidth, dstRow);
                    }
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return (outWidth, outHeight);
    }

    private static void VerticalRowEven(
        byte* srcPtr, int srcHeight, int srcStride, int dy, byte* midRgb, Isa isa)
    {
        var maxY = srcHeight - 1;
        var baseY = (dy << 1) - 5;
        byte* r0 = srcPtr + (long)Math.Clamp(baseY, 0, maxY) * srcStride;
        byte* r1 = srcPtr + (long)Math.Clamp(baseY + 1, 0, maxY) * srcStride;
        byte* r2 = srcPtr + (long)Math.Clamp(baseY + 2, 0, maxY) * srcStride;
        byte* r3 = srcPtr + (long)Math.Clamp(baseY + 3, 0, maxY) * srcStride;
        byte* r4 = srcPtr + (long)Math.Clamp(baseY + 4, 0, maxY) * srcStride;
        byte* r5 = srcPtr + (long)Math.Clamp(baseY + 5, 0, maxY) * srcStride;
        byte* r6 = srcPtr + (long)Math.Clamp(baseY + 6, 0, maxY) * srcStride;
        byte* r7 = srcPtr + (long)Math.Clamp(baseY + 7, 0, maxY) * srcStride;
        byte* r8 = srcPtr + (long)Math.Clamp(baseY + 8, 0, maxY) * srcStride;
        byte* r9 = srcPtr + (long)Math.Clamp(baseY + 9, 0, maxY) * srcStride;
        byte* r10 = srcPtr + (long)Math.Clamp(baseY + 10, 0, maxY) * srcStride;
        byte* r11 = srcPtr + (long)Math.Clamp(baseY + 11, 0, maxY) * srcStride;

        var i = 0;
        if (isa != Isa.Scalar)
        {
            if (isa == Isa.Avx2 && Avx2.IsSupported)
            {
                var w01 = Vector256.Create(W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1);
                var w23 = Vector256.Create(W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3);
                var w45 = Vector256.Create(W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5);
                var vHalf = Vector256.Create(Half);

                for (; i <= srcStride - 16; i += 16)
                {
                    var s0 = Avx2.Add(Avx2.ConvertToVector256Int16(r0 + i), Avx2.ConvertToVector256Int16(r11 + i));
                    var s1 = Avx2.Add(Avx2.ConvertToVector256Int16(r1 + i), Avx2.ConvertToVector256Int16(r10 + i));
                    var s2 = Avx2.Add(Avx2.ConvertToVector256Int16(r2 + i), Avx2.ConvertToVector256Int16(r9 + i));
                    var s3 = Avx2.Add(Avx2.ConvertToVector256Int16(r3 + i), Avx2.ConvertToVector256Int16(r8 + i));
                    var s4 = Avx2.Add(Avx2.ConvertToVector256Int16(r4 + i), Avx2.ConvertToVector256Int16(r7 + i));
                    var s5 = Avx2.Add(Avx2.ConvertToVector256Int16(r5 + i), Avx2.ConvertToVector256Int16(r6 + i));

                    var accLo = Avx2.Add(vHalf, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s0, s1), w01));
                    var accHi = Avx2.Add(vHalf, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s0, s1), w01));

                    accLo = Avx2.Add(accLo, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s2, s3), w23));
                    accHi = Avx2.Add(accHi, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s2, s3), w23));

                    accLo = Avx2.Add(accLo, Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(s4, s5), w45));
                    accHi = Avx2.Add(accHi, Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(s4, s5), w45));

                    accLo = Avx2.ShiftRightArithmetic(accLo, Shift);
                    accHi = Avx2.ShiftRightArithmetic(accHi, Shift);

                    var packed16 = Avx2.PackSignedSaturate(accLo, accHi);
                    var packed8 = Avx2.PackUnsignedSaturate(packed16, packed16);
                    var ordered = Avx2.Permute4x64(packed8.AsUInt64(), 0b_11_01_10_00).AsByte();
                    Sse2.Store(midRgb + i, ordered.GetLower());
                }
            }
            else if (isa == Isa.Sse41 && Sse41.IsSupported)
            {
                var w01 = Vector128.Create(W0, W1, W0, W1, W0, W1, W0, W1);
                var w23 = Vector128.Create(W2, W3, W2, W3, W2, W3, W2, W3);
                var w45 = Vector128.Create(W4, W5, W4, W5, W4, W5, W4, W5);
                var vHalf = Vector128.Create(Half);

                for (; i <= srcStride - 8; i += 8)
                {
                    var s0 = Sse2.Add(Sse41.ConvertToVector128Int16(r0 + i), Sse41.ConvertToVector128Int16(r11 + i));
                    var s1 = Sse2.Add(Sse41.ConvertToVector128Int16(r1 + i), Sse41.ConvertToVector128Int16(r10 + i));
                    var s2 = Sse2.Add(Sse41.ConvertToVector128Int16(r2 + i), Sse41.ConvertToVector128Int16(r9 + i));
                    var s3 = Sse2.Add(Sse41.ConvertToVector128Int16(r3 + i), Sse41.ConvertToVector128Int16(r8 + i));
                    var s4 = Sse2.Add(Sse41.ConvertToVector128Int16(r4 + i), Sse41.ConvertToVector128Int16(r7 + i));
                    var s5 = Sse2.Add(Sse41.ConvertToVector128Int16(r5 + i), Sse41.ConvertToVector128Int16(r6 + i));

                    var accLo = Sse2.Add(vHalf, Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s0, s1), w01));
                    var accHi = Sse2.Add(vHalf, Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s0, s1), w01));

                    accLo = Sse2.Add(accLo, Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s2, s3), w23));
                    accHi = Sse2.Add(accHi, Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s2, s3), w23));

                    accLo = Sse2.Add(accLo, Sse2.MultiplyAddAdjacent(Sse2.UnpackLow(s4, s5), w45));
                    accHi = Sse2.Add(accHi, Sse2.MultiplyAddAdjacent(Sse2.UnpackHigh(s4, s5), w45));

                    accLo = Sse2.ShiftRightArithmetic(accLo, Shift);
                    accHi = Sse2.ShiftRightArithmetic(accHi, Shift);

                    var packed16 = Sse2.PackSignedSaturate(accLo, accHi);
                    var packed8 = Sse2.PackUnsignedSaturate(packed16, packed16);
                    Unsafe.WriteUnaligned(midRgb + i, packed8.AsUInt64().GetElement(0));
                }
            }
            else if (isa == Isa.AdvSimd && AdvSimd.IsSupported)
            {
                var vW0 = Vector64.Create(W0);
                var vW1 = Vector64.Create(W1);
                var vW2 = Vector64.Create(W2);
                var vW3 = Vector64.Create(W3);
                var vW4 = Vector64.Create(W4);
                var vW5 = Vector64.Create(W5);
                var vHalf = Vector128.Create(Half);

                for (; i <= srcStride - 8; i += 8)
                {
                    var s0 = AdvSimd.Add(AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r0 + i)),
                        AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r11 + i))).AsInt16();
                    var s1 = AdvSimd.Add(AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r1 + i)),
                        AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r10 + i))).AsInt16();
                    var s2 = AdvSimd.Add(AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r2 + i)),
                        AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r9 + i))).AsInt16();
                    var s3 = AdvSimd.Add(AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r3 + i)),
                        AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r8 + i))).AsInt16();
                    var s4 = AdvSimd.Add(AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r4 + i)),
                        AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r7 + i))).AsInt16();
                    var s5 = AdvSimd.Add(AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r5 + i)),
                        AdvSimd.ZeroExtendWideningLower(AdvSimd.LoadVector64(r6 + i))).AsInt16();

                    var accLo = AdvSimd.MultiplyWideningLowerAndAdd(vHalf, s0.GetLower(), vW0);
                    var accHi = AdvSimd.MultiplyWideningLowerAndAdd(vHalf, s0.GetUpper(), vW0);
                    accLo = AdvSimd.MultiplyWideningLowerAndAdd(accLo, s1.GetLower(), vW1);
                    accHi = AdvSimd.MultiplyWideningLowerAndAdd(accHi, s1.GetUpper(), vW1);
                    accLo = AdvSimd.MultiplyWideningLowerAndAdd(accLo, s2.GetLower(), vW2);
                    accHi = AdvSimd.MultiplyWideningLowerAndAdd(accHi, s2.GetUpper(), vW2);
                    accLo = AdvSimd.MultiplyWideningLowerAndAdd(accLo, s3.GetLower(), vW3);
                    accHi = AdvSimd.MultiplyWideningLowerAndAdd(accHi, s3.GetUpper(), vW3);
                    accLo = AdvSimd.MultiplyWideningLowerAndAdd(accLo, s4.GetLower(), vW4);
                    accHi = AdvSimd.MultiplyWideningLowerAndAdd(accHi, s4.GetUpper(), vW4);
                    accLo = AdvSimd.MultiplyWideningLowerAndAdd(accLo, s5.GetLower(), vW5);
                    accHi = AdvSimd.MultiplyWideningLowerAndAdd(accHi, s5.GetUpper(), vW5);

                    accLo = AdvSimd.ShiftRightArithmetic(accLo, Shift);
                    accHi = AdvSimd.ShiftRightArithmetic(accHi, Shift);

                    var n16 = Vector128.Create(
                        AdvSimd.ExtractNarrowingSaturateLower(accLo),
                        AdvSimd.ExtractNarrowingSaturateLower(accHi));
                    var n8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(n16);
                    AdvSimd.Store(midRgb + i, n8);
                }
            }
        }

        for (; i < srcStride; i++)
        {
            var acc = Half
                + W0 * (r0[i] + r11[i])
                + W1 * (r1[i] + r10[i])
                + W2 * (r2[i] + r9[i])
                + W3 * (r3[i] + r8[i])
                + W4 * (r4[i] + r7[i])
                + W5 * (r5[i] + r6[i]);
            midRgb[i] = ClampByte(acc >> Shift);
        }
    }

    private static void HorizontalPlaneEven(byte* plane, int outWidth, byte* dst, Isa isa)
    {
        var dx = 0;
        if (isa != Isa.Scalar)
        {
            if (isa == Isa.Avx2 && Avx2.IsSupported)
            {
                var w01 = Vector256.Create(W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1);
                var w23 = Vector256.Create(W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3);
                var w45 = Vector256.Create(W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5);
                var w67 = Vector256.Create(W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4, W5, W4);
                var w89 = Vector256.Create(W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2, W3, W2);
                var w1011 = Vector256.Create(W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0, W1, W0);
                var vHalf = Vector256.Create(Half);

                for (; dx <= outWidth - 8; dx += 8)
                {
                    var p = plane + (dx << 1) + 1;
                    var acc = Avx2.Add(vHalf, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(p), w01));
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(p + 2), w23));
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(p + 4), w45));
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(p + 6), w67));
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(p + 8), w89));
                    acc = Avx2.Add(acc, Avx2.MultiplyAddAdjacent(Avx2.ConvertToVector256Int16(p + 10), w1011));

                    acc = Avx2.ShiftRightArithmetic(acc, Shift);
                    var packed16 = Avx2.PackSignedSaturate(acc, acc);
                    var ordered16 = Avx2.Permute4x64(packed16.AsUInt64(), 0b_11_01_10_00).AsInt16();
                    var packed8 = Sse2.PackUnsignedSaturate(ordered16.GetLower(), ordered16.GetLower());
                    Unsafe.WriteUnaligned(dst + dx, packed8.AsUInt64().GetElement(0));
                }
            }
            else if (isa == Isa.Sse41 && Sse41.IsSupported)
            {
                var w01 = Vector128.Create(W0, W1, W0, W1, W0, W1, W0, W1);
                var w23 = Vector128.Create(W2, W3, W2, W3, W2, W3, W2, W3);
                var w45 = Vector128.Create(W4, W5, W4, W5, W4, W5, W4, W5);
                var w67 = Vector128.Create(W5, W4, W5, W4, W5, W4, W5, W4);
                var w89 = Vector128.Create(W3, W2, W3, W2, W3, W2, W3, W2);
                var w1011 = Vector128.Create(W1, W0, W1, W0, W1, W0, W1, W0);
                var vHalf = Vector128.Create(Half);

                for (; dx <= outWidth - 4; dx += 4)
                {
                    var p = plane + (dx << 1) + 1;
                    var acc = Sse2.Add(vHalf, Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(p), w01));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(p + 2), w23));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(p + 4), w45));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(p + 6), w67));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(p + 8), w89));
                    acc = Sse2.Add(acc, Sse2.MultiplyAddAdjacent(Sse41.ConvertToVector128Int16(p + 10), w1011));

                    acc = Sse2.ShiftRightArithmetic(acc, Shift);
                    var packed16 = Sse2.PackSignedSaturate(acc, acc);
                    var packed8 = Sse2.PackUnsignedSaturate(packed16, packed16);
                    Unsafe.WriteUnaligned(dst + dx, packed8.AsUInt32().GetElement(0));
                }
            }
            else if (isa == Isa.AdvSimd && AdvSimd.Arm64.IsSupported)
            {
                var vW0 = Vector64.Create(W0);
                var vW1 = Vector64.Create(W1);
                var vW2 = Vector64.Create(W2);
                var vW3 = Vector64.Create(W3);
                var vW4 = Vector64.Create(W4);
                var vW5 = Vector64.Create(W5);
                var vHalf = Vector128.Create(Half);

                for (; dx <= outWidth - 4; dx += 4)
                {
                    var p = plane + (dx << 1) + 1;
                    var acc = vHalf;

                    // Load 8 bytes per pair and unzip even (tap t) and odd (tap t+1) positions for 4 output pixels.
                    var d01 = AdvSimd.LoadVector64(p);
                    var d23 = AdvSimd.LoadVector64(p + 2);
                    var d45 = AdvSimd.LoadVector64(p + 4);
                    var d67 = AdvSimd.LoadVector64(p + 6);
                    var d89 = AdvSimd.LoadVector64(p + 8);
                    var d1011 = AdvSimd.LoadVector64(p + 10);

                    var e0 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipEven(d01, d01)).GetLower().AsInt16();
                    var o1 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipOdd(d01, d01)).GetLower().AsInt16();
                    var e2 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipEven(d23, d23)).GetLower().AsInt16();
                    var o3 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipOdd(d23, d23)).GetLower().AsInt16();
                    var e4 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipEven(d45, d45)).GetLower().AsInt16();
                    var o5 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipOdd(d45, d45)).GetLower().AsInt16();
                    var e6 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipEven(d67, d67)).GetLower().AsInt16();
                    var o7 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipOdd(d67, d67)).GetLower().AsInt16();
                    var e8 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipEven(d89, d89)).GetLower().AsInt16();
                    var o9 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipOdd(d89, d89)).GetLower().AsInt16();
                    var e10 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipEven(d1011, d1011)).GetLower().AsInt16();
                    var o11 = AdvSimd.ZeroExtendWideningLower(AdvSimd.Arm64.UnzipOdd(d1011, d1011)).GetLower().AsInt16();

                    acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, AdvSimd.Add(e0, o11), vW0);
                    acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, AdvSimd.Add(o1, e10), vW1);
                    acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, AdvSimd.Add(e2, o9), vW2);
                    acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, AdvSimd.Add(o3, e8), vW3);
                    acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, AdvSimd.Add(e4, o7), vW4);
                    acc = AdvSimd.MultiplyWideningLowerAndAdd(acc, AdvSimd.Add(o5, e6), vW5);

                    acc = AdvSimd.ShiftRightArithmetic(acc, Shift);
                    var n16 = AdvSimd.ExtractNarrowingSaturateLower(acc);
                    var n8 = AdvSimd.ExtractNarrowingSaturateUnsignedLower(Vector128.Create(n16, n16));
                    Unsafe.WriteUnaligned(dst + dx, n8.AsUInt32().GetElement(0));
                }
            }
        }

        for (; dx < outWidth; dx++)
        {
            var p = plane + (dx << 1) + 1;
            var acc = Half
                + W0 * (p[0] + p[11])
                + W1 * (p[1] + p[10])
                + W2 * (p[2] + p[9])
                + W3 * (p[3] + p[8])
                + W4 * (p[4] + p[7])
                + W5 * (p[5] + p[6]);
            dst[dx] = ClampByte(acc >> Shift);
        }
    }

    private static void DeinterleavePadded(byte* rgb, int width, byte* r, byte* g, byte* b)
    {
        var rOut = r + EvenLeftPad;
        var gOut = g + EvenLeftPad;
        var bOut = b + EvenLeftPad;
        for (var x = 0; x < width; x++)
        {
            var o = x * 3;
            rOut[x] = rgb[o];
            gOut[x] = rgb[o + 1];
            bOut[x] = rgb[o + 2];
        }

        var r0 = rOut[0];
        var g0 = gOut[0];
        var b0 = bOut[0];
        var rLast = rOut[width - 1];
        var gLast = gOut[width - 1];
        var bLast = bOut[width - 1];
        for (var p = 0; p < EvenLeftPad; p++)
        {
            r[p] = r0;
            g[p] = g0;
            b[p] = b0;
        }

        var right = EvenLeftPad + width;
        for (var p = 0; p < EvenRightPad; p++)
        {
            r[right + p] = rLast;
            g[right + p] = gLast;
            b[right + p] = bLast;
        }
    }

    private static void Interleave(byte* r, byte* g, byte* b, int width, byte* dst)
    {
        for (var x = 0; x < width; x++)
        {
            var o = x * 3;
            dst[o] = r[x];
            dst[o + 1] = g[x];
            dst[o + 2] = b[x];
        }
    }

    private static void VerticalRowOdd(byte* srcPtr, int srcHeight, int srcStride, int dy, byte* midRgb)
    {
        var maxY = srcHeight - 1;
        var center = dy << 1;
        byte* rm5 = srcPtr + (long)Math.Clamp(center - 5, 0, maxY) * srcStride;
        byte* rm3 = srcPtr + (long)Math.Clamp(center - 3, 0, maxY) * srcStride;
        byte* rm1 = srcPtr + (long)Math.Clamp(center - 1, 0, maxY) * srcStride;
        byte* r0 = srcPtr + (long)Math.Clamp(center, 0, maxY) * srcStride;
        byte* rp1 = srcPtr + (long)Math.Clamp(center + 1, 0, maxY) * srcStride;
        byte* rp3 = srcPtr + (long)Math.Clamp(center + 3, 0, maxY) * srcStride;
        byte* rp5 = srcPtr + (long)Math.Clamp(center + 5, 0, maxY) * srcStride;

        for (var i = 0; i < srcStride; i++)
        {
            var acc = Half
                + OddW0 * (rm5[i] + rp5[i])
                + OddW1 * (rm3[i] + rp3[i])
                + OddW2 * (rm1[i] + rp1[i])
                + OddW3 * r0[i];
            midRgb[i] = ClampByte(acc >> Shift);
        }
    }

    private static void HorizontalRowOdd(byte* midRgb, int srcWidth, int outWidth, byte* dstRow)
    {
        var maxX = srcWidth - 1;
        for (var dx = 0; dx < outWidth; dx++)
        {
            var center = dx << 1;
            var xm5 = Math.Clamp(center - 5, 0, maxX) * 3;
            var xm3 = Math.Clamp(center - 3, 0, maxX) * 3;
            var xm1 = Math.Clamp(center - 1, 0, maxX) * 3;
            var x0 = Math.Clamp(center, 0, maxX) * 3;
            var xp1 = Math.Clamp(center + 1, 0, maxX) * 3;
            var xp3 = Math.Clamp(center + 3, 0, maxX) * 3;
            var xp5 = Math.Clamp(center + 5, 0, maxX) * 3;

            var o = dx * 3;
            for (var c = 0; c < 3; c++)
            {
                var acc = Half
                    + OddW0 * (midRgb[xm5 + c] + midRgb[xp5 + c])
                    + OddW1 * (midRgb[xm3 + c] + midRgb[xp3 + c])
                    + OddW2 * (midRgb[xm1 + c] + midRgb[xp1 + c])
                    + OddW3 * midRgb[x0 + c];
                dstRow[o + c] = ClampByte(acc >> Shift);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int value) =>
        (uint)value <= 255u ? (byte)value : value < 0 ? (byte)0 : (byte)255;
}
