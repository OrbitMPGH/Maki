namespace Maki.Core.Images.Watermarks;

/// <summary>One copy of a mark to learn it from: the page, and where the mark's box lies on it in the page's own pixels, past the page's edge where it is cut.</summary>
public readonly record struct WatermarkCopy(int Page, int X, int Y);

/// <summary>A mark on enough pages of one width to work out what it looks like by itself: its box's size, and the copies to read, the surest first.</summary>
public sealed record WatermarkRepeat(int Mark, int PageWidth, int Width, int Height, IReadOnlyList<WatermarkCopy> Copies);

/// <summary>
/// The same mark cut out of several pages, lined up to the pixel. What the cut-outs share is the mark, what
/// differs is the art behind it, and from that a network works out the mark by itself
/// (<see cref="WatermarkInk"/>). A cut-out is larger than the mark was found to be, so a mark found only in
/// part still comes out whole.
/// </summary>
public sealed class WatermarkCutouts
{
    /// <summary>How far a copy can lie from where it was found: the search saw the page smaller.</summary>
    public const int Reach = 6;

    /// <summary>An estimate that does not fit the pages it came from this much better than a few pixels beside them is no good.</summary>
    private const float Clear = 1.15f;

    /// <summary>A known mark is on a page where it fits this much better than a few pixels beside it. A page without it gives 1.05 at most.</summary>
    public const float Fits = 1.07f;

    /// <summary>One that has the right size fits this well, one that is off by a few hundredths does not.</summary>
    private const float FitsWell = 1.3f;

    /// <summary>What a mark at another size has to reach: there are many sizes to fit by chance.</summary>
    private const float FitsSized = 1.2f;

    /// <summary>How far past a box the detector gave a known mark is searched for.</summary>
    private const int Around = 32;

    /// <summary>Opacity below this (of 255) is what is left of the art.</summary>
    private const int Seen = 8;

    /// <summary>Parts of a mark this close together belong to one mark.</summary>
    private const int JoinX = 12;
    private const int JoinY = 5;

    /// <summary>
    /// How strongly the fit is held to the network's opacity where the art behind the mark hardly changes, in
    /// levels squared over all copies, and the misfit in levels at which a copy counts half.
    /// </summary>
    private const float Hold = 6000;
    private const float Misfit = 32;
    private const int FitRounds = 3;

    /// <summary>
    /// The restorer changed a pixel when it moved by this many levels. One it changed on no copy is not part of the
    /// mark, such as a white gutter all of them have; outside the box the mark was found in, half of them must agree.
    /// Inside the box the network is believed from <see cref="Sure"/> on: a black badge on black art changes nothing either.
    /// </summary>
    private const float Same = 4;
    private const int Sure = 128;

    /// <summary>The share of a cut-out's width or height from which a line beside the box is a panel's edge, and how many lines go with it on each side. In the box it is at most so many lines thick.</summary>
    private const float Across = 0.65f;
    private const int EdgeRim = 3;
    private const int EdgeLines = 8;

    /// <summary>Outside the box a block of this many pixels belongs to the mark when taking it off helps on this share of the copies.</summary>
    private const int Block = 16;
    private const float Agreed = 0.6f;
    private const int BlockEdges = 12;
    private const int BlockStep = 6;
    private const float MostStep = 120;
    private const float LeastShown = 0.12f;

    /// <summary>Outside the box a pixel of the mark has at least this share of the mark's opacity, or lies this near one, and at most so many times its opacity.</summary>
    private const float OwnShare = 0.2f;
    private const int OwnRim = 3;
    private const float SolidShare = 2;

    /// <summary>
    /// A piece apart from the rest is part of the mark only when it has this share of the mark's opacity somewhere.
    /// A fifth of it cut faint lettering beside a logo.
    /// </summary>
    private const float PieceShare = 0.12f;

    /// <summary>A mark goes on past a side of the cut-outs when it touches this many pixels of it. A panel's edge touches fewer.</summary>
    private const int Border = 8;

    /// <summary>
    /// The colour is corrected by the pixels of this opacity (of 255) and up that lie so many pixels inside the outline,
    /// against the page round the nearest pixel this far from the mark.
    /// </summary>
    private const int SeeThrough = 25;
    private const int InsideFrom = 4;
    private const int InsideTo = 10;
    private const int Beside = 2;

    /// <summary>
    /// A copy counts with this many such pixels, and a colour is corrected when so many copies agree that it is off by
    /// more than this many levels. The mark's faintest pixels get less of it.
    /// </summary>
    private const int LeastBeside = 100;
    private const int LeastLevel = 5;
    private const float LeastOff = 2;
    private const float MostOff = 40;
    private const float FullFrom = 0.12f;

    /// <summary>Cut-outs tried as the first pattern.</summary>
    private const int Patterns = 4;

    /// <summary>Agreement of the edges at which a cut-out shows the mark.</summary>
    private const float Agrees = 0.3f;

    private readonly WatermarkRepeat _repeat;
    private readonly List<(WatermarkCopy At, byte[] Rgb, int PageWidth, int PageHeight)> _cuts = [];
    private readonly List<byte[]> _wide = [];
    private readonly int _pastX;
    private readonly int _pastY;
    private int _aroundX;
    private int _aroundY;
    private List<(int X, int Y, bool In)> _shifts = [];

