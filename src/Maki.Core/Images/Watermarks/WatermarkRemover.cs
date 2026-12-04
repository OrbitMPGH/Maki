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
    internal static float[] SettleChroma(float[] rgb, WatermarkTemplate t)
    {
        int w = t.Width, h = t.Height, n = w * h;
        float[] y = new float[n], u = new float[n], v = new float[n];
        WatermarkMath.RgbToYuv(rgb, y, u, v);
        var (ux, uy) = WatermarkFinder.Sobel(t.DU, w, h);
        var (vx, vy) = WatermarkFinder.Sobel(t.DV, w, h);
        var conf = new float[n];
        for (var p = 0; p < n; p++)
        {
            if (!t.Support[p])
            {
                conf[p] = 1;
                continue;
            }

            var g = (MathF.Abs(ux[p]) + MathF.Abs(uy[p]) + MathF.Abs(vx[p]) + MathF.Abs(vy[p])) / 8;
            var amp = MathF.Abs(t.DU[p]) + MathF.Abs(t.DV[p]);
            conf[p] = 1 / (1 + g * g / 4) / (1 + amp * amp / 900) * 0.5f;
        }

        const int r = 6;
        const float ss = 3f, sr = 6f;
        float[] uo = (float[])u.Clone(), vo = (float[])v.Clone();
        for (var py = 0; py < h; py++)
        {
            for (var px = 0; px < w; px++)
            {
                var p = py * w + px;
                if (!t.Support[p])
                {
                    continue;
                }

                float su = 0, sv = 0, sw = 0;
                for (var qy = Math.Max(0, py - r); qy <= Math.Min(h - 1, py + r); qy++)
                {
                    for (var qx = Math.Max(0, px - r); qx <= Math.Min(w - 1, px + r); qx++)
                    {
                        var q = qy * w + qx;
                        float dy = qy - py, dx = qx - px, dl = y[q] - y[p];
                        var wt = MathF.Exp(-(dx * dx + dy * dy) / (2 * ss * ss) - dl * dl / (2 * sr * sr)) * conf[q];
                        su += wt * u[q];
                        sv += wt * v[q];
                        sw += wt;
                    }
                }

                if (sw > 0)
                {
                    uo[p] = su / sw;
                    vo[p] = sv / sw;
                }
            }
        }

        var o = new float[n * 3];
        WatermarkMath.YuvToRgb(y, uo, vo, o);
        for (var p = 0; p < n; p++)
        {
            if (!t.Support[p])
            {
                o[3 * p] = rgb[3 * p];
                o[3 * p + 1] = rgb[3 * p + 1];
                o[3 * p + 2] = rgb[3 * p + 2];
            }
        }

        return o;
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
        var seed = 2166136261u;
        var noise = new float[n];
        for (var p = 0; p < n; p++)
        {
            seed = (seed ^ (uint)p) * 16777619u;
            seed ^= seed >> 13;
            seed *= 0x5bd1e995u;
            noise[p] = (seed >> 8) / 16777216f - 0.5f;
        }

        noise = WatermarkMath.Gaussian(noise, w, h, 0.6f);
        var nsd = MathF.Sqrt(noise.Select(x => x * x).Average());
        const int band = 32;
        const float flatEdge = 12f;
        var changed = false;
        for (var b0 = 0; b0 < w; b0 += band)
        {
            var b1 = Math.Min(w, b0 + band);
            var ctx = new List<float>();
            var inside = new List<float>();
            double jxx = 0, jyy = 0, jxy = 0;
            for (var py = 0; py < h; py++)
            {
                for (var px = Math.Max(0, b0 - band / 2); px < Math.Min(w, b1 + band / 2); px++)
                {
                    var p = py * w + px;
                    if (edge[p] > flatEdge)
                    {
                        continue;
                    }

                    if (!NearSupport(t, px, py, 2))
                    {
                        ctx.Add(hf[p]);
                        jxx += gx[p] * gx[p];
                        jyy += gy[p] * gy[p];
                        jxy += gx[p] * gy[p];
                    }
                    else if (t.Support[p] && px >= b0 && px < b1)
                    {
                        inside.Add(hf[p]);
                    }
                }
            }

            if (ctx.Count < 96 || inside.Count < 32)
            {
                continue;
            }

            var coherence = Math.Sqrt((jxx - jyy) * (jxx - jyy) + 4 * jxy * jxy) / Math.Max(1e-6, jxx + jyy);
            var sc = Mad(ctx);
            var si = Mad(inside);
            if (coherence > 0.3 || sc < 1.2f || sc <= si * 1.15f)
            {
                continue;
            }

            var amp = MathF.Sqrt(sc * sc - si * si) / nsd;
            for (var py = 0; py < h; py++)
            {
                for (var px = b0; px < b1; px++)
                {
                    var p = py * w + px;
                    if (!t.Support[p])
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
            if (!t.Support[p])
            {
                o[3 * p] = rgb[3 * p];
                o[3 * p + 1] = rgb[3 * p + 1];
                o[3 * p + 2] = rgb[3 * p + 2];
            }
        }

        return o;
    }

    private static bool NearSupport(WatermarkTemplate t, int x, int y, int r)
    {
        for (var yy = Math.Max(0, y - r); yy <= Math.Min(t.Height - 1, y + r); yy++)
        {
            for (var xx = Math.Max(0, x - r); xx <= Math.Min(t.Width - 1, x + r); xx++)
            {
                if (t.Support[yy * t.Width + xx])
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static float Mad(List<float> a)
    {
        var s = a.ToArray();
        Array.Sort(s);
        var med = s[s.Length / 2];
        for (var i = 0; i < s.Length; i++)
        {
            s[i] = MathF.Abs(s[i] - med);
        }

        Array.Sort(s);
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

    private static float[] NoiseSigma(WatermarkTemplate t)
    {
        var s = new float[t.Support.Length];
        for (var p = 0; p < s.Length; p++)
        {
            s[p] = t.Support[p] ? MathF.Max(t.Noise[p], 0.75f) : 0f;
        }

        return s;
    }

    /// <summary>
    /// Confidence-weighted non-local means written inside the stamp only. Patch distances discount the
    /// noise both patches are expected to carry, and pixels outside the stamp, which the inverse did not
    /// amplify, weigh more as sources.
    /// </summary>
    internal static float[] CleanupNlm(float[] o, WatermarkTemplate t, float h, int rad, int prad, float conf, int iters)
    {
        int w = t.Width, hh = t.Height, n = w * hh, k = 2 * prad + 1;
        var sig = NoiseSigma(t);
        var sig2 = new float[n];
        for (var p = 0; p < n; p++)
        {
            sig2[p] = sig[p] * sig[p];
        }

        var scratch = new float[n];
        var s2 = new float[n];
        WatermarkMath.BoxBlur(sig2, w, hh, k, s2, scratch);

        var x = (float[])o.Clone();
        var num = new float[n * 3];
        var den = new float[n];
        var diff = new float[n];
        var d2 = new float[n];
        var sq2 = new float[n];
        var bsq = new float[n];
        var q = new float[n * 3];
        var sq = new float[n];
        var mx = new int[w];
        for (var it = 0; it < iters; it++)
        {
            Array.Clear(num);
            Array.Clear(den);
            for (var dy = -rad; dy <= rad; dy++)
            {
                for (var dx = -rad; dx <= rad; dx++)
                {
                    for (var c = 0; c < w; c++)
                    {
                        mx[c] = WatermarkMath.Mirror(c + dx, w);
                    }

                    for (var r = 0; r < hh; r++)
                    {
                        var rr = WatermarkMath.Mirror(r + dy, hh);
                        for (var c = 0; c < w; c++)
                        {
                            var src = rr * w + mx[c];
                            var dst = r * w + c;
                            float q0 = x[3 * src], q1 = x[3 * src + 1], q2 = x[3 * src + 2];
                            q[3 * dst] = q0;
                            q[3 * dst + 1] = q1;
                            q[3 * dst + 2] = q2;
                            float e0 = x[3 * dst] - q0, e1 = x[3 * dst + 1] - q1, e2 = x[3 * dst + 2] - q2;
                            diff[dst] = (e0 * e0 + e1 * e1 + e2 * e2) / 3;
                            sq[dst] = sig[src];
                            sq2[dst] = sig2[src];
                        }
                    }

                    WatermarkMath.BoxBlur(diff, w, hh, k, d2, scratch);
                    WatermarkMath.BoxBlur(sq2, w, hh, k, bsq, scratch);
                    for (var p = 0; p < n; p++)
                    {
                        if (!t.Support[p])
                        {
                            continue;
                        }

                        var expNoise = s2[p] + bsq[p];
                        var hd = h * h * (expNoise + 4f);
                        var s = sq[p] / conf;
                        var wt = MathF.Exp(-MathF.Max(d2[p] - expNoise, 0) / hd) / (1 + s * s);
                        num[3 * p] += wt * q[3 * p];
                        num[3 * p + 1] += wt * q[3 * p + 1];
                        num[3 * p + 2] += wt * q[3 * p + 2];
                        den[p] += wt;
                    }
                }
            }

            var next = (float[])o.Clone();
            for (var p = 0; p < n; p++)
            {
                if (t.Support[p])
                {
                    next[3 * p] = num[3 * p] / den[p];
                    next[3 * p + 1] = num[3 * p + 1] / den[p];
                    next[3 * p + 2] = num[3 * p + 2] / den[p];
                }
            }

            x = next;
        }

        return x;
    }
}
