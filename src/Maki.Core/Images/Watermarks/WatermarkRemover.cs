using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// Takes a learned translucent stamp back out of a decoded page. The blend is undone in YUV, with the
/// chroma solved on the codec's 4:2:0 samples, then the codec noise the inverse amplified (about 1.8x
/// at opacity 0.45) is filtered inside the stamp only, with a non-local means that knows how much noise
/// each pixel carries. Measured on 174 real marks (git-ignored <c>research/watermarks/2026-12-01-side-by-side</c>).
/// </summary>
public static class WatermarkRemover
{
    private const float Tiny = 0.03f;

    private const int ChromaRadius = 6;
    private const int ChromaSpan = 2 * ChromaRadius + 1;
    private const int ChromaRangeLutSize = 2048;
    private const float ChromaRangeLutScale = 32f; // covers |dl| in [0, 64)
    private static readonly float[] ChromaSpatial = BuildChromaSpatial();
    private static readonly float[] ChromaSpatialVecA = BuildChromaSpatialVec(firstHalf: true);
    private static readonly float[] ChromaSpatialVecB = BuildChromaSpatialVec(firstHalf: false);
    private static readonly float[] ChromaRangeLut = BuildChromaRangeLut();

    private static float[] BuildChromaSpatial()
    {
        var table = new float[ChromaSpan * ChromaSpan];
        for (var dy = -ChromaRadius; dy <= ChromaRadius; dy++)
        {
            for (var dx = -ChromaRadius; dx <= ChromaRadius; dx++)
            {
                table[(dy + ChromaRadius) * ChromaSpan + (dx + ChromaRadius)] = MathF.Exp(-(dx * dx + dy * dy) / 18f);
            }
        }

        return table;
    }

    private static float[] BuildChromaSpatialVec(bool firstHalf)
    {
        // Two 8-wide vectors cover dx in [-6..+6]:
        // A covers dx = -6..+1 (offsets 0..7); B is loaded at px - 1 and masks out dx = -1..+1 (lanes 0..2 = 0, lanes 3..7 = dx +2..+6).
        var table = new float[ChromaSpan * 8];
        for (var row = 0; row < ChromaSpan; row++)
        {
            var srcRow = row * ChromaSpan;
            var dstRow = row * 8;
            if (firstHalf)
            {
                for (var i = 0; i < 8; i++)
                {
                    table[dstRow + i] = ChromaSpatial[srcRow + i];
                }
            }
            else
            {
                for (var i = 3; i < 8; i++)
                {
                    table[dstRow + i] = ChromaSpatial[srcRow + i + 5];
                }
            }
        }

        return table;
    }

