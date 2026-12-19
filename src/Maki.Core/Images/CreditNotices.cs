namespace Maki.Core.Images;

public sealed record CreditRegion(byte[] Rows, int Height);

// Deduplicates credit notices via a 16x16 mean-grey fingerprint narrowed and confirmed by informative row matching.
public static class CreditNotices
{
    public const int FingerprintSide = 16;
    public const float MaxDistance = 6f;
    public const int Closest = 6;
    public const double ShareSlack = 0.03;

    private const int W = CreditDetector.Width;
    private const double InfoSpread = 8;
    private const float RowTolerance = 14f;
    private const double Need = 0.85;
    private const int MinInformative = 8;

    public static CreditRegion? RegionOf(CreditDetector.Edges edges, bool tail, CreditCandidate candidate)
    {
        var edge = tail ? edges.Tail : edges.Head;
        if (candidate.Page < 0 || candidate.Page >= edge.Pages) return null;

        var from = 0;
        for (var p = 0; p < candidate.Page; p++) from += edge.Kept(p);

        var (kept, full) = (edge.Kept(candidate.Page), edge.Full(candidate.Page));
        int height;
        if (candidate.Share >= 1)
        {
            if (kept != full) return null;
            height = full;
        }
        else
        {
            height = Math.Max(1, (int)Math.Round(full * candidate.Share));
            if (height > kept) return null;
        }

        var source = edge.Rows.Slice(from * W, height * W);
        var rows = new byte[height * W];
        if (!tail)
            source.CopyTo(rows);
        else
            // Tail strips run bottom-up from the page's last row; flip back to top-down.
            for (var r = 0; r < height; r++)
                source.Slice(r * W, W).CopyTo(rows.AsSpan((height - 1 - r) * W, W));

        return new CreditRegion(rows, height);
    }

    public static float[] Fingerprint(CreditRegion region)
    {
        const int n = FingerprintSide;
        var (rows, height) = (region.Rows, region.Height);
        var fp = new float[n * n];
        for (var y = 0; y < n; y++)
        {
            var (r0, r1) = (y * height / n, Math.Max(y * height / n + 1, (y + 1) * height / n));
            for (var x = 0; x < n; x++)
            {
                var (c0, c1) = (x * W / n, (x + 1) * W / n);
                var sum = 0f;
                for (var r = r0; r < r1; r++)
                    for (var c = c0; c < c1; c++)
                        sum += rows[r * W + c];
                fp[y * n + x] = sum / ((r1 - r0) * (c1 - c0));
            }
        }
        return fp;
    }

    public static float Distance(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = 0f;
        for (var i = 0; i < a.Length; i++) sum += MathF.Abs(a[i] - b[i]);
        return sum / a.Length;
    }

    public static bool SameKind(bool wholeA, double shareA, bool wholeB, double shareB) =>
        wholeA == wholeB && (wholeA || Math.Abs(shareA - shareB) <= ShareSlack);

    // Requires >= MinInformative non-flat row pairs so blank/near-blank pages never match anything.
    public static bool SameRows(CreditRegion a, CreditRegion b)
    {
        var (ha, hb) = (a.Height, b.Height);
        if (Math.Abs(ha - hb) > Math.Max(2, (int)(0.03 * Math.Max(ha, hb)))) return false;

        var infoA = Informative(a);
        var infoB = Informative(b);
        for (var shift = -2; shift <= 2; shift++)
        {
            int pairs = 0, matched = 0;
            for (var i = 0; i < ha; i++)
            {
                var j = i + shift;
                if (j < 0 || j >= hb || !(infoA[i] || infoB[j])) continue;
                pairs++;
                var sum = 0;
                for (var x = 0; x < W; x++) sum += Math.Abs(a.Rows[i * W + x] - b.Rows[j * W + x]);
                if (sum < RowTolerance * W) matched++;
            }
            if (pairs >= MinInformative && matched >= Need * pairs) return true;
        }
        return false;
    }

    public static byte[] ToBytes(float[] fingerprint) => MemoryMarshal.AsBytes(fingerprint.AsSpan()).ToArray();

    public static float[]? FromBytes(byte[] bytes) =>
        bytes.Length == FingerprintSide * FingerprintSide * sizeof(float)
            ? MemoryMarshal.Cast<byte, float>(bytes).ToArray()
            : null;

    private static bool[] Informative(CreditRegion region)
    {
        var info = new bool[region.Height];
        for (var i = 0; i < region.Height; i++)
        {
            double sum = 0, squares = 0;
            for (var x = 0; x < W; x++)
            {
                var v = region.Rows[i * W + x];
                sum += v;
                squares += v * (double)v;
            }
            var mean = sum / W;
            info[i] = Math.Sqrt(Math.Max(0, squares / W - mean * mean)) > InfoSpread;
        }
        return info;
    }
}