    /// <summary>A cut-out's size without the <see cref="Reach"/> pixels more it has on each side.</summary>
    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Cut-outs that show the mark, once lined up.</summary>
    public int Count => _shifts.Count(s => s.In);

    private int Stride => Width + 2 * Reach;

    public WatermarkCutouts(WatermarkRepeat repeat)
    {
        _repeat = repeat;
        (_pastX, _pastY) = (_aroundX, _aroundY) = Past(repeat.Width, repeat.Height);
        (Width, Height) = (repeat.Width + 2 * _aroundX, repeat.Height + 2 * _aroundY);
    }

    /// <summary>The pages the cut-outs come from.</summary>
    public IEnumerable<int> Pages => _repeat.Copies.Select(c => c.Page);

    /// <summary>Cuts the mark out of a page, if it is one of those. Past the page's edge its last pixels are repeated.</summary>
    public void Add(int index, NativeRaster page)
    {
        var at = _repeat.Copies.ToList().FindIndex(c => c.Page == index);
        if (at < 0)
        {
            return;
        }

        // Twice as much round it as is looked at, for a mark that turns out to go on (Grow).
        var copy = _repeat.Copies[at];
        var (left, top) = (copy.X - 2 * _pastX - Reach, copy.Y - 2 * _pastY - Reach);
        var wide = new byte[CopyBytes(_repeat.Width, _repeat.Height)];
        for (var y = 0; y < wide.Length / (3 * WideStride); y++)
        {
            var row = page.Row(Math.Clamp(top + y, 0, page.Height - 1));
            var into = wide.AsSpan(3 * y * WideStride, 3 * WideStride);
            for (var x = 0; x < WideStride; x++)
            {
                row.Slice(3 * Math.Clamp(left + x, 0, page.Width - 1), 3).CopyTo(into[(3 * x)..]);
            }
        }

        _wide.Add(wide);
        _cuts.Add((copy, Narrow(wide), page.Width, page.Height));
    }

    private int WideStride => _repeat.Width + 4 * _pastX + 2 * Reach;

    private static (int X, int Y) Past(int width, int height) => (24 + width * 3 / 10, 24 + height * 4 / 10);

    /// <summary>What one copy of a mark with a box of this size takes while the mark is learned.</summary>
    internal static long CopyBytes(int width, int height)
    {
        var (x, y) = Past(width, height);
        return 3L * (width + 4 * x + 2 * Reach) * (height + 4 * y + 2 * Reach);
    }

    private byte[] Narrow(byte[] wide)
    {
        var cut = new byte[3 * Stride * (Height + 2 * Reach)];
        for (var y = 0; y < Height + 2 * Reach; y++)
        {
            wide.AsSpan(3 * ((2 * _pastY - _aroundY + y) * WideStride + 2 * _pastX - _aroundX), 3 * Stride).CopyTo(cut.AsSpan(3 * y * Stride));
        }

        return cut;
    }

    /// <summary>
    /// Widens the cut-outs on each side the mark runs into, once a side. True when one was, and the mark is worth
    /// working out again: the detector can find a part of a large mark on every page.
    /// </summary>
    public bool Grow(WatermarkInk whole)
    {
        var (left, top) = (More(_aroundX, _pastX, Height, (i, near) => i * Width + near), More(_aroundY, _pastY, Width, (i, near) => near * Width + i));
        var right = More(Width - _aroundX - _repeat.Width, _pastX, Height, (i, near) => (i + 1) * Width - 1 - near);
        var bottom = More(Height - _aroundY - _repeat.Height, _pastY, Width, (i, near) => (Height - 1 - near) * Width + i);
        var (width, height) = (left + _repeat.Width + right, top + _repeat.Height + bottom);
        if ((width, height) == (Width, Height))
        {
            return false;
        }

        (_aroundX, _aroundY, Width, Height) = (left, top, width, height);
        for (var i = 0; i < _cuts.Count; i++)
        {
            _cuts[i] = _cuts[i] with { Rgb = Narrow(_wide[i]) };
        }

        return true;

        int More(int around, int past, int length, Func<int, int, int> at) =>
            around == past && Enumerable.Range(0, length).Count(i => whole.Opacity[at(i, 0)] > 0 || whole.Opacity[at(i, 1)] > 0) >= Border ? 2 * past : around;
    }

