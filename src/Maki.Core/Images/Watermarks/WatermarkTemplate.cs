using System.IO.Compression;

namespace Maki.Core.Images.Watermarks;

/// <summary>
/// A learned stamp, as the decoded page shows it: per pixel of its box, the luma opacity
/// (<see cref="AY"/>) and offset (<see cref="DY"/>), the chroma offsets at full resolution
/// (<see cref="DU"/>, <see cref="DV"/>), the codec noise its inverse carries (<see cref="Noise"/>, in
/// output grey levels), and where the stamp touches the page (<see cref="Support"/>). Over a page
/// background B the decoded page reads Y = (1 - AY) B + DY, and the chroma likewise with the opacity
/// on the 4:2:0 grid.
/// <para>
/// <see cref="PageWidth"/> and <see cref="Left"/> place the box: it is only looked for on pages of that
/// width, with its left edge at <see cref="Left"/>. <see cref="Mark"/> is the stamp's own box inside it,
/// the rest is the context the learner fitted the background from.
/// </para>
/// </summary>
public sealed class WatermarkTemplate
{
    private const int FormatVersion = 1;

    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int PageWidth { get; init; }
    public required int Left { get; init; }
    public required (int X, int Y, int Width, int Height) Mark { get; init; }
    public required float[] AY { get; init; }
    public required float[] DY { get; init; }
    public required float[] DU { get; init; }
    public required float[] DV { get; init; }
    public required float[] Noise { get; init; }
    public required bool[] Support { get; init; }

    /// <summary>The highest luma opacity inside the stamp; near 1 there is nothing under it to recover.</summary>
    public float MaxOpacity
    {
        get
        {
            float m = 0;
            for (var i = 0; i < AY.Length; i++)
            {
                if (Support[i] && AY[i] > m)
                {
                    m = AY[i];
                }
            }

            return m;
        }
    }

    /// <summary>
    /// The same template on a box grown by <paramref name="ox"/> columns on the left and
    /// <paramref name="oy"/> rows on top, so a stamp at an odd page position is removed on a crop that
    /// starts on the codec's chroma grid.
    /// </summary>
    public WatermarkTemplate Shifted(int ox, int oy)
    {
        if (ox == 0 && oy == 0)
        {
            return this;
        }

        var w = Width + ox;
        var h = Height + oy;
        float[] Pad(float[] a)
        {
            var o = new float[w * h];
            for (var y = 0; y < Height; y++)
            {
                Array.Copy(a, y * Width, o, (y + oy) * w + ox, Width);
            }

            return o;
        }

        var s = new bool[w * h];
        for (var y = 0; y < Height; y++)
        {
            Array.Copy(Support, y * Width, s, (y + oy) * w + ox, Width);
        }

        return new WatermarkTemplate
        {
            Width = w,
            Height = h,
            PageWidth = PageWidth,
            Left = Left - ox,
            Mark = (Mark.X + ox, Mark.Y + oy, Mark.Width, Mark.Height),
            AY = Pad(AY),
            DY = Pad(DY),
            DU = Pad(DU),
            DV = Pad(DV),
            Noise = Pad(Noise),
            Support = s,
        };
    }

    /// <summary>The part of the template inside the rectangle (<paramref name="x"/>, <paramref name="y"/>, <paramref name="w"/>, <paramref name="h"/>) of its box.</summary>
    public WatermarkTemplate Crop(int x, int y, int w, int h)
    {
        if (x == 0 && y == 0 && w == Width && h == Height)
        {
            return this;
        }

        float[] Cut(float[] a)
        {
            var o = new float[w * h];
            for (var r = 0; r < h; r++)
            {
                Array.Copy(a, (y + r) * Width + x, o, r * w, w);
            }

            return o;
        }

        var s = new bool[w * h];
        for (var r = 0; r < h; r++)
        {
            Array.Copy(Support, (y + r) * Width + x, s, r * w, w);
        }

        return new WatermarkTemplate
        {
            Width = w,
            Height = h,
            PageWidth = PageWidth,
            Left = Left + x,
            Mark = (Mark.X - x, Mark.Y - y, Mark.Width, Mark.Height),
            AY = Cut(AY),
            DY = Cut(DY),
            DU = Cut(DU),
            DV = Cut(DV),
            Noise = Cut(Noise),
            Support = s,
        };
    }

    public byte[] Serialize()
    {
        using var ms = new MemoryStream();
        using (var z = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var bw = new BinaryWriter(z))
        {
            bw.Write(FormatVersion);
            bw.Write(Width);
            bw.Write(Height);
            bw.Write(PageWidth);
            bw.Write(Left);
            bw.Write(Mark.X);
            bw.Write(Mark.Y);
            bw.Write(Mark.Width);
            bw.Write(Mark.Height);
            foreach (var a in new[] { AY, DY, DU, DV, Noise })
            {
                foreach (var f in a)
                {
                    bw.Write((Half)f);
                }
            }

            foreach (var b in Support)
            {
                bw.Write(b);
            }
        }

        return ms.ToArray();
    }

    public static WatermarkTemplate? Deserialize(byte[] data)
    {
        try
        {
            using var z = new BrotliStream(new MemoryStream(data), CompressionMode.Decompress);
            using var br = new BinaryReader(z);
            if (br.ReadInt32() != FormatVersion)
            {
                return null;
            }

            int w = br.ReadInt32(), h = br.ReadInt32(), pw = br.ReadInt32(), left = br.ReadInt32();
            var mark = (br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
            if (w <= 0 || h <= 0 || (long)w * h > 1 << 20)
            {
                return null;
            }

            float[] Read()
            {
                var a = new float[w * h];
                for (var i = 0; i < a.Length; i++)
                {
                    var v = (float)br.ReadHalf();
                    a[i] = float.IsFinite(v) ? v : 0;
                }

                return a;
            }

            var ay = Read();
            var dy = Read();
            var du = Read();
            var dv = Read();
            var noise = Read();
            var s = new bool[w * h];
            for (var i = 0; i < s.Length; i++)
            {
                s[i] = br.ReadBoolean();
            }

            return new WatermarkTemplate
            {
                Width = w, Height = h, PageWidth = pw, Left = left, Mark = mark,
                AY = ay, DY = dy, DU = du, DV = dv, Noise = noise, Support = s,
            };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or EndOfStreamException)
        {
            return null;
        }
    }
}
