namespace Maki.Core.Images.Watermarks;

/// <summary>
/// Looks for a mark that was worked out on the pages the detector did not see it on, where it should lie:
/// at the place it has on many other pages, or going on from the page before or after when a page's end cuts it.
/// Busy art hides a mark from the detector, but taking it off still leaves clearly fewer edges.
/// </summary>
public static class WatermarkPlaces
{
    /// <summary>A place is a usual one with the mark at it on this many pages, and on this share of the chapter's.</summary>
    private const int Often = 3;
    private const float OftenShare = 0.2f;

    /// <summary>How far apart two copies at one place lie at most, and how far from it a new one is still believed.</summary>
    private const int Near = 3;
    private const int Nudge = 2;

    /// <summary>A mark this far past the page's end goes on on the next page.</summary>
    private const int Cut = 8;

    /// <summary>The pages worth reading again, of a chapter with this many.</summary>
    public static HashSet<int> Pages(IReadOnlyList<WatermarkHit> hits, IReadOnlyList<WatermarkInk> inks, int count, bool onlyCut = false)
    {
        var pages = new HashSet<int>();
        for (var mark = 0; mark < inks.Count; mark++)
        {
            var copies = hits.Where(h => h.Mark == mark && h.Size.Same).ToList();
            var usual = !onlyCut && copies.Exists(c => Usual(copies, c, count, fromEnd: false) || Usual(copies, c, count, fromEnd: true));
            pages.UnionWith((usual ? Enumerable.Range(0, count) : copies.SelectMany(c => Beyond(c, inks[mark])))
                .Where(p => p >= 0 && p < count)
                .Except(copies.Select(c => c.Page)));
        }

        return pages;
    }

    /// <summary>Adds the marks found on a page to the hits; one the detector saw at the same place without knowing it is replaced.</summary>
    public static void Look(List<WatermarkHit> hits, int page, NativeRaster raster, IReadOnlyList<WatermarkInk> inks, int count)
    {
        for (var mark = 0; mark < inks.Count; mark++)
        {
            var ink = inks[mark];
            var copies = hits.Where(h => h.Mark == mark && h.Size.Same && Math.Abs(h.PageWidth - raster.Width) <= h.PageWidth / 100).ToList();
            if (copies.Exists(c => c.Page == page))
            {
                continue;
            }

            foreach (var (like, atY) in Spots(copies, ink, page, raster.Height, count))
            {
                var (x, y, clear) = ink.Place(raster.Span, raster.Width, raster.Height, like.X, atY, WatermarkCutouts.Reach);
                if (clear < WatermarkCutouts.Fits || Math.Abs(x - like.X) > Nudge || Math.Abs(y - atY) > Nudge
                    || WatermarkCutouts.At(like with { Page = page, PageWidth = raster.Width, PageHeight = raster.Height }, mark, ink, x, y) is not { } found
                    || hits.Exists(h => h.Page == page && h.Mark >= 0 && Shared(h.Box, found.Box) > 0.5f))
                {
                    continue;
                }

                hits.RemoveAll(h => h.Page == page && h.Mark < 0 && Shared(h.Box, found.Box) > 0.5f);
                hits.Add(found);
            }
        }
    }

    /// <summary>Where a mark should lie on a page of this height: a copy like it, and the corner's row.</summary>
    private static List<(WatermarkHit Like, int Y)> Spots(List<WatermarkHit> copies, WatermarkInk ink, int page, int height, int count)
    {
        var spots = new List<(WatermarkHit Like, int Y)>();
        foreach (var copy in copies)
        {
            if (copy.Page == page - 1 && copy.Y + ink.Height > copy.PageHeight + Cut)
            {
                Add(copy, copy.Y - copy.PageHeight);
            }

            if (copy.Page == page + 1 && copy.Y < -Cut)
            {
                Add(copy, height + copy.Y);
            }

            if (Usual(copies, copy, count, fromEnd: false))
            {
                Add(copy, copy.Y);
            }

            if (Usual(copies, copy, count, fromEnd: true))
            {
                Add(copy, height - copy.PageHeight + copy.Y);
            }
        }

        return spots;

        void Add(WatermarkHit like, int y)
        {
            if (!spots.Exists(s => Math.Abs(s.Like.X - like.X) <= Near && Math.Abs(s.Y - y) <= Near))
            {
                spots.Add((like, y));
            }
        }
    }

    /// <summary>The pages a copy cut by its page's end goes on on.</summary>
    private static IEnumerable<int> Beyond(WatermarkHit copy, WatermarkInk ink)
    {
        if (copy.Y < -Cut)
        {
            yield return copy.Page - 1;
        }

        if (copy.Y + ink.Height > copy.PageHeight + Cut)
        {
            yield return copy.Page + 1;
        }
    }

    /// <summary>Whether enough other pages have the mark where this one has it, counted from the top or from the end of the page.</summary>
    private static bool Usual(List<WatermarkHit> copies, WatermarkHit at, int count, bool fromEnd) =>
        copies.Count(c => Math.Abs(c.X - at.X) <= Near && Math.Abs(c.Y - at.Y - (fromEnd ? c.PageHeight - at.PageHeight : 0)) <= Near)
            >= Math.Max(Often, OftenShare * count);

    /// <summary>The share of the smaller box that lies in the other.</summary>
    private static float Shared(WatermarkBox a, WatermarkBox b)
    {
        var (width, height) = (Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X), Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y));
        return width <= 0 || height <= 0 ? 0 : (float)width * height / Math.Min(a.Width * a.Height, b.Width * b.Height);
    }
}