    /// <summary>
    /// Lines the cut-outs up by their edges, first against one of them and then against all together. The first
    /// is the one the others agree with best, since a busy page makes a poor pattern. False when fewer than
    /// <paramref name="least"/> show the same thing.
    /// </summary>
    public bool Align(int least)
    {
        _shifts = _cuts.ConvertAll(_ => (0, 0, true));
        if (_cuts.Count < least)
        {
            return false;
        }

        var edges = _cuts.ConvertAll(c => WatermarkEdges.Of(Grey(c.Rgb), 0, 0, Stride, Height + 2 * Reach).Unsigned());
        var (left, top) = (_aroundX + Reach, _aroundY + Reach);
        _shifts = Enumerable.Range(0, Math.Min(Patterns, edges.Count))
            .Select(i => Fits(Common([edges[i]], [(0, 0, true)]), 0.05f))
            .MaxBy(f => f.Score).Shifts;
        if (Count >= least)
        {
            // The pattern may lie off itself, which would leave the others less room to move.
            var (x, y) = (Middle(s => s.X), Middle(s => s.Y));
            _shifts = _shifts.ConvertAll(s => (Math.Clamp(s.X - x, -Reach, Reach), Math.Clamp(s.Y - y, -Reach, Reach), s.In));
            _shifts = Fits(Common(edges, _shifts), Agrees).Shifts;
        }

        return Count >= least;

        // Where each cut-out fits a pattern best, and how well all of them do.
        (List<(int X, int Y, bool In)> Shifts, float Score) Fits(WatermarkStamp pattern, float floor)
        {
            var (shifts, score) = (new List<(int, int, bool)>(), 0f);
            foreach (var cut in edges)
            {
                var found = pattern.Best(cut, left - Reach, left + Reach, top - Reach, top + Reach, 1, floor, 1, 1);
                shifts.Add(found is [var at] ? (at.X - left, at.Y - top, true) : (0, 0, false));
                score += found.Sum(f => f.Score);
            }

            return (shifts, score);
        }

        // The mean edges of the box over the copies.
        WatermarkStamp Common(List<WatermarkEdges> from, List<(int X, int Y, bool In)> shifts)
        {
            var (x, y) = (new float[_repeat.Width * _repeat.Height], new float[_repeat.Width * _repeat.Height]);
            var n = 1f / shifts.Count(s => s.In);
            for (var i = 0; i < from.Count; i++)
            {
                for (var row = 0; shifts[i].In && row < _repeat.Height; row++)
                {
                    var there = (top + shifts[i].Y + row) * Stride + left + shifts[i].X;
                    for (var column = 0; column < _repeat.Width; column++)
                    {
                        x[row * _repeat.Width + column] += from[i].X[there + column] * n;
                        y[row * _repeat.Width + column] += from[i].Y[there + column] * n;
                    }
                }
            }

            return new WatermarkStamp(_repeat.Width, _repeat.Height, x, y);
        }
    }

    /// <summary>The middle shift of the cut-outs that show the mark, in one direction.</summary>
    private int Middle(Func<(int X, int Y, bool In), int> of) => _shifts.Where(s => s.In).Select(of).Order().ElementAt(Count / 2);

    private static byte[] Grey(byte[] rgb)
    {
        var grey = new byte[rgb.Length / 3];
        for (var i = 0; i < grey.Length; i++)
        {
            grey[i] = (byte)((rgb[3 * i] * 299 + rgb[3 * i + 1] * 587 + rgb[3 * i + 2] * 114 + 500) / 1000);
        }

        return grey;
    }

    /// <summary>
    /// Part of every lined-up cut-out as planes of 0 to 1, a cut-out after the other, and a plane for each
    /// that says which of its pixels lie on the page. Rows and columns past the cut-out repeat its last.
    /// </summary>
    public (float[] Pixels, float[] OnPage) Planes(int left, int top, int width, int height)
    {
        var size = width * height;
        var (pixels, onPage) = (new float[3 * size * Count], new float[size * Count]);
        var n = 0;
        for (var i = 0; i < _cuts.Count; i++)
        {
            if (!_shifts[i].In)
            {
                continue;
            }

            for (var y = 0; y < height; y++)
            {
                var inY = Math.Min(top + y, Height - 1);
                for (var x = 0; x < width; x++)
                {
                    var inX = Math.Min(left + x, Width - 1);
                    var from = At(i, inX, inY);
                    var at = y * width + x;
                    for (var band = 0; band < 3; band++)
                    {
                        pixels[(3 * n + band) * size + at] = _cuts[i].Rgb[from + band] / 255f;
                    }

                    onPage[n * size + at] = top + y < Height && left + x < Width && OnPage(i, inX, inY) ? 1 : 0;
                }
            }

            n++;
        }

        return (pixels, onPage);
    }

    /// <summary>How many copies have this pixel on their page. It takes <see cref="WatermarkCopies.MinPages"/> to tell the mark from the art.</summary>
    private int Shown(int x, int y)
    {
        var count = 0;
        for (var i = 0; i < _cuts.Count; i++)
        {
            count += _shifts[i].In && OnPage(i, x, y) ? 1 : 0;
        }

        return count;
    }

    /// <summary>Whether a pixel of a lined-up cut-out lies on its page.</summary>
    private bool OnPage(int cut, int x, int y)
    {
        var (at, _, width, height) = _cuts[cut];
        var (px, py) = (at.X - _aroundX + _shifts[cut].X + x, at.Y - _aroundY + _shifts[cut].Y + y);
        return px >= 0 && py >= 0 && px < width && py < height;
    }

    /// <summary>
    /// The lined-up cut-outs for the restorer to take an estimate off: a copy of each one's pixels, their
    /// size, and where the cut-out's corner lies in them.
    /// </summary>
    public IEnumerable<(byte[] Rgb, int Width, int Height, int X, int Y)> Copies()
    {
        for (var i = 0; i < _cuts.Count; i++)
        {
            if (_shifts[i].In)
            {
                yield return ((byte[])_cuts[i].Rgb.Clone(), Stride, Height + 2 * Reach, Reach + _shifts[i].X, Reach + _shifts[i].Y);
            }
        }
    }

    /// <summary>The box the mark was found in, on a cut-out whose corner lies at <paramref name="x"/> and <paramref name="y"/>.</summary>
    public WatermarkBox Found(int x, int y) => new(x + _aroundX, y + _aroundY, _repeat.Width, _repeat.Height);

