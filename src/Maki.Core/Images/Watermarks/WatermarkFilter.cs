namespace Maki.Core.Images.Watermarks;

/// <summary>A find with the page it is on: the page's index in the archive and its size.</summary>
public readonly record struct WatermarkSeen(int Page, int PageWidth, int PageHeight, WatermarkFind Find);

/// <summary>
/// Decides over a whole chapter file which finds are marks. A site stamps the same mark on many pages, and
/// art that looks like a mark hardly ever comes back, so a find gains from finds on other pages with the
/// same look, or in the same place at the same size. A find nothing backs up has to be sure by itself.
/// </summary>
public static class WatermarkFilter
{
    /// <summary>What a find's own score and the support from other pages must reach together.</summary>
    private const float Needed = 0.95f;

    /// <summary>What a find that is no copy of a known mark has to reach when the judge looks at it.</summary>
    public const float Sure = 0.7f;

    /// <summary>
    /// A find that is in the same place on this many other pages does not have to convince the judge by itself: a site's
    /// small address at the page's foot has too few edges to be known by its copies. All of them together have to (<see cref="WatermarkVotes"/>).
    /// </summary>
    private const int InPlacePages = 3;

    /// <summary>What one other page can add at most, by the same look and by the same place, and all of them together.</summary>
    private const float LookSupport = 0.35f;
    private const float PlaceSupport = 0.2f;
    private const float MaxSupport = 0.6f;

    /// <summary>Looks that correlate less than this are different marks.</summary>
    private const float LookFloor = 0.4f;

    /// <summary>A find supports others by how sure it is itself: nothing at the first score, fully at the second.</summary>
    private const float VoiceFrom = 0.3f;
    private const float VoiceFull = 0.8f;

    private readonly record struct Entry(int Page, float Score, float Left, float Width, float Height, float[] Look);

    public static List<WatermarkSeen> Keep(List<WatermarkSeen> seen)
    {
        var entries = seen.ConvertAll(Read);
        var kept = new List<WatermarkSeen>();
        for (var i = 0; i < entries.Count; i++)
        {
            if (entries[i].Score + Support(entries, entries[i]) >= Needed)
            {
                kept.Add(seen[i]);
            }
        }

        return kept;
    }

    /// <summary>Whether a hit has others in its place, at its size, on enough pages of its width.</summary>
    public static bool IsInPlace(WatermarkHit hit, IEnumerable<WatermarkHit> hits) =>
        InPlaceOf(hit, hits).Select(h => h.Page).Distinct().Count() >= InPlacePages;

    /// <summary>The hits on other pages in the same place, at the same size.</summary>
    public static IEnumerable<WatermarkHit> InPlaceOf(WatermarkHit hit, IEnumerable<WatermarkHit> hits)
    {
        var near = hit.PageWidth / 50;
        return hits.Where(h => h.Page != hit.Page && Math.Abs(h.PageWidth - hit.PageWidth) <= hit.PageWidth / 100
            && Math.Abs(h.Box.X - hit.Box.X) <= near && Math.Abs(h.Box.Y - hit.Box.Y) <= near
            && Math.Abs(h.Box.Right - hit.Box.Right) <= 2 * near && Math.Abs(h.Box.Bottom - hit.Box.Bottom) <= near);
    }

    /// <summary>The best support each other page has for this find, summed.</summary>
    private static float Support(List<Entry> entries, Entry find)
    {
        var (sum, best, page) = (0f, 0f, -1);
        foreach (var other in entries)
        {
            if (other.Page != page)
            {
                sum += best;
                (best, page) = (0, other.Page);
            }

            if (other.Page != find.Page)
            {
                var voice = Math.Clamp((other.Score - VoiceFrom) / (VoiceFull - VoiceFrom), 0, 1);
                best = Math.Max(best, voice * Alike(find, other));
            }
        }

        return Math.Min(MaxSupport, sum + best);
    }

    /// <summary>How far two finds are the same mark, 0 to 1.</summary>
    private static float Alike(in Entry a, in Entry b)
    {
        var wide = Math.Abs(MathF.Log(a.Width / b.Width));
        var tall = Math.Abs(MathF.Log(a.Height / b.Height));
        if (wide >= 0.35f || tall >= 0.45f)
        {
            return 0;
        }

        var place = wide < 0.08f && tall < 0.2f && Math.Abs(a.Left - b.Left) < 0.012f ? PlaceSupport : 0;
        var same = 0f;
        for (var i = 0; i < a.Look.Length; i++)
        {
            same += a.Look[i] * b.Look[i];
        }

        return Math.Max(place, Math.Clamp((same - LookFloor) / (1 - LookFloor), 0, 1) * LookSupport);
    }

    /// <summary>Place and size in page widths (half of a two-page spread), and the look centred at unit length.</summary>
    private static Entry Read(WatermarkSeen seen)
    {
        var (page, width, height, find) = seen;
        float unit = width > height * 1.1 && width > 1400 ? width / 2f : width;
        var look = new float[find.Look.Length];
        var mean = 0f;
        foreach (var level in find.Look)
        {
            mean += level;
        }

        mean /= Math.Max(1, look.Length);
        var length = 0f;
        for (var i = 0; i < look.Length; i++)
        {
            look[i] = find.Look[i] - mean;
            length += look[i] * look[i];
        }

        length = MathF.Sqrt(length) + 1e-3f;
        for (var i = 0; i < look.Length; i++)
        {
            look[i] /= length;
        }

        return new Entry(page, find.Box.Score, find.Box.X / unit, find.Box.Width / unit, find.Box.Height / unit, look);
    }
}
