using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// Float plane arithmetic for watermark work. Colour is libwebp's BT.601 limited-range YUV, since the
/// pages are almost all lossy WebP and the stamp was blended before that encode.
/// </summary>
internal static class WatermarkMath
{
    internal const float Yr = 0.2569f, Yg = 0.5044f, Yb = 0.0980f;
    internal const float Ur = -0.1483f, Ug = -0.2911f, Ub = 0.4394f;
    internal const float Vr = 0.4394f, Vg = -0.3680f, Vb = -0.0715f;

    private static readonly float[] ToYuv =
    [
        Yr, Yg, Yb,
        Ur, Ug, Ub,
        Vr, Vg, Vb,
    ];

    private static readonly float[] FromYuv = Invert(ToYuv);

    public const float WhiteLuma = Yr * 255 + Yg * 255 + Yb * 255 + 16;
    public const float BlackLuma = 16;

    private static float[] Invert(float[] m)
    {
        double a = m[0], b = m[1], c = m[2], d = m[3], e = m[4], f = m[5], g = m[6], h = m[7], i = m[8];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        return
        [
            (float)((e * i - f * h) / det), (float)((c * h - b * i) / det), (float)((b * f - c * e) / det),
            (float)((f * g - d * i) / det), (float)((a * i - c * g) / det), (float)((c * d - a * f) / det),
            (float)((d * h - e * g) / det), (float)((b * g - a * h) / det), (float)((a * e - b * d) / det),
        ];
    }

    /// <summary>Splits interleaved RGB into Y and zero-centred U and V planes.</summary>
    public static void RgbToYuv(ReadOnlySpan<float> rgb, Span<float> y, Span<float> u, Span<float> v)
    {
        var m = ToYuv;
        for (var p = 0; p < y.Length; p++)
        {
            float r = rgb[3 * p], g = rgb[3 * p + 1], b = rgb[3 * p + 2];
            y[p] = m[0] * r + m[1] * g + m[2] * b + 16;
            u[p] = m[3] * r + m[4] * g + m[5] * b;
            v[p] = m[6] * r + m[7] * g + m[8] * b;
        }
    }

    public static float Luma(float r, float g, float b) => Yr * r + Yg * g + Yb * b + 16;

    public static float ChromaU(float r, float g, float b) => Ur * r + Ug * g + Ub * b;

    public static float ChromaV(float r, float g, float b) => Vr * r + Vg * g + Vb * b;

    /// <summary>Joins Y and zero-centred U and V into interleaved RGB, unclamped.</summary>
    public static void YuvToRgb(ReadOnlySpan<float> y, ReadOnlySpan<float> u, ReadOnlySpan<float> v, Span<float> rgb)
    {
        var m = FromYuv;
        for (var p = 0; p < y.Length; p++)
        {
            float yy = y[p] - 16, uu = u[p], vv = v[p];
            rgb[3 * p] = m[0] * yy + m[1] * uu + m[2] * vv;
            rgb[3 * p + 1] = m[3] * yy + m[4] * uu + m[5] * vv;
            rgb[3 * p + 2] = m[6] * yy + m[7] * uu + m[8] * vv;
        }
    }

    /// <summary>2x2 box average on the codec's chroma grid, the last row or column repeated when odd.</summary>
    public static float[] Down2(ReadOnlySpan<float> c, int w, int h, out int dw, out int dh)
    {
        dw = (w + 1) / 2;
        dh = (h + 1) / 2;
        var o = new float[dw * dh];
        for (var y = 0; y < dh; y++)
        {
            var y0 = Math.Min(2 * y, h - 1) * w;
            var y1 = Math.Min(2 * y + 1, h - 1) * w;
            for (var x = 0; x < dw; x++)
            {
                var x0 = Math.Min(2 * x, w - 1);
                var x1 = Math.Min(2 * x + 1, w - 1);
                o[y * dw + x] = 0.25f * (c[y0 + x0] + c[y1 + x0] + c[y0 + x1] + c[y1 + x1]);
            }
        }

        return o;
    }