    /// <summary>
    /// Sharpens an estimate with the art the restorer brought back on each copy (<see cref="Copies"/>). A page
    /// shows the mark's own colour plus the share of the art it lets through, so over the copies each pixel is a
    /// line whose slope is that share.
    /// <para>
    /// Copies on art of one colour fit a mark with a wash of that colour as well as the mark, and each fit would add
    /// to it. So the opacity is held to the network's own <paramref name="first"/> estimate, and what that lacked
    /// is only added where <paramref name="blind"/>, the restorer that was told nothing of the mark, took something off.
    /// </para>
    /// </summary>
    public (byte[] Colour, byte[] Opacity) Fit(WatermarkInk whole, List<byte[]> restored, WatermarkInk first, List<byte[]> blind)
    {
        var cuts = Enumerable.Range(0, _cuts.Count).Where(i => _shifts[i].In).ToList();
        var (colour, opacity) = (new byte[whole.Colour.Length], new byte[whole.Opacity.Length]);
        var (byKnown, byBlind) = (Changed(restored), Changed(blind));
        Span<float> seen = stackalloc float[3 * cuts.Count];
        Span<float> art = stackalloc float[3 * cuts.Count];
        Span<float> own = stackalloc float[3];
        for (var at = 0; at < opacity.Length; at++)
        {
            var (y, x) = Math.DivRem(at, Width);
            var n = Shown(x, y);
            var had = first.Opacity[at] >= Seen;
            var told = 2 * byBlind[at] >= n;
            var added = told && whole.Opacity[at] < Seen;
            var changed = (added ? byBlind : byKnown)[at];
            if (n < WatermarkCopies.MinPages || (InBox(x, y) ? whole.Opacity[at] < Sure && (changed == 0 || !(had || told)) : 2 * changed < n))
            {
                continue;
            }

            for (var (k, m) = (0, 0); k < cuts.Count; k++)
            {
                if (OnPage(cuts[k], x, y))
                {
                    var from = At(cuts[k], x, y);
                    for (var band = 0; band < 3; band++)
                    {
                        seen[3 * m + band] = _cuts[cuts[k]].Rgb[from + band];
                        art[3 * m + band] = (added ? blind : restored)[k][from + band];
                    }

                    m++;
                }
            }

            var held = 1 - (had ? first : whole).Opacity[at] / 255f;
            var through = held;
            for (var band = 0; band < 3; band++)
            {
                own[band] = whole.Colour[3 * at + band];
            }

            for (var round = 0; round < FitRounds; round++)
            {
                through = Line(seen[..(3 * n)], art[..(3 * n)], own, through, held);
            }

            opacity[at] = (byte)(255 * (1 - through) + 0.5f);
            for (var band = 0; band < 3; band++)
            {
                colour[3 * at + band] = (byte)Math.Clamp(own[band] + 0.5f, 0, 255);
            }
        }

        return (colour, opacity);

        // On how many copies each pixel is another one now.
        int[] Changed(List<byte[]> clean)
        {
            var count = new int[Width * Height];
            for (var k = 0; k < cuts.Count; k++)
            {
                var rgb = _cuts[cuts[k]].Rgb;
                for (var at = 0; at < count.Length; at++)
                {
                    var (y, x) = Math.DivRem(at, Width);
                    var from = At(cuts[k], x, y);
                    var change = Math.Max(Math.Abs(rgb[from] - clean[k][from]), Math.Max(Math.Abs(rgb[from + 1] - clean[k][from + 1]), Math.Abs(rgb[from + 2] - clean[k][from + 2])));
                    count[at] += change >= Same && OnPage(cuts[k], x, y) ? 1 : 0;
                }
            }

            return count;
        }
    }

    /// <summary>One weighted fit of <c>seen = own + through * art</c>, with one slope for the three colours. Copies far off the last fit count less.</summary>
    private static float Line(ReadOnlySpan<float> seen, ReadOnlySpan<float> art, Span<float> own, float through, float held)
    {
        Span<float> seenMean = stackalloc float[3];
        Span<float> artMean = stackalloc float[3];
        Span<float> weights = stackalloc float[seen.Length / 3];
        var all = 1e-3f;
        for (var k = 0; k < weights.Length; k++)
        {
            var off = 0f;
            for (var band = 0; band < 3; band++)
            {
                var miss = seen[3 * k + band] - own[band] - through * art[3 * k + band];
                off += miss * miss / 3;
            }

            weights[k] = 1 / (1 + off / (Misfit * Misfit));
            all += weights[k];
            for (var band = 0; band < 3; band++)
            {
                seenMean[band] += weights[k] * seen[3 * k + band];
                artMean[band] += weights[k] * art[3 * k + band];
            }
        }

        var (both, spread) = (Hold * held, Hold);
        for (var k = 0; k < weights.Length; k++)
        {
            for (var band = 0; band < 3; band++)
            {
                var change = art[3 * k + band] - artMean[band] / all;
                both += weights[k] * change * (seen[3 * k + band] - seenMean[band] / all);
                spread += weights[k] * change * change;
            }
        }

        through = Math.Clamp(both / spread, 0, 1);
        for (var band = 0; band < 3; band++)
        {
            own[band] = Math.Max(0, (seenMean[band] - through * artMean[band]) / all);
        }

        return through;
    }

