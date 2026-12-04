namespace Maki.Core.Images.Watermarks;

/// <summary>
/// Float plane arithmetic for watermark work. Colour is libwebp's BT.601 limited-range YUV, since the
/// pages are almost all lossy WebP and the stamp was blended before that encode.
/// </summary>
internal static class WatermarkMath
{
    private const float Yr = 0.2569f, Yg = 0.5044f, Yb = 0.0980f;
    private const float Ur = -0.1483f, Ug = -0.2911f, Ub = 0.4394f;
    private const float Vr = 0.4394f, Vg = -0.3680f, Vb = -0.0715f;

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
    public static void BoxBlur(ReadOnlySpan<float> src, int w, int h, int k, Span<float> dst, Span<float> scratch)
    {
        var r = k / 2;
        var inv = 1f / k;
        for (var y = 0; y < h; y++)
        {
            var row = src.Slice(y * w, w);
            float s = 0;
            for (var d = -r; d <= r; d++)
            {
                s += row[Reflect101(d, w)];
            }

            scratch[y * w] = s * inv;
            for (var x = 1; x < w; x++)
            {
                s += row[Reflect101(x + r, w)] - row[Reflect101(x - r - 1, w)];
                scratch[y * w + x] = s * inv;
            }
        }

        for (var x = 0; x < w; x++)
        {
            float s = 0;
            for (var d = -r; d <= r; d++)
            {
                s += scratch[Reflect101(d, h) * w + x];
            }

            dst[x] = s * inv;
            for (var y = 1; y < h; y++)
            {
                s += scratch[Reflect101(y + r, h) * w + x] - scratch[Reflect101(y - r - 1, h) * w + x];
                dst[y * w + x] = s * inv;
            }
        }
    }

    public static int Mirror(int i, int n) => Reflect101(i, n);

    /// <summary>Separable Gaussian blur with a 3-sigma radius and mirrored edges.</summary>
    public static float[] Gaussian(float[] a, int w, int h, float sigma)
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
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                float s = 0;
                for (var i = -r; i <= r; i++)
                {
                    s += k[i + r] * a[y * w + Reflect101(x + i, w)];
                }

                tmp[y * w + x] = s;
            }
        }

        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                float s = 0;
                for (var i = -r; i <= r; i++)
                {
                    s += k[i + r] * tmp[Reflect101(y + i, h) * w + x];
                }

                o[y * w + x] = s;
            }
        }

        return o;
    }
}