    /// <summary>libwebp's "fancy" chroma upsampling: 9/3/3/1 at half-sample offsets, cropped to <paramref name="w"/> x <paramref name="h"/>.</summary>
    public static float[] Up2(ReadOnlySpan<float> c, int cw, int ch, int w, int h)
    {
        var o = new float[w * h];
        for (var y = 0; y < h; y++)
        {
            var i = y >> 1;
            var ni = (y & 1) == 0 ? Math.Max(i - 1, 0) : Math.Min(i + 1, ch - 1);
            for (var x = 0; x < w; x++)
            {
                var j = x >> 1;
                var nj = (x & 1) == 0 ? Math.Max(j - 1, 0) : Math.Min(j + 1, cw - 1);
                o[y * w + x] = (9 * c[i * cw + j] + 3 * c[ni * cw + j] + 3 * c[i * cw + nj] + c[ni * cw + nj]) / 16;
            }
        }

        return o;
    }

    /// <summary>Undoes <see cref="Down2"/> of <see cref="Up2"/>, whose kernel is [1, 6, 1] / 8 on each axis.</summary>
    public static float[] Deconv161(float[] l, int w, int h, int iters = 6)
    {
        var x = (float[])l.Clone();
        var tmp = new float[l.Length];
        var conv = new float[l.Length];
        for (var it = 0; it < iters; it++)
        {
            for (var r = 0; r < h; r++)
            {
                for (var q = 0; q < w; q++)
                {
                    var a = x[r * w + Math.Max(q - 1, 0)];
                    var b = x[r * w + Math.Min(q + 1, w - 1)];
                    tmp[r * w + q] = (a + 6 * x[r * w + q] + b) / 8;
                }
            }

            for (var r = 0; r < h; r++)
            {
                var up = Math.Max(r - 1, 0) * w;
                var dn = Math.Min(r + 1, h - 1) * w;
                for (var q = 0; q < w; q++)
                {
                    conv[r * w + q] = (tmp[up + q] + 6 * tmp[r * w + q] + tmp[dn + q]) / 8;
                }
            }

            for (var p = 0; p < x.Length; p++)
            {
                x[p] += l[p] - conv[p];
            }
        }

        return x;
    }

    /// <summary>The codec's 4:2:0 chroma samples behind a decoded full-resolution chroma plane.</summary>
    public static float[] LowresSamples(ReadOnlySpan<float> c, int w, int h, out int dw, out int dh)
    {
        var d = Down2(c, w, h, out dw, out dh);
        return Deconv161(d, dw, dh);
    }

    private static int Reflect101(int i, int n)
    {
        if (n == 1)
        {
            return 0;
        }

        while (i < 0 || i >= n)
        {
            i = i < 0 ? -i : 2 * n - 2 - i;
        }

        return i;
    }

    /// <summary>Normalised k x k box blur with mirrored edges that do not repeat the edge sample.</summary>
    public static void BoxBlur(ReadOnlySpan<float> src, int w, int h, int k, Span<float> dst, Span<float> scratch) =>
        BoxBlurRows(src, w, h, k, dst, scratch, 0, h - 1);