    /// <summary>
    /// Moves each cut-out to where an estimate of the mark fits it best. True when one moved, and the mark is
    /// worth working out again from the better places.
    /// </summary>
    public bool Refine(WatermarkInk whole)
    {
        var moved = false;
        for (var i = 0; i < _cuts.Count; i++)
        {
            if (!_shifts[i].In)
            {
                continue;
            }

            var (x, y, clear) = whole.Place(_cuts[i].Rgb, Stride, Height + 2 * Reach, Reach, Reach, Reach);
            if (clear > Clear && (x - Reach, y - Reach) != (_shifts[i].X, _shifts[i].Y))
            {
                _shifts[i] = (x - Reach, y - Reach, true);
                moved = true;
            }
        }

        return moved;
    }

    /// <summary>
    /// An estimate over the whole cut-out with only the mark left in it: the parts joined to the box the mark
    /// was found in, where enough copies lie on their page to tell.
    /// </summary>
    public WatermarkInk Only(byte[] colour, byte[] opacity)
    {
        var on = new bool[opacity.Length];
        for (var i = 0; i < on.Length; i++)
        {
            var (y, x) = Math.DivRem(i, Width);
            on[i] = opacity[i] >= Seen && Shown(x, y) >= WatermarkCopies.MinPages;
        }

        DropEdges(on);
        DropArt(on, colour, opacity);
        DropNoise(on, opacity);
        WatermarkCopies.KeepJoined(on, Width, Height, JoinX, JoinY, _aroundX, _aroundY, _aroundX + _repeat.Width, _aroundY + _repeat.Height);
        var (ownColour, ownOpacity) = (new byte[colour.Length], new byte[opacity.Length]);
        for (var i = 0; i < on.Length; i++)
        {
            if (on[i])
            {
                ownOpacity[i] = opacity[i];
                colour.AsSpan(3 * i, 3).CopyTo(ownColour.AsSpan(3 * i));
            }
        }

        return new WatermarkInk(Width, Height, ownColour, ownOpacity);
    }

    /// <summary>
    /// Clears the rows and columns that are covered most of the way across the cut-out: a site that puts its mark at
    /// the foot of a panel has the panel's edge in every copy. In the box only a thin line goes, and not where the
    /// mark crosses it.
    /// </summary>
    private void DropEdges(bool[] on)
    {
        Drop(Height, Width, _aroundY, _repeat.Height, (y, x) => y * Width + x);
        Drop(Width, Height, _aroundX, _repeat.Width, (x, y) => y * Width + x);

        void Drop(int lines, int length, int box, int boxLength, Func<int, int, int> at)
        {
            var across = Enumerable.Range(0, lines).Select(line => Enumerable.Range(0, length).Count(i => on[at(line, i)]) > Across * length).ToArray();
            for (var line = 0; line < lines; line++)
            {
                if ((line < box || line >= box + boxLength) && across.AsSpan(Math.Max(0, line - EdgeRim)..Math.Min(lines, line + EdgeRim + 1)).Contains(true))
                {
                    for (var i = 0; i < length; i++)
                    {
                        on[at(line, i)] = false;
                    }
                }
            }

            for (var line = box; line < box + boxLength; line++)
            {
                var end = line;
                while (end < lines && across[end])
                {
                    end++;
                }

                if (end > line && end - line <= EdgeLines)
                {
                    var (before, after) = (Math.Max(0, line - EdgeRim), Math.Min(lines, end + EdgeRim) - 1);
                    for (var i = 0; i < length; i++)
                    {
                        if (!on[at(before, i)] && !on[at(after, i)])
                        {
                            for (var k = before; k <= after; k++)
                            {
                                on[at(k, i)] = false;
                            }
                        }
                    }
                }

                line = end;
            }
        }
    }

