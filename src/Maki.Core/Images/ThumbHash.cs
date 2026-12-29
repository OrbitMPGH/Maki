/*
 * Encoder ported from https://github.com/evanw/thumbhash and trimmed to opaque pictures. The decoder is
 * frontend/src/lib/thumbhash.ts.
 *
 * Copyright (c) 2023 Evan Wallace
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy
 * of this software and associated documentation files (the "Software"), to deal
 * in the Software without restriction, including without limitation the rights
 * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
 * copies of the Software, and to permit persons to whom the Software is
 * furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in all
 * copies or substantial portions of the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
 * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
 * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
 * LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
 * OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
 * SOFTWARE.
 */
namespace Maki.Core.Images;

/// <summary>The few bytes a cover's blurred placeholder is drawn from, as base64 like MangaBaka's own.</summary>
public static class ThumbHash
{
    public static string FromRaster(Raster raster)
    {
        var (w, h) = (raster.Width, raster.Height);
        var light = new double[w * h];
        var yellowBlue = new double[w * h];
        var redGreen = new double[w * h];
        for (var y = 0; y < h; y++)
        {
            var row = raster.Row(y);
            for (var x = 0; x < w; x++)
            {
                var o = x * raster.Bands;
                var (r, g, b) = (row[o] / 255.0, row[o + 1] / 255.0, row[o + 2] / 255.0);
                var i = x + y * w;
                light[i] = (r + g + b) / 3;
                yellowBlue[i] = (r + g) / 2 - b;
                redGreen[i] = r - g;
            }
        }

        var longest = Math.Max(w, h);
        var lx = Math.Max(1, Round(7.0 * w / longest));
        var ly = Math.Max(1, Round(7.0 * h / longest));
        var l = Encode(light, w, h, Math.Max(3, lx), Math.Max(3, ly));
        var p = Encode(yellowBlue, w, h, 3, 3);
        var q = Encode(redGreen, w, h, 3, 3);

        var landscape = w > h;
        var header24 = Round(63 * l.Dc) | (Round(31.5 + 31.5 * p.Dc) << 6) | (Round(31.5 + 31.5 * q.Dc) << 12)
            | (Round(31 * l.Scale) << 18);
        var header16 = (landscape ? ly : lx) | (Round(63 * p.Scale) << 3) | (Round(63 * q.Scale) << 9)
            | (landscape ? 1 << 15 : 0);
        double[] ac = [.. l.Ac, .. p.Ac, .. q.Ac];
        var hash = new byte[5 + (ac.Length + 1) / 2];
        hash[0] = (byte)header24;
        hash[1] = (byte)(header24 >> 8);
        hash[2] = (byte)(header24 >> 16);
        hash[3] = (byte)header16;
        hash[4] = (byte)(header16 >> 8);
        for (var i = 0; i < ac.Length; i++)
        {
            hash[5 + i / 2] |= (byte)(Round(15 * ac[i]) << ((i & 1) * 4));
        }

        return Convert.ToBase64String(hash);
    }

    private static int Round(double value) => (int)Math.Floor(value + 0.5);

    /// <summary>The low corner of a cosine transform: the average, then the waves scaled to 0..1.</summary>
    private static (double Dc, List<double> Ac, double Scale) Encode(double[] channel, int w, int h, int nx, int ny)
    {
        var dc = 0.0;
        var scale = 0.0;
        var ac = new List<double>();
        var fx = new double[w];
        for (var cy = 0; cy < ny; cy++)
        {
            for (var cx = 0; cx * ny < nx * (ny - cy); cx++)
            {
                for (var x = 0; x < w; x++)
                {
                    fx[x] = Math.Cos(Math.PI / w * cx * (x + 0.5));
                }

                var f = 0.0;
                for (var y = 0; y < h; y++)
                {
                    var row = 0.0;
                    for (var x = 0; x < w; x++)
                    {
                        row += channel[x + y * w] * fx[x];
                    }

                    f += row * Math.Cos(Math.PI / h * cy * (y + 0.5));
                }

                f /= w * h;
                if (cx > 0 || cy > 0)
                {
                    ac.Add(f);
                    scale = Math.Max(scale, Math.Abs(f));
                }
                else
                {
                    dc = f;
                }
            }
        }

        if (scale > 0)
        {
            for (var i = 0; i < ac.Count; i++)
            {
                ac[i] = 0.5 + 0.5 / scale * ac[i];
            }
        }

        return (dc, ac, scale);
    }
}