    /// <summary>
    /// Normalised k x k box blur computing only output rows [<paramref name="outMinY"/>, <paramref name="outMaxY"/>],
    /// with row-major SIMD horizontal and vertical passes.
    /// </summary>
    public static unsafe void BoxBlurRows(
        ReadOnlySpan<float> src, int w, int h, int k, Span<float> dst, Span<float> scratch, int outMinY, int outMaxY)
    {
        if (w <= 0 || h <= 0)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(k, 1);
        var required = checked(w * h);
        if (src.Length < required || dst.Length < required || scratch.Length < required)
        {
            throw new ArgumentException("Buffer length is smaller than w * h.");
        }

        outMinY = Math.Max(0, outMinY);
        outMaxY = Math.Min(h - 1, outMaxY);
        if (outMinY > outMaxY)
        {
            return;
        }
        var r = k / 2;
        var inv = 1f / k;
        int hMinY = outMinY < r || h <= r ? 0 : outMinY - r;
        int hMaxY = outMaxY + r >= h || h <= r ? h - 1 : outMaxY + r;

        fixed (float* pSrc = &MemoryMarshal.GetReference(src))
        fixed (float* pScratch = &MemoryMarshal.GetReference(scratch))
        fixed (float* pDst = &MemoryMarshal.GetReference(dst))
        {
            if (k == 5 && w >= 12)
            {
                var vInv = Vector256.Create(inv);
                for (var y = hMinY; y <= hMaxY; y++)
                {
                    var row = pSrc + y * w;
                    var outRow = pScratch + y * w;
                    var r1 = Reflect101(-1, w);
                    var r2 = Reflect101(-2, w);
                    outRow[0] = (row[r2] + row[r1] + row[0] + row[1] + row[2]) * inv;
                    outRow[1] = (row[r1] + row[0] + row[1] + row[2] + row[3]) * inv;

                    var x = 2;
                    var vecEnd = w - 2 - Vector256<float>.Count;
                    if (Avx.IsSupported)
                    {
                        for (; x <= vecEnd; x += Vector256<float>.Count)
                        {
                            var s = Avx.Add(Avx.Add(Avx.LoadVector256(row + x - 2), Avx.LoadVector256(row + x - 1)),
                                Avx.LoadVector256(row + x));
                            s = Avx.Add(s, Avx.Add(Avx.LoadVector256(row + x + 1), Avx.LoadVector256(row + x + 2)));
                            Avx.Store(outRow + x, Avx.Multiply(s, vInv));
                        }
                    }

                    for (; x < w - 2; x++)
                    {
                        outRow[x] = (row[x - 2] + row[x - 1] + row[x] + row[x + 1] + row[x + 2]) * inv;
                    }

                    var rw0 = Reflect101(w, w);
                    var rw1 = Reflect101(w + 1, w);
                    outRow[w - 2] = (row[w - 4] + row[w - 3] + row[w - 2] + row[w - 1] + row[rw0]) * inv;
                    outRow[w - 1] = (row[w - 3] + row[w - 2] + row[w - 1] + row[rw0] + row[rw1]) * inv;
                }

                for (var y = outMinY; y <= outMaxY; y++)
                {
                    var s0 = pScratch + Reflect101(y - 2, h) * w;
                    var s1 = pScratch + Reflect101(y - 1, h) * w;
                    var s2 = pScratch + y * w;
                    var s3 = pScratch + Reflect101(y + 1, h) * w;
                    var s4 = pScratch + Reflect101(y + 2, h) * w;
                    var outRow = pDst + y * w;

                    var x = 0;
                    if (Avx.IsSupported)
                    {
                        var vecEnd = w - Vector256<float>.Count;
                        for (; x <= vecEnd; x += Vector256<float>.Count)
                        {
                            var s = Avx.Add(Avx.Add(Avx.LoadVector256(s0 + x), Avx.LoadVector256(s1 + x)),
                                Avx.LoadVector256(s2 + x));
                            s = Avx.Add(s, Avx.Add(Avx.LoadVector256(s3 + x), Avx.LoadVector256(s4 + x)));
                            Avx.Store(outRow + x, Avx.Multiply(s, vInv));
                        }
                    }

                    for (; x < w; x++)
                    {
                        outRow[x] = (s0[x] + s1[x] + s2[x] + s3[x] + s4[x]) * inv;
                    }
                }

                return;
            }

            // General k horizontal pass with interior/border split
            for (var y = hMinY; y <= hMaxY; y++)
            {
                var row = pSrc + y * w;
                var outRow = pScratch + y * w;
                float s = 0;
                for (var d = -r; d <= r; d++)
                {
                    s += row[Reflect101(d, w)];
                }

                outRow[0] = s * inv;
                if (w >= 2 * r + 2)
                {
                    for (var x = 1; x <= r; x++)
                    {
                        s += row[x + r] - row[Reflect101(x - r - 1, w)];
                        outRow[x] = s * inv;
                    }

                    for (var x = r + 1; x < w - r; x++)
                    {
                        s += row[x + r] - row[x - r - 1];
                        outRow[x] = s * inv;
                    }

                    for (var x = w - r; x < w; x++)
                    {
                        s += row[Reflect101(x + r, w)] - row[x - r - 1];
                        outRow[x] = s * inv;
                    }
                }
                else
                {
                    for (var x = 1; x < w; x++)
                    {
                        s += row[Reflect101(x + r, w)] - row[Reflect101(x - r - 1, w)];
                        outRow[x] = s * inv;
                    }
                }
            }

            // General k row-major vertical pass
            float[]? colHeap = w > 1024 ? new float[w] : null;
            Span<float> colSpan = colHeap is not null ? colHeap : stackalloc float[w];
            colSpan.Clear();
            fixed (float* pCol = &MemoryMarshal.GetReference(colSpan))
            {
                var vInv = Vector256.Create(inv);
                for (var d = -r; d <= r; d++)
                {
                    var sRow = pScratch + Reflect101(outMinY + d, h) * w;
                    var x = 0;
                    if (Avx.IsSupported)
                    {
                        var vecEnd = w - Vector256<float>.Count;
                        for (; x <= vecEnd; x += Vector256<float>.Count)
                        {
                            Avx.Store(pCol + x, Avx.Add(Avx.LoadVector256(pCol + x), Avx.LoadVector256(sRow + x)));
                        }
                    }

                    for (; x < w; x++)
                    {
                        pCol[x] += sRow[x];
                    }
                }

                {
                    var outRow = pDst + outMinY * w;
                    var x = 0;
                    if (Avx.IsSupported)
                    {
                        var vecEnd = w - Vector256<float>.Count;
                        for (; x <= vecEnd; x += Vector256<float>.Count)
                        {
                            Avx.Store(outRow + x, Avx.Multiply(Avx.LoadVector256(pCol + x), vInv));
                        }
                    }

                    for (; x < w; x++)
                    {
                        outRow[x] = pCol[x] * inv;
                    }
                }

                for (var y = outMinY + 1; y <= outMaxY; y++)
                {
                    var addRow = pScratch + Reflect101(y + r, h) * w;
                    var subRow = pScratch + Reflect101(y - r - 1, h) * w;
                    var outRow = pDst + y * w;
                    var x = 0;
                    if (Avx.IsSupported)
                    {
                        var vecEnd = w - Vector256<float>.Count;
                        for (; x <= vecEnd; x += Vector256<float>.Count)
                        {
                            var c = Avx.Add(Avx.LoadVector256(pCol + x),
                                Avx.Subtract(Avx.LoadVector256(addRow + x), Avx.LoadVector256(subRow + x)));
                            Avx.Store(pCol + x, c);
                            Avx.Store(outRow + x, Avx.Multiply(c, vInv));
                        }
                    }

                    for (; x < w; x++)
                    {
                        var c = pCol[x] + (addRow[x] - subRow[x]);
                        pCol[x] = c;
                        outRow[x] = c * inv;
                    }
                }
            }
        }
    }