    private static float[] BuildChromaRangeLut()
    {
        var lut = new float[ChromaRangeLutSize + 1];
        for (var i = 0; i <= ChromaRangeLutSize; i++)
        {
            var dl = i / ChromaRangeLutScale;
            lut[i] = MathF.Exp(-(dl * dl) / 72f);
        }

        return lut;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float LookupChromaRange(float dl)
    {
        var pos = MathF.Abs(dl) * ChromaRangeLutScale;
        var idx = (int)pos;
        if ((uint)idx >= ChromaRangeLutSize)
        {
            return 0f;
        }

        var frac = pos - idx;
        var a = ChromaRangeLut[idx];
        return a + (ChromaRangeLut[idx + 1] - a) * frac;
    }

    /// <summary>
    /// Removes the stamp whose box has its top-left corner at (<paramref name="x"/>, <paramref name="y"/>)
    /// from an interleaved 8-bit RGB page, in place. A box that runs off the page is cut to it. False when
    /// nothing of it is on the page.
    /// </summary>
    public static bool Remove(byte[] rgb, int width, int height, WatermarkTemplate template, int x, int y) =>
        Remove(rgb.AsSpan(), width, height, template, x, y);

    /// <inheritdoc cref="Remove(byte[], int, int, WatermarkTemplate, int, int)"/>
    public static bool Remove(Span<byte> rgb, int width, int height, WatermarkTemplate template, int x, int y)
    {
        int cx = Math.Max(0, -x), cy = Math.Max(0, -y);
        var cw = Math.Min(template.Width, width - x) - cx;
        var ch = Math.Min(template.Height, height - y) - cy;
        if (cw < 8 || ch < 8)
        {
            return false;
        }

        var t = template.Crop(cx, cy, cw, ch);
        x += cx;
        y += cy;
        t = t.Shifted(x & 1, y & 1);
        x -= x & 1;
        y -= y & 1;

        var crop = new float[t.Width * t.Height * 3];
        for (var r = 0; r < t.Height; r++)
        {
            var src = ((y + r) * width + x) * 3;
            for (var i = 0; i < t.Width * 3; i++)
            {
                crop[r * t.Width * 3 + i] = rgb[src + i];
            }
        }

        var o = RemoveCrop(crop, t);
        for (var r = 0; r < t.Height; r++)
        {
            var dst = ((y + r) * width + x) * 3;
            for (var c = 0; c < t.Width; c++)
            {
                if (!t.Support[r * t.Width + c])
                {
                    continue;
                }

                var i = (r * t.Width + c) * 3;
                if (!float.IsFinite(o[i]) || !float.IsFinite(o[i + 1]) || !float.IsFinite(o[i + 2]))
                {
                    continue;
                }

                for (var k = 0; k < 3; k++)
                {
                    rgb[dst + c * 3 + k] = (byte)Math.Clamp(MathF.Round(o[i + k]), 0, 255);
                }
            }
        }

        return true;
    }

    /// <summary>The cleaned crop for a crop of exactly the template's box, which starts on the chroma grid.</summary>
    internal static float[] RemoveCrop(float[] crop, WatermarkTemplate t)
    {
        var inv = Invert(crop, t);
        var o = CleanupNlm(inv, t, h: 1f, rad: 7, prad: 2, conf: 2f, iters: 2);
        o = SettleChroma(o, t);
        return RestoreGrain(o, t);
    }

    /// <summary>
    /// The inverse's chroma is least sure where the stamp's own chroma is strong or changes fast: the
    /// 4:2:0 samples there mix the stamp with the art, and a thin dark line under a red letter edge came
    /// out magenta. Each stamp pixel takes its chroma from neighbours of similar luma, weighted by how
    /// sure their chroma is; pixels off the stamp are sure.
    /// </summary>
    internal static unsafe float[] SettleChroma(float[] rgb, WatermarkTemplate t)
    {
        int w = t.Width, h = t.Height, n = w * h;
        float[] y = new float[n], u = new float[n], v = new float[n];
        WatermarkMath.RgbToYuv(rgb, y, u, v);
        var support = t.Support;
        var du = t.DU;
        var dv = t.DV;

        var conf = ArrayPool<float>.Shared.Rent(n);
        try
        {
            for (var py = 0; py < h; py++)
            {
                int ym = WatermarkMath.Mirror(py - 1, h) * w, y0 = py * w, yp = WatermarkMath.Mirror(py + 1, h) * w;
                for (var px = 0; px < w; px++)
                {
                    var p = y0 + px;
                    if (!support[p])
                    {
                        conf[p] = 1f;
                        continue;
                    }

                    int xm = WatermarkMath.Mirror(px - 1, w), xp = WatermarkMath.Mirror(px + 1, w);
                    var ux = du[ym + xp] - du[ym + xm] + 2 * (du[y0 + xp] - du[y0 + xm]) + du[yp + xp] - du[yp + xm];
                    var uy = du[yp + xm] - du[ym + xm] + 2 * (du[yp + px] - du[ym + px]) + du[yp + xp] - du[ym + xp];
                    var vx = dv[ym + xp] - dv[ym + xm] + 2 * (dv[y0 + xp] - dv[y0 + xm]) + dv[yp + xp] - dv[yp + xm];
                    var vy = dv[yp + xm] - dv[ym + xm] + 2 * (dv[yp + px] - dv[ym + px]) + dv[yp + xp] - dv[ym + xp];
                    var g = (MathF.Abs(ux) + MathF.Abs(uy) + MathF.Abs(vx) + MathF.Abs(vy)) / 8f;
                    var amp = MathF.Abs(du[p]) + MathF.Abs(dv[p]);
                    conf[p] = 1f / (1f + g * g / 4f) / (1f + amp * amp / 900f) * 0.5f;
                }
            }

            const int r = ChromaRadius;
            float[] uo = (float[])u.Clone(), vo = (float[])v.Clone();
            // Multiply u and v by conf in place; uo/vo retain the unmodified non-support values.
            for (var p = 0; p < n; p++)
            {
                var c = conf[p];
                u[p] *= c;
                v[p] *= c;
            }

            var invTwoSr2 = Vector256.Create(-1f / 72f);
            var useAvx2 = Avx2.IsSupported;

            fixed (float* pY = y)
            fixed (float* pCu = u)
            fixed (float* pCv = v)
            fixed (float* pConf = conf)
            fixed (float* pSp = ChromaSpatial)
            fixed (float* pSpA = ChromaSpatialVecA)
            fixed (float* pSpB = ChromaSpatialVecB)
            {
                for (var py = 0; py < h; py++)
                {
                    var qy0 = Math.Max(0, py - r);
                    var qy1 = Math.Min(h - 1, py + r);
                    var rowOff = py * w;
                    for (var px = 0; px < w; px++)
                    {
                        var p = rowOff + px;
                        if (!support[p])
                        {
                            continue;
                        }

                        var yp = pY[p];
                        float su, sv, sw;
                        if (useAvx2 && px >= r && px + r < w)
                        {
                            var vYp = Vector256.Create(yp);
                            var vSu = Vector256<float>.Zero;
                            var vSv = Vector256<float>.Zero;
                            var vSw = Vector256<float>.Zero;
                            var xA = px - r;
                            var xB = px - 1;
                            for (var qy = qy0; qy <= qy1; qy++)
                            {
                                var qRow = qy * w;
                                var spIdx = (qy - py + r) * 8;

                                var dlA = Avx.Subtract(Avx.LoadVector256(pY + qRow + xA), vYp);
                                var wA = Avx.Multiply(Avx.LoadVector256(pSpA + spIdx),
                                    WatermarkMath.FastExpNeg(Avx.Multiply(Avx.Multiply(dlA, dlA), invTwoSr2)));
                                vSu = Avx.Add(vSu, Avx.Multiply(wA, Avx.LoadVector256(pCu + qRow + xA)));
                                vSv = Avx.Add(vSv, Avx.Multiply(wA, Avx.LoadVector256(pCv + qRow + xA)));
                                vSw = Avx.Add(vSw, Avx.Multiply(wA, Avx.LoadVector256(pConf + qRow + xA)));

                                var dlB = Avx.Subtract(Avx.LoadVector256(pY + qRow + xB), vYp);
                                var wB = Avx.Multiply(Avx.LoadVector256(pSpB + spIdx),
                                    WatermarkMath.FastExpNeg(Avx.Multiply(Avx.Multiply(dlB, dlB), invTwoSr2)));
                                vSu = Avx.Add(vSu, Avx.Multiply(wB, Avx.LoadVector256(pCu + qRow + xB)));
                                vSv = Avx.Add(vSv, Avx.Multiply(wB, Avx.LoadVector256(pCv + qRow + xB)));
                                vSw = Avx.Add(vSw, Avx.Multiply(wB, Avx.LoadVector256(pConf + qRow + xB)));
                            }

                            su = Vector256.Sum(vSu);
                            sv = Vector256.Sum(vSv);
                            sw = Vector256.Sum(vSw);
                        }
                        else
                        {
                            su = 0;
                            sv = 0;
                            sw = 0;
                            var qx0 = Math.Max(0, px - r);
                            var qx1 = Math.Min(w - 1, px + r);
                            for (var qy = qy0; qy <= qy1; qy++)
                            {
                                var qRow = qy * w;
                                var spRow = pSp + (qy - py + r) * ChromaSpan + (r - px);
                                for (var qx = qx0; qx <= qx1; qx++)
                                {
                                    var q = qRow + qx;
                                    var wr = spRow[qx] * LookupChromaRange(pY[q] - yp);
                                    su += wr * pCu[q];
                                    sv += wr * pCv[q];
                                    sw += wr * pConf[q];
                                }
                            }
                        }

                        if (sw > 0)
                        {
                            uo[p] = su / sw;
                            vo[p] = sv / sw;
                        }
                    }
                }
            }

            var o = new float[n * 3];
            WatermarkMath.YuvToRgb(y, uo, vo, o);
            for (var p = 0; p < n; p++)
            {
                if (!support[p])
                {
                    o[3 * p] = rgb[3 * p];
                    o[3 * p + 1] = rgb[3 * p + 1];
                    o[3 * p + 2] = rgb[3 * p + 2];
                }
            }

            return o;
        }
        finally
        {
            ArrayPool<float>.Shared.Return(conf);
        }
    }

    /// <summary>
    /// The noise filter also flattens real grain (grass, paper texture, film noise) the page has around the
    /// stamp. Where the flat parts of the surroundings carry more fine, directionless texture than the
    /// flat parts of the cleaned stamp area, matching synthetic grain makes up the difference there. Lines
    /// and patterns (blinds, ruled paper, windows) are left alone: copying or faking those reads worse
    /// than a smooth patch.
    /// </summary>
    internal static float[] RestoreGrain(float[] rgb, WatermarkTemplate t)
    {
        int w = t.Width, h = t.Height, n = w * h;
        float[] y = new float[n], u = new float[n], v = new float[n];
        WatermarkMath.RgbToYuv(rgb, y, u, v);
        var smooth = WatermarkMath.Gaussian(y, w, h, 1f);
        var hf = new float[n];
        for (var p = 0; p < n; p++)
        {
            hf[p] = y[p] - smooth[p];
        }

        var edge = WatermarkFinder.Gradient(WatermarkMath.Gaussian(y, w, h, 1.5f), w, h);
        var (gx, gy) = WatermarkFinder.Sobel(hf, w, h);
        var support = t.Support;
        var horiz = ArrayPool<bool>.Shared.Rent(n);
        var nearSupport = ArrayPool<bool>.Shared.Rent(n);
        try
        {
            Array.Clear(horiz, 0, n);
            Array.Clear(nearSupport, 0, n);
            for (var py = 0; py < h; py++)
            {
                var row = py * w;
                for (var px = 0; px < w; px++)
                {
                    if (!support[row + px])
                    {
                        continue;
                    }

                    var x0 = Math.Max(0, px - 2);
                    var x1 = Math.Min(w - 1, px + 2);
                    for (var xx = x0; xx <= x1; xx++)
                    {
                        horiz[row + xx] = true;
                    }
                }
            }

            for (var py = 0; py < h; py++)
            {
                var y0 = Math.Max(0, py - 2);
                var y1 = Math.Min(h - 1, py + 2);
                var dstRow = py * w;
                for (var yy = y0; yy <= y1; yy++)
                {
                    var srcRow = yy * w;
                    for (var px = 0; px < w; px++)
                    {
                        if (horiz[srcRow + px])
                        {
                            nearSupport[dstRow + px] = true;
                        }
                    }
                }
            }

            float[]? noise = null;
            float nsd = 0;
            const int band = 32;
            const float flatEdge = 12f;
            var ctx = new float[Math.Min(n, (band * 2) * h)];
            var inside = new float[Math.Min(n, band * h)];
            var changed = false;
            for (var b0 = 0; b0 < w; b0 += band)
            {
                var b1 = Math.Min(w, b0 + band);
                var ctxCount = 0;
                var insideCount = 0;
                double jxx = 0, jyy = 0, jxy = 0;
                var px0 = Math.Max(0, b0 - band / 2);
                var px1 = Math.Min(w, b1 + band / 2);
                for (var py = 0; py < h; py++)
                {
                    var rowOff = py * w;
                    for (var px = px0; px < px1; px++)
                    {
                        var p = rowOff + px;
                        if (edge[p] > flatEdge)
                        {
                            continue;
                        }

                        if (!nearSupport[p])
                        {
                            ctx[ctxCount++] = hf[p];
                            var gxp = gx[p];
                            var gyp = gy[p];
                            jxx += gxp * gxp;
                            jyy += gyp * gyp;
                            jxy += gxp * gyp;
                        }
                        else if (support[p] && px >= b0 && px < b1)
                        {
                            inside[insideCount++] = hf[p];
                        }
                    }
                }

                if (ctxCount < 96 || insideCount < 32)
                {
                    continue;
                }

                var coherence = Math.Sqrt((jxx - jyy) * (jxx - jyy) + 4 * jxy * jxy) / Math.Max(1e-6, jxx + jyy);
                var sc = Mad(ctx.AsSpan(0, ctxCount));
                var si = Mad(inside.AsSpan(0, insideCount));
                if (coherence > 0.3 || sc < 1.2f || sc <= si * 1.15f)
                {
                    continue;
                }

                if (noise is null)
                {
                    var seed = 2166136261u;
                    noise = new float[n];
                    for (var p = 0; p < n; p++)
                    {
                        seed = (seed ^ (uint)p) * 16777619u;
                        seed ^= seed >> 13;
                        seed *= 0x5bd1e995u;
                        noise[p] = (seed >> 8) / 16777216f - 0.5f;
                    }

                    noise = WatermarkMath.Gaussian(noise, w, h, 0.6f);
                    double sumSq = 0;
                    for (var p = 0; p < n; p++)
                    {
                        sumSq += noise[p] * noise[p];
                    }

                    nsd = MathF.Sqrt((float)(sumSq / n));
                }

                var amp = MathF.Sqrt(sc * sc - si * si) / nsd;
                for (var py = 0; py < h; py++)
                {
                    var rowOff = py * w;
                    for (var px = b0; px < b1; px++)
                    {
                        var p = rowOff + px;
                        if (!support[p])
                        {
                            continue;
                        }

                        var flat = Math.Clamp(1.5f - edge[p] / flatEdge, 0, 1);
                        if (flat > 0)
                        {
                            y[p] += amp * flat * noise[p];
                            changed = true;
                        }
                    }
                }
            }

            if (!changed)
            {
                return rgb;
            }

            var o = new float[n * 3];
            WatermarkMath.YuvToRgb(y, u, v, o);
            for (var p = 0; p < n; p++)
            {
                if (!support[p])
                {
                    o[3 * p] = rgb[3 * p];
                    o[3 * p + 1] = rgb[3 * p + 1];
                    o[3 * p + 2] = rgb[3 * p + 2];
                }
            }

            return o;
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(horiz);
            ArrayPool<bool>.Shared.Return(nearSupport);
        }
    }

    private static float Mad(Span<float> s)
    {
        s.Sort();
        var med = s[s.Length / 2];
        for (var i = 0; i < s.Length; i++)
        {
            s[i] = MathF.Abs(s[i] - med);
        }

        s.Sort();
        return s[s.Length / 2] * 1.4826f;
    }

    /// <summary>
    /// Decoder clamping at 0 and 255 censors the codec noise; a clamped pixel's true value is beyond the
    /// bound by 0.8 sigma on average, so it is moved there before the inverse.
    /// </summary>
    private static float[] Declip(float[] crop, WatermarkTemplate t)
    {
        var o = (float[])crop.Clone();
        for (var p = 0; p < t.Support.Length; p++)
        {
            if (!t.Support[p])
            {
                continue;
            }

            var so = MathF.Max(1f, t.Noise[p] * (1 - t.AY[p])) * 0.8f;
            for (var k = 0; k < 3; k++)
            {
                var v = o[3 * p + k];
                if (v >= 254.5f)
                {
                    o[3 * p + k] = v + so;
                }
                else if (v <= 0.5f)
                {
                    o[3 * p + k] = v - so;
                }
            }
        }

        return o;
    }

    internal static float[] Invert(float[] crop, WatermarkTemplate t)
    {
        int w = t.Width, h = t.Height, n = w * h;
        var src = Declip(crop, t);
        float[] y = new float[n], u = new float[n], v = new float[n];
        WatermarkMath.RgbToYuv(src, y, u, v);
        var yb = new float[n];
        for (var p = 0; p < n; p++)
        {
            yb[p] = (y[p] - t.DY[p]) / MathF.Max(Tiny, 1 - t.AY[p]);
        }

        var al = WatermarkMath.Down2(t.AY, w, h, out var dw, out var dh);
        float[] Solve(float[] c, float[] d)
        {
            var lc = WatermarkMath.LowresSamples(c, w, h, out _, out _);
            var ld = WatermarkMath.LowresSamples(d, w, h, out _, out _);
            var l = new float[lc.Length];
            for (var p = 0; p < l.Length; p++)
            {
                l[p] = (lc[p] - ld[p]) / MathF.Max(Tiny, 1 - al[p]);
            }

            return WatermarkMath.Up2(l, dw, dh, w, h);
        }

        var ub = Solve(u, t.DU);
        var vb = Solve(v, t.DV);
        var o = new float[n * 3];
        WatermarkMath.YuvToRgb(yb, ub, vb, o);
        for (var p = 0; p < n; p++)
        {
            if (!t.Support[p])
            {
                o[3 * p] = crop[3 * p];
                o[3 * p + 1] = crop[3 * p + 1];
                o[3 * p + 2] = crop[3 * p + 2];
            }
        }

        return o;
    }

    /// <summary>
    /// Confidence-weighted non-local means written inside the stamp only. Patch distances discount the
    /// noise both patches are expected to carry, and pixels outside the stamp, which the inverse did not
    /// amplify, weigh more as sources.
    /// </summary>
    internal static unsafe float[] CleanupNlm(float[] o, WatermarkTemplate t, float h, int rad, int prad, float conf, int iters)
    {
        int w = t.Width, hh = t.Height, n = w * hh, k = 2 * prad + 1;
        var support = t.Support;

        var supMinY = hh;
        var supMaxY = -1;
        var rowSupMinX = new int[hh];
        var rowSupMaxX = new int[hh];
        for (var r = 0; r < hh; r++)
        {
            int minX = w, maxX = -1;
            var rowOff = r * w;
            for (var c = 0; c < w; c++)
            {
                if (support[rowOff + c])
                {
                    if (c < minX) minX = c;
                    maxX = c;
                }
            }

            rowSupMinX[r] = minX;
            rowSupMaxX[r] = maxX;
            if (maxX >= 0)
            {
                if (r < supMinY) supMinY = r;
                supMaxY = r;
            }
        }

        if (supMaxY < 0)
        {
            return (float[])o.Clone();
        }

        int blurMinY = supMinY < prad || hh <= prad ? 0 : supMinY - prad;
        int blurMaxY = supMaxY + prad >= hh || hh <= prad ? hh - 1 : supMaxY + prad;

        var sig2 = new float[n];
        var srcConf = new float[n];
        var invConf = 1f / conf;
        for (var p = 0; p < n; p++)
        {
            var s = support[p] ? MathF.Max(t.Noise[p], 0.75f) : 0f;
            sig2[p] = s * s;
            var sc = s * invConf;
            srcConf[p] = 1f / (1f + sc * sc);
        }

        var scratch = new float[n];
        var s2 = new float[n];
        WatermarkMath.BoxBlur(sig2, w, hh, k, s2, scratch);

        var xr = new float[n];
        var xg = new float[n];
        var xb = new float[n];
        for (var p = 0; p < n; p++)
        {
            xr[p] = o[3 * p];
            xg[p] = o[3 * p + 1];
            xb[p] = o[3 * p + 2];
        }

        var numR = new float[n];
        var numG = new float[n];
        var numB = new float[n];
        var den = new float[n];
        var diff = new float[n];
        var d2 = new float[n];
        var mx = new int[w];
        var h2 = h * h;
        var invH2 = -1f / h2;
        var invK2 = 1f / (k * k);
        var useAvx2 = Avx2.IsSupported;
        var vThird = Vector256.Create(1f / 3f);
        var vFour = Vector256.Create(4f);
        var vZero = Vector256<float>.Zero;
        var vInvH2 = Vector256.Create(invH2);

        fixed (float* pXr = xr)
        fixed (float* pXg = xg)
        fixed (float* pXb = xb)
        fixed (float* pNumR = numR)
        fixed (float* pNumG = numG)
        fixed (float* pNumB = numB)
        fixed (float* pDen = den)
        fixed (float* pDiff = diff)
        fixed (float* pD2 = d2)
        fixed (float* pS2 = s2)
        fixed (float* pSig2 = sig2)
        fixed (float* pSrcConf = srcConf)
        {
            for (var it = 0; it < iters; it++)
            {
                Array.Clear(numR);
                Array.Clear(numG);
                Array.Clear(numB);
                Array.Clear(den);

                for (var dy = -rad; dy <= rad; dy++)
                {
                    var minIntR = Math.Max(prad, prad - dy);
                    var maxIntR = Math.Min(hh - 1 - prad, hh - 1 - prad - dy);

                    for (var dx = -rad; dx <= rad; dx++)
                    {
                        if (dy == 0 && dx == 0)
                        {
                            for (var r = supMinY; r <= supMaxY; r++)
                            {
                                var cEnd = rowSupMaxX[r];
                                if (cEnd < 0)
                                {
                                    continue;
                                }

                                var rowOff = r * w;
                                for (var c = rowSupMinX[r]; c <= cEnd; c++)
                                {
                                    var p = rowOff + c;
                                    var wt = pSrcConf[p];
                                    pNumR[p] += wt * pXr[p];
                                    pNumG[p] += wt * pXg[p];
                                    pNumB[p] += wt * pXb[p];
                                    pDen[p] += wt;
                                }
                            }

                            continue;
                        }

                        var intCStart = Math.Max(0, -dx);
                        var intCEnd = Math.Min(w, w - dx);
                        for (var c = 0; c < intCStart; c++)
                        {
                            mx[c] = WatermarkMath.Mirror(c + dx, w);
                        }

                        for (var c = intCEnd; c < w; c++)
                        {
                            mx[c] = WatermarkMath.Mirror(c + dx, w);
                        }

                        // Compute squared pixel differences only on rows needed by BoxBlurRows
                        for (var r = blurMinY; r <= blurMaxY; r++)
                        {
                            var rr = WatermarkMath.Mirror(r + dy, hh);
                            var dstRow = r * w;
                            var srcRow = rr * w;

                            for (var c = 0; c < intCStart; c++)
                            {
                                var src = srcRow + mx[c];
                                var dst = dstRow + c;
                                float e0 = pXr[dst] - pXr[src], e1 = pXg[dst] - pXg[src], e2 = pXb[dst] - pXb[src];
                                pDiff[dst] = (e0 * e0 + e1 * e1 + e2 * e2) * (1f / 3f);
                            }

                            var ci = intCStart;
                            if (useAvx2)
                            {
                                var vecEnd = intCEnd - Vector256<float>.Count;
                                for (; ci <= vecEnd; ci += Vector256<float>.Count)
                                {
                                    var dst = dstRow + ci;
                                    var src = srcRow + ci + dx;
                                    var e0 = Avx.Subtract(Avx.LoadVector256(pXr + dst), Avx.LoadVector256(pXr + src));
                                    var e1 = Avx.Subtract(Avx.LoadVector256(pXg + dst), Avx.LoadVector256(pXg + src));
                                    var e2 = Avx.Subtract(Avx.LoadVector256(pXb + dst), Avx.LoadVector256(pXb + src));
                                    var d = Avx.Multiply(
                                        Avx.Add(Avx.Add(Avx.Multiply(e0, e0), Avx.Multiply(e1, e1)), Avx.Multiply(e2, e2)),
                                        vThird);
                                    Avx.Store(pDiff + dst, d);
                                }
                            }

                            for (; ci < intCEnd; ci++)
                            {
                                var dst = dstRow + ci;
                                var src = srcRow + ci + dx;
                                float e0 = pXr[dst] - pXr[src], e1 = pXg[dst] - pXg[src], e2 = pXb[dst] - pXb[src];
                                pDiff[dst] = (e0 * e0 + e1 * e1 + e2 * e2) * (1f / 3f);
                            }

                            for (var c = intCEnd; c < w; c++)
                            {
                                var src = srcRow + mx[c];
                                var dst = dstRow + c;
                                float e0 = pXr[dst] - pXr[src], e1 = pXg[dst] - pXg[src], e2 = pXb[dst] - pXb[src];
                                pDiff[dst] = (e0 * e0 + e1 * e1 + e2 * e2) * (1f / 3f);
                            }
                        }

                        WatermarkMath.BoxBlurRows(diff, w, hh, k, d2, scratch, supMinY, supMaxY);

                        // Interior region where BoxBlur(shifted sig2)[r, c] == s2[r + dy, c + dx] exactly.
                        var minIntC = Math.Max(prad, prad - dx);
                        var maxIntC = Math.Min(w - 1 - prad, w - 1 - prad - dx);

                        for (var r = supMinY; r <= supMaxY; r++)
                        {
                            var cMin = rowSupMinX[r];
                            var cMax = rowSupMaxX[r];
                            if (cMax < 0)
                            {
                                continue;
                            }

                            var rowOff = r * w;
                            var rr = WatermarkMath.Mirror(r + dy, hh);
                            var srcRow = rr * w;
                            var rowInterior = r >= minIntR && r <= maxIntR;

                            if (rowInterior && minIntC <= maxIntC)
                            {
                                var fastStart = Math.Max(cMin, minIntC);
                                var fastEnd = Math.Min(cMax, maxIntC);

                                for (var c = cMin; c < fastStart; c++)
                                {
                                    var p = rowOff + c;
                                    if (!support[p])
                                    {
                                        continue;
                                    }

                                    var sc = c >= intCStart && c < intCEnd ? c + dx : mx[c];
                                    var src = srcRow + sc;
                                    var bsqVal = ExactBorderBsq(pSig2, w, hh, r, c, dy, dx, prad, invK2);
                                    var expNoise = pS2[p] + bsqVal;
                                    var wt = MathF.Exp(MathF.Max(pD2[p] - expNoise, 0f) * invH2 / (expNoise + 4f)) * pSrcConf[src];
                                    pNumR[p] += wt * pXr[src];
                                    pNumG[p] += wt * pXg[src];
                                    pNumB[p] += wt * pXb[src];
                                    pDen[p] += wt;
                                }

                                var ci = fastStart;
                                if (useAvx2 && fastStart <= fastEnd)
                                {
                                    var vecEnd = fastEnd + 1 - Vector256<float>.Count;
                                    for (; ci <= vecEnd; ci += Vector256<float>.Count)
                                    {
                                        var p = rowOff + ci;
                                        var src = srcRow + ci + dx;
                                        var expNoise = Avx.Add(Avx.LoadVector256(pS2 + p), Avx.LoadVector256(pS2 + src));
                                        var excess = Avx.Max(Avx.Subtract(Avx.LoadVector256(pD2 + p), expNoise), vZero);
                                        var arg = Avx.Divide(Avx.Multiply(excess, vInvH2), Avx.Add(expNoise, vFour));
                                        var wt = Avx.Multiply(WatermarkMath.FastExpNeg(arg), Avx.LoadVector256(pSrcConf + src));
                                        Avx.Store(pNumR + p, Avx.Add(Avx.LoadVector256(pNumR + p), Avx.Multiply(wt, Avx.LoadVector256(pXr + src))));
                                        Avx.Store(pNumG + p, Avx.Add(Avx.LoadVector256(pNumG + p), Avx.Multiply(wt, Avx.LoadVector256(pXg + src))));
                                        Avx.Store(pNumB + p, Avx.Add(Avx.LoadVector256(pNumB + p), Avx.Multiply(wt, Avx.LoadVector256(pXb + src))));
                                        Avx.Store(pDen + p, Avx.Add(Avx.LoadVector256(pDen + p), wt));
                                    }
                                }

                                for (; ci <= fastEnd; ci++)
                                {
                                    var p = rowOff + ci;
                                    var src = srcRow + ci + dx;
                                    var expNoise = pS2[p] + pS2[src];
                                    var wt = MathF.Exp(MathF.Max(pD2[p] - expNoise, 0f) * invH2 / (expNoise + 4f)) * pSrcConf[src];
                                    pNumR[p] += wt * pXr[src];
                                    pNumG[p] += wt * pXg[src];
                                    pNumB[p] += wt * pXb[src];
                                    pDen[p] += wt;
                                }

                                var rightStart = Math.Max(cMin, fastEnd + 1);
                                for (var c = rightStart; c <= cMax; c++)
                                {
                                    var p = rowOff + c;
                                    if (!support[p])
                                    {
                                        continue;
                                    }

                                    var sc = c >= intCStart && c < intCEnd ? c + dx : mx[c];
                                    var src = srcRow + sc;
                                    var bsqVal = ExactBorderBsq(pSig2, w, hh, r, c, dy, dx, prad, invK2);
                                    var expNoise = pS2[p] + bsqVal;
                                    var wt = MathF.Exp(MathF.Max(pD2[p] - expNoise, 0f) * invH2 / (expNoise + 4f)) * pSrcConf[src];
                                    pNumR[p] += wt * pXr[src];
                                    pNumG[p] += wt * pXg[src];
                                    pNumB[p] += wt * pXb[src];
                                    pDen[p] += wt;
                                }
                            }
                            else
                            {
                                for (var c = cMin; c <= cMax; c++)
                                {
                                    var p = rowOff + c;
                                    if (!support[p])
                                    {
                                        continue;
                                    }

                                    var sc = c >= intCStart && c < intCEnd ? c + dx : mx[c];
                                    var src = srcRow + sc;
                                    var bsqVal = ExactBorderBsq(pSig2, w, hh, r, c, dy, dx, prad, invK2);
                                    var expNoise = pS2[p] + bsqVal;
                                    var wt = MathF.Exp(MathF.Max(pD2[p] - expNoise, 0f) * invH2 / (expNoise + 4f)) * pSrcConf[src];
                                    pNumR[p] += wt * pXr[src];
                                    pNumG[p] += wt * pXg[src];
                                    pNumB[p] += wt * pXb[src];
                                    pDen[p] += wt;
                                }
                            }
                        }
                    }
                }

                for (var r = supMinY; r <= supMaxY; r++)
                {
                    var cMax = rowSupMaxX[r];
                    if (cMax < 0)
                    {
                        continue;
                    }

                    var rowOff = r * w;
                    for (var c = rowSupMinX[r]; c <= cMax; c++)
                    {
                        var p = rowOff + c;
                        if (support[p])
                        {
                            var invD = 1f / pDen[p];
                            pXr[p] = pNumR[p] * invD;
                            pXg[p] = pNumG[p] * invD;
                            pXb[p] = pNumB[p] * invD;
                        }
                    }
                }
            }
        }

        var result = new float[n * 3];
        for (var p = 0; p < n; p++)
        {
            result[3 * p] = xr[p];
            result[3 * p + 1] = xg[p];
            result[3 * p + 2] = xb[p];
        }

        return result;

        static float ExactBorderBsq(float* sig2Ptr, int width, int height, int r, int c, int dy, int dx, int pr, float invArea)
        {
            float sum = 0;
            for (var ry = -pr; ry <= pr; ry++)
            {
                var sr = WatermarkMath.Mirror(WatermarkMath.Mirror(r + ry, height) + dy, height) * width;
                for (var rx = -pr; rx <= pr; rx++)
                {
                    var sc = WatermarkMath.Mirror(WatermarkMath.Mirror(c + rx, width) + dx, width);
                    sum += sig2Ptr[sr + sc];
                }
            }

            return sum * invArea;
        }
    }
}