    /// <summary>
    /// Drops what lies outside the box and is not on most of the copies: with few copies some art of one page
    /// passes for a part of the mark. Taking a part of the mark off leaves fewer edges on each copy, taking
    /// another page's art off adds some. Judged in blocks, each with its neighbours.
    /// </summary>
    private void DropArt(bool[] on, byte[] colour, byte[] opacity)
    {
        var (columns, rows) = ((Width + Block - 1) / Block, (Height + Block - 1) / Block);
        var (votes, voters) = (new int[columns * rows], new int[columns * rows]);
        for (var i = 0; i < _cuts.Count; i++)
        {
            if (!_shifts[i].In)
            {
                continue;
            }

            var (gain, edges) = (new float[columns * rows], new int[columns * rows]);
            for (var y = 0; y < Height - 1; y++)
            {
                for (var x = 0; x < Width - 1; x++)
                {
                    if (OnPage(i, x, y) && OnPage(i, x + 1, y + 1))
                    {
                        Step(i, x, y, y * Width + x + 1, 3);
                        Step(i, x, y, (y + 1) * Width + x, 3 * Stride);
                    }
                }
            }

            for (var block = 0; block < votes.Length; block++)
            {
                var (sum, n) = (0f, 0);
                foreach (var near in Round(block))
                {
                    sum += gain[near];
                    n += edges[near];
                }

                if (n >= BlockEdges)
                {
                    voters[block]++;
                    votes[block] += sum > 0 ? 1 : 0;
                }
            }

            void Step(int cut, int x, int y, int second, int next)
            {
                var first = y * Width + x;
                var (one, other) = (on[first] ? opacity[first] : 0, on[second] ? opacity[second] : 0);
                var from = At(cut, x, y);
                var (step, before, after) = (Math.Abs(one - other), 0f, 0f);
                var (shown, shownNext) = (Math.Max(LeastShown, 1 - one / 255f), Math.Max(LeastShown, 1 - other / 255f));
                for (var band = 0; band < 3; band++)
                {
                    var (own, ownNext) = (on[first] ? colour[3 * first + band] : 0, on[second] ? colour[3 * second + band] : 0);
                    step = Math.Max(step, Math.Abs(own - ownNext));
                    int seen = _cuts[cut].Rgb[from + band], seenNext = _cuts[cut].Rgb[from + next + band];
                    before += Math.Abs(seen - seenNext);
                    after += Math.Abs((seen - own) / shown - (seenNext - ownNext) / shownNext) * Math.Min(shown, shownNext);
                }

                if (step >= BlockStep)
                {
                    var block = y / Block * columns + x / Block;
                    gain[block] += Math.Min(before, MostStep) - Math.Min(after, MostStep);
                    edges[block]++;
                }
            }
        }

        for (var at = 0; at < on.Length; at++)
        {
            var (y, x) = Math.DivRem(at, Width);
            var block = y / Block * columns + x / Block;
            on[at] &= InBox(x, y, Block) || (voters[block] >= WatermarkCopies.MinPages && votes[block] >= Agreed * voters[block]);
        }

        IEnumerable<int> Round(int block)
        {
            for (var y = Math.Max(0, block / columns - 1); y < Math.Min(rows, block / columns + 2); y++)
            {
                for (var x = Math.Max(0, block % columns - 1); x < Math.Min(columns, block % columns + 2); x++)
                {
                    yield return y * columns + x;
                }
            }
        }
    }

