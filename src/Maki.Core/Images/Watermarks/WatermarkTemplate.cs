namespace Maki.Core.Images.Watermarks;

public sealed class WatermarkTemplate {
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
    public float MaxOpacity {
        get {
            float m = 0;
            for (var i = 0; i < AY.Length; i++)
                if (Support[i] && AY[i] > m) m = AY[i];
            return m;
        }
    }

    public WatermarkTemplate Shifted(int ox, int oy) {
        if (ox == 0 && oy == 0) return this;
        var w = Width + ox;
        var h = Height + oy;
        float[] Pad(float[] a) {
            var o = new float[w * h];
            for (var y = 0; y < Height; y++) Array.Copy(a, y * Width, o, (y + oy) * w + ox, Width);
            return o;
        }
        var s = new bool[w * h];
        for (var y = 0; y < Height; y++) Array.Copy(Support, y * Width, s, (y + oy) * w + ox, Width);
        return new WatermarkTemplate {
            Width = w, Height = h, PageWidth = PageWidth, Left = Left - ox,
            Mark = (Mark.X + ox, Mark.Y + oy, Mark.Width, Mark.Height), AY = Pad(AY), DY = Pad(DY), DU = Pad(DU), DV = Pad(DV),
            Noise = Pad(Noise), Support = s};
    }

    public WatermarkTemplate Crop(int x, int y, int w, int h) {
        if (x == 0 && y == 0 && w == Width && h == Height) return this;
        float[] Cut(float[] a) {
            var o = new float[w * h];
            for (var r = 0; r < h; r++) Array.Copy(a, (y + r) * Width + x, o, r * w, w);
            return o;
        }
        var s = new bool[w * h];
        for (var r = 0; r < h; r++) Array.Copy(Support, (y + r) * Width + x, s, r * w, w);
        return new WatermarkTemplate {
            Width = w, Height = h, PageWidth = PageWidth, Left = Left + x,
            Mark = (Mark.X - x, Mark.Y - y, Mark.Width, Mark.Height), AY = Cut(AY), DY = Cut(DY), DU = Cut(DU), DV = Cut(DV),
            Noise = Cut(Noise), Support = s};
    }

    public byte[] Serialize() {
        using var ms = new MemoryStream();
        using (var z = new BrotliStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        using (var bw = new BinaryWriter(z)) {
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
                foreach (var f in a) bw.Write((Half)f);
            foreach (var b in Support) bw.Write(b);
        }
        return ms.ToArray();
    }

    public static WatermarkTemplate? Deserialize(byte[] data) {
        try {
            using var z = new BrotliStream(new MemoryStream(data), CompressionMode.Decompress);
            using var br = new BinaryReader(z);
            if (br.ReadInt32() != FormatVersion) return null;
            int w = br.ReadInt32(), h = br.ReadInt32(), pw = br.ReadInt32(), left = br.ReadInt32();
            var mark = (br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
            if (w <= 0 || h <= 0 || (long)w * h > 1 << 20) return null;
            float[] Read() {
                var a = new float[w * h];
                for (var i = 0; i < a.Length; i++) {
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
            for (var i = 0; i < s.Length; i++) s[i] = br.ReadBoolean();
            return new WatermarkTemplate {
                Width = w, Height = h, PageWidth = pw, Left = left, Mark = mark, AY = ay, DY = dy, DU = du, DV = dv,
                Noise = noise, Support = s};
        } catch (Exception e) when (e is IOException or InvalidDataException or EndOfStreamException) { return null; }
    }
}