    /// <summary>Vectorised exp(x) for x &lt;= 0 (accurate to ~3e-7 relative error, 2-3 ULPs; returns 0 below -87.33654).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<float> FastExpNeg(Vector256<float> x)
    {
        var minX = Vector256.Create(-87.33654f);
        var clamped = Avx.Max(x, minX);
        var kf = Avx.RoundToNearestInteger(Avx.Multiply(clamped, Vector256.Create(1.4426950408889634f)));
        var r = Avx.Subtract(
            Avx.Subtract(clamped, Avx.Multiply(kf, Vector256.Create(0.693145751953125f))),
            Avx.Multiply(kf, Vector256.Create(1.428606765330187e-6f)));
        var p = Vector256.Create(1f / 720f);
        p = Avx.Add(Avx.Multiply(p, r), Vector256.Create(1f / 120f));
        p = Avx.Add(Avx.Multiply(p, r), Vector256.Create(1f / 24f));
        p = Avx.Add(Avx.Multiply(p, r), Vector256.Create(1f / 6f));
        p = Avx.Add(Avx.Multiply(p, r), Vector256.Create(0.5f));
        p = Avx.Add(Avx.Multiply(p, r), Vector256.Create(1f));
        p = Avx.Add(Avx.Multiply(p, r), Vector256.Create(1f));
        var ki = Avx.ConvertToVector256Int32(kf);
        var pow2 = Avx2.ShiftLeftLogical(Avx2.Add(ki, Vector256.Create(127)), 23).AsSingle();
        var res = Avx.Multiply(p, pow2);
        return Avx.And(res, Vector256.GreaterThan(x, minX));
    }

    public static int Mirror(int i, int n) => Reflect101(i, n);