    /// <summary>
    /// Drops faint specks: outside the box only what is as opaque as the mark, and its rim, belongs to it, and
    /// anywhere a faint piece apart from the rest does not. The restorer changes the art round each speck it is given.
    /// What is solid beside a faint mark is the page's black edge or a gutter all copies have.
    /// </summary>
    private void DropNoise(bool[] on, byte[] opacity)
    {
        var inside = opacity.Where((_, i) => on[i] && InBox(i % Width, i / Width)).Order().ToArray();
        var solid = inside.Length == 0 ? byte.MaxValue : Math.Max(Sure, SolidShare * inside[inside.Length * 9 / 10]);
        for (var at = 0; at < on.Length; at++)
        {
            var (y, x) = Math.DivRem(at, Width);
            for (var row = Math.Max(0, y - OwnRim); opacity[at] > solid && !InBox(x, y) && row < Math.Min(Height, y + OwnRim + 1); row++)
            {
                for (var column = Math.Max(0, x - OwnRim); column < Math.Min(Width, x + OwnRim + 1); column++)
                {
                    on[row * Width + column] &= InBox(column, row);
                }
            }
        }

        var levels = opacity.Where((_, i) => on[i]).Order().ToArray();
        if (levels.Length == 0)
        {
            return;
        }

        var own = levels[levels.Length * 9 / 10];
        var least = OwnShare * own;
        for (var at = 0; at < on.Length; at++)
        {
            var (y, x) = Math.DivRem(at, Width);
            on[at] &= InBox(x, y) || Near(x, y);
        }

        var seen = new bool[on.Length];
        var piece = new List<int>();
        for (var from = 0; from < on.Length; from++)
        {
            if (!on[from] || seen[from])
            {
                continue;
            }

            piece.Clear();
            piece.Add(from);
            seen[from] = true;
            var most = 0;
            for (var i = 0; i < piece.Count; i++)
            {
                most = Math.Max(most, opacity[piece[i]]);
                var (y, x) = Math.DivRem(piece[i], Width);
                for (var row = Math.Max(0, y - 1); row < Math.Min(Height, y + 2); row++)
                {
                    for (var next = row * Width + Math.Max(0, x - 1); next < row * Width + Math.Min(Width, x + 2); next++)
                    {
                        if (on[next] && !seen[next])
                        {
                            seen[next] = true;
                            piece.Add(next);
                        }
                    }
                }
            }

            if (most < PieceShare * own)
            {
                piece.ForEach(at => on[at] = false);
            }
        }

        bool Near(int x, int y)
        {
            for (var row = Math.Max(0, y - OwnRim); row < Math.Min(Height, y + OwnRim + 1); row++)
            {
                for (var i = row * Width + Math.Max(0, x - OwnRim); i < row * Width + Math.Min(Width, x + OwnRim + 1); i++)
                {
                    if (opacity[i] >= least)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Corrects a see-through mark's colour by the art along its outline. What the mark gives back just inside must on
    /// average be the colour the page has just outside. Copies that all lie on bluish art fit a mark that is a little too
    /// blue as well as the right one, and would come out yellowish.
    /// </summary>
    public WatermarkInk Level(WatermarkInk whole)
    {
        var (inside, beside) = Outline(whole);
        var off = new List<float[]>();
        var bands = new[] { new List<float>(), new List<float>(), new List<float>() };
        Span<float> miss = stackalloc float[3];
        for (var i = 0; i < _cuts.Count; i++)
        {
            if (!_shifts[i].In)
            {
                continue;
            }

            Array.ForEach(bands, b => b.Clear());
            for (var n = 0; n < inside.Count; n++)
            {
                var (y, x) = Math.DivRem(inside[n], Width);
                if (!OnPage(i, x, y) || PageBeside(i, beside[n], whole) is not { } page)
                {
                    continue;
                }

                var (from, through) = (At(i, x, y), 1 - whole.Opacity[inside[n]] / 255f);
                for (var band = 0; band < 3; band++)
                {
                    miss[band] = (_cuts[i].Rgb[from + band] - whole.Colour[3 * inside[n] + band]) / through - page[band];
                }

                // More than this is a line of the art, or another panel.
                if (Math.Max(Math.Abs(miss[0]), Math.Max(Math.Abs(miss[1]), Math.Abs(miss[2]))) < MostOff)
                {
                    for (var band = 0; band < 3; band++)
                    {
                        bands[band].Add(miss[band]);
                    }
                }
            }

            if (bands[0].Count >= LeastBeside)
            {
                off.Add([.. bands.Select(Median)]);
            }
        }

        if (off.Count < LeastLevel)
        {
            return whole;
        }

        var colour = (byte[])whole.Colour.Clone();
        for (var band = 0; band < 3; band++)
        {
            var values = off.ConvertAll(o => o[band]);
            var middle = Median(values);
            var error = 1.85f * Median(values.ConvertAll(v => Math.Abs(v - middle))) / MathF.Sqrt(values.Count) + 0.3f;
            if (Math.Abs(middle) <= Math.Max(LeastOff, 3 * error))
            {
                continue;
            }

            for (var at = 0; at < whole.Opacity.Length; at++)
            {
                var opacity = whole.Opacity[at] / 255f;
                if (opacity > 0)
                {
                    colour[3 * at + band] = (byte)Math.Clamp(colour[3 * at + band] + (1 - opacity) * middle * Math.Min(1, opacity / FullFrom) + 0.5f, 0, 255);
                }
            }
        }

        return new WatermarkInk(Width, Height, colour, whole.Opacity);
    }

    /// <summary>The see-through pixels of a mark a few pixels inside its outline, and for each the nearest pixel clear of the mark.</summary>
    private (List<int> Inside, List<int> Beside) Outline(WatermarkInk whole)
    {
        var (nearest, steps, queue) = (new int[Width * Height], new int[Width * Height], new Queue<int>());
        for (var at = 0; at < nearest.Length; at++)
        {
            nearest[at] = -1;
            if (IsClear(whole, at))
            {
                nearest[at] = at;
                queue.Enqueue(at);
            }
        }

        var (inside, beside) = (new List<int>(), new List<int>());
        while (queue.TryDequeue(out var at))
        {
            if (steps[at] >= InsideFrom && whole.Opacity[at] is > SeeThrough and < 255 - 2 * SeeThrough)
            {
                inside.Add(at);
                beside.Add(nearest[at]);
            }

            var (y, x) = Math.DivRem(at, Width);
            for (var row = Math.Max(0, y - 1); steps[at] < InsideTo && row < Math.Min(Height, y + 2); row++)
            {
                for (var next = row * Width + Math.Max(0, x - 1); next < row * Width + Math.Min(Width, x + 2); next++)
                {
                    if (nearest[next] < 0)
                    {
                        (nearest[next], steps[next]) = (nearest[at], steps[at] + 1);
                        queue.Enqueue(next);
                    }
                }
            }
        }

        return (inside, beside);
    }

    /// <summary>Whether nothing of the mark lies within <see cref="Beside"/> pixels.</summary>
    private bool IsClear(WatermarkInk whole, int at)
    {
        var (y, x) = Math.DivRem(at, Width);
        for (var row = Math.Max(0, y - Beside); row <= Math.Min(Height - 1, y + Beside); row++)
        {
            if (whole.Opacity.AsSpan(row * Width + Math.Max(0, x - Beside), Math.Min(Width - 1, x + Beside) - Math.Max(0, x - Beside) + 1).ContainsAnyInRange((byte)Seen, byte.MaxValue))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The page's mean colour round a pixel clear of the mark. Null at a white or black gutter, which says nothing of the art.</summary>
    private float[]? PageBeside(int cut, int at, WatermarkInk whole)
    {
        var (y, x) = Math.DivRem(at, Width);
        var (sum, count) = (new float[3], 0);
        for (var row = Math.Max(0, y - Beside); row <= Math.Min(Height - 1, y + Beside); row++)
        {
            for (var column = Math.Max(0, x - Beside); column <= Math.Min(Width - 1, x + Beside); column++)
            {
                if (whole.Opacity[row * Width + column] >= Seen || !OnPage(cut, column, row))
                {
                    continue;
                }

                var rgb = _cuts[cut].Rgb.AsSpan(At(cut, column, row), 3);
                if (Math.Min(rgb[0], Math.Min(rgb[1], rgb[2])) < 250 && Math.Max(rgb[0], Math.Max(rgb[1], rgb[2])) > 5)
                {
                    (sum[0], sum[1], sum[2], count) = (sum[0] + rgb[0], sum[1] + rgb[1], sum[2] + rgb[2], count + 1);
                }
            }
        }

        return count < 8 ? null : [sum[0] / count, sum[1] / count, sum[2] / count];
    }

    private static float Median(List<float> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
    }

    /// <summary>Where a pixel of a lined-up cut-out lies in its bytes.</summary>
    private int At(int cut, int x, int y) => 3 * ((y + Reach + _shifts[cut].Y) * Stride + x + Reach + _shifts[cut].X);

    private bool InBox(int x, int y, int around = 0) =>
        x >= _aroundX - around && y >= _aroundY - around && x < _aroundX + _repeat.Width + around && y < _aroundY + _repeat.Height + around;

    /// <summary>
    /// The mark cut from an estimate over the whole cut-out, and its corner from the box's. Null when there is
    /// hardly anything in it, or when it does not fit the pages it came from.
    /// </summary>
    public (WatermarkInk Ink, int X, int Y)? Settle(WatermarkInk whole)
    {
        if (whole.Trim() is not { } own)
        {
            return null;
        }

        var clear = new List<float>();
        for (var i = 0; i < _cuts.Count; i++)
        {
            if (_shifts[i].In)
            {
                clear.Add(own.Ink.Place(_cuts[i].Rgb, Stride, Height + 2 * Reach, Reach + _shifts[i].X + own.X, Reach + _shifts[i].Y + own.Y, Reach - 2).Clear);
            }
        }

        // The copies may all have moved the same way, and then the mark lies off its boxes by as much.
        var (byX, byY) = (Middle(s => s.X), Middle(s => s.Y));
        return clear.Order().ElementAt(clear.Count / 2) < Clear ? null : (own.Ink, own.X - _aroundX + byX, own.Y - _aroundY + byY);
    }

    /// <summary>
    /// A hit as a copy of the mark that was worked out, stored under <paramref name="number"/>. The box then covers
    /// the whole mark wherever it turns out to lie within <see cref="Reach"/>. Null for another mark, and on a page
    /// of another width, where the site drew it at another size.
    /// </summary>
    public WatermarkHit? Name(WatermarkHit hit, int number, (WatermarkInk Ink, int X, int Y) known)
    {
        if (hit.Mark != _repeat.Mark || !SameWidth(hit))
        {
            return null;
        }

        return At(hit, number, known.Ink, hit.X + known.X, hit.Y + known.Y);
    }

    /// <summary>
    /// Names the hits of a page that were not taken for a copy of any mark, where one that was worked out lies
    /// there after all: the copies' stamp can miss one in busy art that the detector still saw. A hit that no mark
    /// fits well is then compared with each at other sizes.
    /// </summary>
    public static void Recognise(List<WatermarkHit> hits, int page, NativeRaster raster, IReadOnlyList<WatermarkCutouts> known, IReadOnlyList<WatermarkInk> inks)
    {
        for (var i = 0; i < hits.Count; i++)
        {
            if (hits[i].Page != page || !hits[i].Size.Same)
            {
                continue;
            }

            if (hits[i].Mark < 0)
            {
                hits[i] = known.Select((k, n) => k.Recognise(hits[i], n, inks[n], raster)).FirstOrDefault(h => h is not null) ?? hits[i];
            }

            var hit = hits[i];
            var clear = hit.Mark < 0 ? 1 : inks[hit.Mark].Place(raster.Span, raster.Width, raster.Height, hit.X, hit.Y, Reach).Clear;
            if (clear is 0 or >= FitsWell)
            {
                continue;
            }

            clear = Math.Max(clear, FitsSized);
            foreach (var (number, mark) in inks.Index().Where(m => known[m.Index].SameWidth(hit)))
            {
                if (WatermarkSizes.Find(mark, hit.Box, raster) is { } sized
                    && sized.Ink.Place(raster.Span, raster.Width, raster.Height, sized.X, sized.Y, Reach).Clear is var better && better > clear
                    && At(hit, number, sized.Ink, sized.X, sized.Y) is { } found)
                {
                    (hits[i], clear) = (found with { Size = sized.Size }, better);
                }
            }
        }
    }

    private WatermarkHit? Recognise(WatermarkHit hit, int number, WatermarkInk ink, NativeRaster page)
    {
        if (!SameWidth(hit))
        {
            return null;
        }

        var box = hit.Box;
        var (x, y, clear) = ink.Find(
            page.Span, page.Width, page.Height,
            Math.Min(box.X, box.Right - ink.Width) - Around, Math.Min(box.Y, box.Bottom - ink.Height) - Around,
            Math.Max(box.X, box.Right - ink.Width) + Around, Math.Max(box.Y, box.Bottom - ink.Height) + Around, Reach);
        return clear > Fits ? At(hit, number, ink, x, y) : null;
    }

    /// <summary>Whether a hit lies on a page of the width the mark was worked out for.</summary>
    public bool SameWidth(WatermarkHit hit) => Math.Abs(hit.PageWidth - _repeat.PageWidth) <= _repeat.PageWidth / 100;

    internal static WatermarkHit? At(WatermarkHit hit, int number, WatermarkInk ink, int x, int y)
    {
        var (left, top) = (Math.Max(0, x - Reach), Math.Max(0, y - Reach));
        var (right, bottom) = (Math.Min(hit.PageWidth, x + ink.Width + Reach), Math.Min(hit.PageHeight, y + ink.Height + Reach));
        return right <= left || bottom <= top
            ? null
            : hit with { Mark = number, X = x, Y = y, Box = new WatermarkBox(left, top, right - left, bottom - top, hit.Box.Score) };
    }
}