    /// <summary>Separable Gaussian blur with a 3-sigma radius and mirrored edges.</summary>
    public static unsafe float[] Gaussian(float[] a, int w, int h, float sigma)
    {
        var r = (int)MathF.Ceiling(3 * sigma);
        var k = new float[2 * r + 1];
        float sum = 0;
        for (var i = -r; i <= r; i++)
        {
            k[i + r] = MathF.Exp(-i * i / (2 * sigma * sigma));
            sum += k[i + r];
        }

        for (var i = 0; i < k.Length; i++)
        {
            k[i] /= sum;
        }

        var tmp = new float[w * h];
        var o = new float[w * h];
        var kr = k[r];

        fixed (float* pA = a)
        fixed (float* pTmp = tmp)
        fixed (float* pO = o)
        {
            var canSplitX = w >= 2 * r + 1;
            var vKr = Vector256.Create(kr);
            for (var y = 0; y < h; y++)
            {
                var srcRow = pA + y * w;
                var dstRow = pTmp + y * w;
                if (!canSplitX)
                {
                    for (var x = 0; x < w; x++)
                    {
                        float s = 0;
                        for (var i = -r; i <= r; i++)
                        {
                            s += k[i + r] * srcRow[Reflect101(x + i, w)];
                        }

                        dstRow[x] = s;
                    }

                    continue;
                }

                for (var x = 0; x < r; x++)
                {
                    float s = kr * srcRow[x];
                    for (var i = 1; i <= r; i++)
                    {
                        s += k[r + i] * (srcRow[Reflect101(x - i, w)] + srcRow[x + i]);
                    }

                    dstRow[x] = s;
                }

                var xi = r;
                if (Avx.IsSupported)
                {
                    var vecEnd = w - r - Vector256<float>.Count;
                    for (; xi <= vecEnd; xi += Vector256<float>.Count)
                    {
                        var acc = Avx.Multiply(vKr, Avx.LoadVector256(srcRow + xi));
                        for (var i = 1; i <= r; i++)
                        {
                            var pair = Avx.Add(Avx.LoadVector256(srcRow + xi - i), Avx.LoadVector256(srcRow + xi + i));
                            acc = Avx.Add(acc, Avx.Multiply(Vector256.Create(k[r + i]), pair));
                        }

                        Avx.Store(dstRow + xi, acc);
                    }
                }

                for (; xi < w - r; xi++)
                {
                    float s = kr * srcRow[xi];
                    for (var i = 1; i <= r; i++)
                    {
                        s += k[r + i] * (srcRow[xi - i] + srcRow[xi + i]);
                    }

                    dstRow[xi] = s;
                }

                for (var x = w - r; x < w; x++)
                {
                    float s = kr * srcRow[x];
                    for (var i = 1; i <= r; i++)
                    {
                        s += k[r + i] * (srcRow[x - i] + srcRow[Reflect101(x + i, w)]);
                    }

                    dstRow[x] = s;
                }
            }

            Span<int> rowMinus = r <= 64 ? stackalloc int[r + 1] : new int[r + 1];
            Span<int> rowPlus = r <= 64 ? stackalloc int[r + 1] : new int[r + 1];
            for (var y = 0; y < h; y++)
            {
                for (var i = 1; i <= r; i++)
                {
                    rowMinus[i] = Reflect101(y - i, h) * w;
                    rowPlus[i] = Reflect101(y + i, h) * w;
                }

                var cRow = pTmp + y * w;
                var outRow = pO + y * w;
                var x = 0;
                if (Avx.IsSupported)
                {
                    var vecEnd = w - Vector256<float>.Count;
                    for (; x <= vecEnd; x += Vector256<float>.Count)
                    {
                        var acc = Avx.Multiply(vKr, Avx.LoadVector256(cRow + x));
                        for (var i = 1; i <= r; i++)
                        {
                            var pair = Avx.Add(Avx.LoadVector256(pTmp + rowMinus[i] + x), Avx.LoadVector256(pTmp + rowPlus[i] + x));
                            acc = Avx.Add(acc, Avx.Multiply(Vector256.Create(k[r + i]), pair));
                        }

                        Avx.Store(outRow + x, acc);
                    }
                }

                for (; x < w; x++)
                {
                    float s = kr * cRow[x];
                    for (var i = 1; i <= r; i++)
                    {
                        s += k[r + i] * (pTmp[rowMinus[i] + x] + pTmp[rowPlus[i] + x]);
                    }

                    outRow[x] = s;
                }
            }
        }

        return o;
    }
}
