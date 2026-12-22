using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

/// <summary>
/// What the reader leaves out of a chapter: whole pages at its start and end, how far down the first
/// page it shows (0 to 1) a banner fused into that page ends, and what share of the last page it shows
/// (0 to 1, from its bottom) a banner fused into the bottom of that page takes.
/// </summary>
public sealed record CreditPages(int HeadPages, double HeadOffset, int TailPages, double TailOffset = 0)
{
    public static readonly CreditPages None = new(0, 0, 0, 0);
}

/// <summary>
/// A repeated page at one edge of a chapter that may be hidden: <paramref name="Page"/> pages from the
/// edge (0 is the first page of a head, the last of a tail), the share of it that repeats from the edge
/// (1 for a whole page, less for a banner fused into the top of a head's slice or the bottom of a tail's),
/// and whether the colour rule takes it for a scanlator's.
/// </summary>
public sealed record CreditCandidate(int Page, double Share, bool Colour);

/// <summary>A chapter's <see cref="CreditCandidate"/>s at each edge, edge inward.</summary>
public sealed record CreditCandidates(
    int PageCount, IReadOnlyList<CreditCandidate> Head, IReadOnlyList<CreditCandidate> Tail)
{
    public static readonly CreditCandidates None = new(0, [], []);
}

/// <summary>
/// One page shrunk for <see cref="CreditDetector"/>: its grey rows, and for each row how many of its
/// <see cref="CreditDetector.Width"/> pixels are in colour and how many are white.
/// </summary>
public sealed record CreditPage(GreyPage Grey, byte[] Colour, byte[] White)
{
    public int Height => Grey.Height;
}

/// <summary>
/// Finds scanlator credit, recruitment, donation and notice pages at a chapter's start and end, so
/// the reader can leave them out. Publisher pages (colophons, "localized by" and "to be continued"
/// cards, title and logo pages) are kept.
/// <para>
/// Credit pages repeat: the same rows of pixels, in the same order, sit at the same edge of nearby
/// chapters. Each edge is taken as a strip of rows from the edge inward, shrunk like
/// <see cref="RecapDetector"/>'s, and a row counts as repeated when it lies on a run of matching rows
/// against at least two of the nearby chapters' same edge. Comparing head with head and tail with
/// tail is what keeps a recap of the previous chapter from ever counting. Whole-page hashes were
/// tried first and missed webtoons, where aggregators fuse their banner into a tall slice with story
/// art; rows find the banner and where it ends.
/// </para>
/// <para>
/// Measured on 1,392 chapters of 24 whole series (2026-11-12, scripts in the git-ignored
/// <c>research/credit-pages</c>), before the colour test below: 490 chapters got at least one whole page hidden and 190 a banner cut
/// at the top of a slice. 48 hidden pages and 24 cut lines checked by eye held no story art; about
/// one in six hidden pages was a title, logo or repeated cover page.
/// </para>
/// <para>
/// Only scanlator pages are hidden. The repeated pages are candidates (<see cref="Candidates"/>):
/// the Api reads the text on each and asks <see cref="CreditText"/>, then <see cref="Settle"/>
/// hides the run of accepted pages from each edge. Without OCR the colour rule judges alone
/// (<see cref="Find"/>). Publisher legal pages are black and white and scanlator pages almost
/// always in colour; in a colour chapter, where everything is in colour, a publisher's title card
/// is a logo on a white ground. So a repeated page passes when it is in colour, and in a colour
/// chapter only when it is not mostly white. On the hand-labelled pages (2026-11-12) colour kept
/// 101 of 116 scanlator pages hidden, 0 of 53 publisher pages and 9 of 44 title or cover pages;
/// the text rule 115, 0 and 1. Colour misses black and white scanlator pages, and scan banners on a
/// white ground in colour chapters, and still hides repeated colour covers.
/// </para>
/// </summary>
public static class CreditDetector
{
    public const int Width = RecapDetector.Width;

    /// <summary>
    /// <see cref="ShrinkThumb"/> counts each row's colour and white pixels in bytes, so a row can hold at
    /// most 255 pixels. This stops compiling once <see cref="Width"/> no longer fits a byte.
    /// </summary>
    private const byte RowCountCeiling = Width;

    /// <summary>Bumped whenever a change to matching or settling could change an answer; stored answers below it are found again.</summary>
    public const int Version = 2;

    /// <summary>Bumped whenever <see cref="Shrink"/> or <see cref="Edge.Of"/> would produce different strips; stored strips below it are decoded again.</summary>
    public const int StripVersion = 1;

    /// <summary>Pages an edge strip may take from the chapter's edge inward.</summary>
    public const int EdgePages = 4;

    /// <summary>Rows an edge strip collects before pairing. A page taller than what is left is cut.</summary>
    public const int EdgeRows = 384;

    /// <summary>Nearby chapters on each side compared against, in reading order.</summary>
    public const int References = 3;

    /// <summary>A reference shorter than this is not compared: its edges are the whole chapter.</summary>
    public const int MinReferencePages = 4;

    /// <summary>A chapter shorter than this hides nothing.</summary>
    public const int MinPages = 6;

    /// <summary>Mean grey difference across a paired row below which two rows show the same thing.</summary>
    private const float MatchTolerance = 12f;

    /// <summary>A paired row with this little spread or less is blank or flat and proves nothing.</summary>
    private const float InfoSpread = 8f;

    /// <summary>Informative matching rows a run needs before it counts.</summary>
    private const int MinRun = 6;

    /// <summary>References a row has to be repeated in.</summary>
    private const int Support = 2;

    /// <summary>Informative rows in a row that may match nothing before the region ends.</summary>
    private const int MaxGap = 4;

    /// <summary>Paired rows that may be hidden, about five page widths.</summary>
    private const int MaxRows = 160;

    /// <summary>A run starting this close to the edge on a diagonal this close to the edge's is the edge itself.</summary>
    private const int EdgeSlack = 2;

    /// <summary>A reference whose run from the edge reaches this close to the shorter strip's end is the same chapter again.</summary>
    private const int DuplicateSlack = 4;

    /// <summary>
    /// A reference covering this share of the informative rows in the strip's innermost quarter is the
    /// same chapter again, even when a dark or damaged row breaks the run from the edge. Credits end
    /// before that quarter; a copy of the chapter does not.
    /// </summary>
    private const double DuplicateShare = 0.9;

    /// <summary>A region reaching this close to the strip's end did not end at all: the strip ran out.</summary>
    private const int EndSlack = 2;

    /// <summary>Share of a page's rows the region has to cover for the page to be hidden whole.</summary>
    private const double WholeShare = 0.9;

    /// <summary>Whole pages hidden at either edge at most.</summary>
    private const int MaxPagesPerEdge = 3;

    /// <summary>A banner ending this close to the top of the first page shown is not worth moving for.</summary>
    private const double MinOffset = 0.03;

    /// <summary>A pixel whose channels spread further apart than this is in colour.</summary>
    private const int ColourSpread = 40;

    /// <summary>A pixel whose every channel is above this is white.</summary>
    private const int WhiteFloor = 235;

    /// <summary>
    /// Rows with less colour than this share of their pixels are black and white: beyond the repeated
    /// region they make the chapter grey, and a repeated page this grey is a publisher's.
    /// </summary>
    private const double ColourShare = 0.02;

    /// <summary>Rows beyond the repeated region an edge needs before its colour says anything about the chapter.</summary>
    private const int MinChapterRows = 64;

    /// <summary>In a colour chapter, a repeated page at least this white is a logo on a white ground: a title card.</summary>
    private const double MaxWhiteShare = 0.5;

    /// <summary>Both edges of a chapter shrunk into strips, the unit cached and compared.</summary>
    public sealed record Edges(Edge Head, Edge Tail)
    {
        public int Bytes => Head.Bytes + Tail.Bytes;

        public void Write(BinaryWriter writer)
        {
            Head.Write(writer);
            Tail.Write(writer);
        }

        public static Edges Read(BinaryReader reader) => new(Edge.Read(reader), Edge.Read(reader));
    }

    /// <summary>
    /// One edge of a chapter: rows from the edge inward, at most <see cref="EdgeRows"/> of them over at
    /// most <see cref="EdgePages"/> pages. A tail's rows run bottom up, so index 0 is always the edge.
    /// </summary>
    public sealed class Edge
    {
        private readonly byte[] _rows;
        private readonly byte[] _colour;
        private readonly byte[] _white;
        private readonly int[] _kept;
        private readonly int[] _full;

        private Edge(byte[] rows, byte[] colour, byte[] white, int[] kept, int[] full)
        {
            _rows = rows;
            _colour = colour;
            _white = white;
            _kept = kept;
            _full = full;
        }

        public int Bytes => _rows.Length + _colour.Length + _white.Length;

        internal int Pages => _kept.Length;

        internal int RowCount => _colour.Length;

        internal int Kept(int page) => _kept[page];

        internal int Full(int page) => _full[page];

        internal ReadOnlySpan<byte> Rows => _rows;

        /// <summary>The strip as <see cref="Read"/> takes it back.</summary>
        public void Write(BinaryWriter writer)
        {
            writer.Write(_kept.Length);
            for (var p = 0; p < _kept.Length; p++)
            {
                writer.Write(_kept[p]);
                writer.Write(_full[p]);
            }

            writer.Write(_colour.Length);
            writer.Write(_rows);
            writer.Write(_colour);
            writer.Write(_white);
        }

        /// <summary>A strip <see cref="Write"/> stored. Throws on a stream that does not hold one.</summary>
        public static Edge Read(BinaryReader reader)
        {
            var pages = reader.ReadInt32();
            if (pages is < 0 or > EdgePages)
            {
                throw new InvalidDataException("Not a credit edge strip.");
            }

            var kept = new int[pages];
            var full = new int[pages];
            for (var p = 0; p < pages; p++)
            {
                kept[p] = reader.ReadInt32();
                full[p] = reader.ReadInt32();
            }

            var count = reader.ReadInt32();
            if (count < 0 || count > EdgeRows || kept.Sum() != count)
            {
                throw new InvalidDataException("Not a credit edge strip.");
            }

            var rows = reader.ReadBytes(count * Width);
            var colour = reader.ReadBytes(count);
            var white = reader.ReadBytes(count);
            if (rows.Length != count * Width || colour.Length != count || white.Length != count)
            {
                throw new EndOfStreamException();
            }

            return new Edge(rows, colour, white, kept, full);
        }

        /// <summary>The share of the pixels in <paramref name="count"/> rows from <paramref name="from"/> that are in colour, and that are white.</summary>
        internal (double Colour, double White) Shares(int from, int count)
        {
            if (count <= 0)
            {
                return (0, 0);
            }

            var (colour, white) = (0, 0);
            for (var r = from; r < from + count; r++)
            {
                colour += _colour[r];
                white += _white[r];
            }

            return ((double)colour / (count * Width), (double)white / (count * Width));
        }

        /// <summary>
        /// The strip from <paramref name="pages"/>, ordered from the edge inward: a head's first page
        /// first, a tail's last page first. The strip stops at a page that could not be read (null), so
        /// what is hidden is always a run of pages from the edge.
        /// </summary>
        public static Edge Of(IReadOnlyList<CreditPage?> pages, bool tail)
        {
            var kept = new List<int>();
            var full = new List<int>();
            var rows = new List<byte>();
            var colour = new List<byte>();
            var white = new List<byte>();
            for (var p = 0; p < Math.Min(EdgePages, pages.Count) && colour.Count < EdgeRows; p++)
            {
                if (pages[p] is not { } page || page.Height <= 0)
                {
                    break;
                }

                var keep = Math.Min(page.Height, EdgeRows - colour.Count);
                for (var r = 0; r < keep; r++)
                {
                    var source = tail ? page.Height - 1 - r : r;
                    rows.AddRange(page.Grey.Pixels.AsSpan(source * Width, Width));
                    colour.Add(page.Colour[source]);
                    white.Add(page.White[source]);
                }

                kept.Add(keep);
                full.Add(page.Height);
            }

            return new Edge([.. rows], [.. colour], [.. white], [.. kept], [.. full]);
        }
    }

    /// <summary>
    /// Shrinks a page image for <see cref="Edge.Of"/> in one decode: <see cref="Width"/> columns of grey,
    /// as <see cref="RecapDetector.Shrink"/> makes them, and each row's colour and white pixels counted
    /// on the sRGB thumbnail with any alpha flattened onto white. Throws when libvips (or libjxl, for a
    /// JPEG XL page) cannot read it.
    /// </summary>
    public static CreditPage Shrink(byte[] image)
    {
        using var thumb = ImageCodec.Thumbnail(image, Width, 10_000_000, Enums.Size.Both);
        return ShrinkThumb(thumb);
    }

    /// <inheritdoc cref="Shrink(byte[])"/>
    public static CreditPage Shrink(Stream image)
    {
        using var thumb = ImageCodec.ThumbnailLoaded(image, Width, 10_000_000, Enums.Size.Both);
        try
        {
            var result = ShrinkThumb(thumb.Image);
            thumb.ThrowIfReadFailed();
            return result;
        }
        catch
        {
            thumb.ThrowIfReadFailed();
            throw;
        }
    }

    private static CreditPage ShrinkThumb(VipsImage thumb)
    {
        using var srgb = thumb.Colourspace(Enums.Interpretation.Srgb);
        using var flat = srgb.HasAlpha() ? srgb.Flatten(background: [255, 255, 255]) : srgb.Copy();
        using var exact = flat.Width == Width ? flat.Copy() : flat.Resize((double)Width / flat.Width, vscale: 1.0);
        using var cast = exact.Cast(Enums.BandFormat.Uchar);

        var height = cast.Height;
        var bands = cast.Bands;
        var pixels = cast.WriteToMemory<byte>();
        var colour = new byte[height];
        var white = new byte[height];
        var hasChroma = false;

        if (bands >= 3)
        {
            for (var y = 0; y < height; y++)
            {
                var at = y * Width * bands;
                byte rowColour = 0;
                byte rowWhite = 0;
                for (var x = 0; x < Width; x++, at += bands)
                {
                    int r = pixels[at], g = pixels[at + 1], b = pixels[at + 2];
                    if (r == g && g == b)
                    {
                        if (r > WhiteFloor)
                        {
                            rowWhite++;
                        }
                    }
                    else
                    {
                        hasChroma = true;
                        var max = Math.Max(r, Math.Max(g, b));
                        var min = Math.Min(r, Math.Min(g, b));
                        if (max - min > ColourSpread)
                        {
                            rowColour++;
                        }

                        if (min > WhiteFloor)
                        {
                            rowWhite++;
                        }
                    }
                }

                colour[y] = rowColour;
                white[y] = rowWhite;
            }
        }
        else
        {
            hasChroma = true;
            for (var y = 0; y < height; y++)
            {
                var at = y * Width * bands;
                byte rowColour = 0;
                byte rowWhite = 0;
                for (var x = 0; x < Width; x++, at += bands)
                {
                    int max = pixels[at], min = pixels[at];
                    for (var c = 1; c < bands; c++)
                    {
                        max = Math.Max(max, pixels[at + c]);
                        min = Math.Min(min, pixels[at + c]);
                    }

                    if (max - min > ColourSpread)
                    {
                        rowColour++;
                    }

                    if (min > WhiteFloor)
                    {
                        rowWhite++;
                    }
                }

                colour[y] = rowColour;
                white[y] = rowWhite;
            }
        }

        byte[] grey;
        if (hasChroma)
        {
            // Keep colour-to-grey conversion bit-identical to libvips Colourspace(Bw) so stored StripVersion 1
            // strips, bank entries and notice fingerprints match across installs and versions.
            using var fromMem = VipsImage.NewFromMemory(pixels, Width, height, bands, Enums.BandFormat.Uchar);
            using var tagged = fromMem.Copy(interpretation: Enums.Interpretation.Srgb);
            using var bw = tagged.Colourspace(Enums.Interpretation.Bw);
            using var band = bw.Bands > 1 ? bw.ExtractBand(0) : bw.Copy();
            using var greyImg = band.Format == Enums.BandFormat.Uchar ? band.Copy() : band.Cast(Enums.BandFormat.Uchar);
            grey = greyImg.WriteToMemory<byte>();
        }
        else
        {
            // Every pixel is neutral, so its grey level is any one channel.
            grey = new byte[height * Width];
            for (int i = 0, at = 0; i < grey.Length; i++, at += bands)
            {
                grey[i] = pixels[at];
            }
        }

        return new CreditPage(new GreyPage(grey, height), colour, white);
    }

    /// <summary>
    /// What to hide in a chapter of <paramref name="pageCount"/> pages, from its edges compared with
    /// those of the chapters near it (up to <see cref="References"/> each side, in any order), judging
    /// each repeated page by colour alone.
    /// </summary>
    public static CreditPages Find(int pageCount, Edges chapter, IReadOnlyList<Edges> references)
    {
        var candidates = Candidates(pageCount, chapter, references);
        return Settle(candidates, Leading(candidates.Head), Leading(candidates.Tail));
    }

    /// <summary>How many candidates from the edge the colour rule accepts before the first it does not.</summary>
    private static int Leading(IReadOnlyList<CreditCandidate> edge)
    {
        var count = 0;
        while (count < edge.Count && edge[count].Colour)
        {
            count++;
        }

        return count;
    }

    /// <summary>
    /// The repeated pages at each edge of the chapter, edge inward, each with the colour rule's
    /// verdict, for a caller that judges them some other way (<see cref="Settle"/> takes the result).
    /// Pages past what the caps could ever hide are left out, so nothing judges them for nothing.
    /// </summary>
    public static CreditCandidates Candidates(int pageCount, Edges chapter, IReadOnlyList<Edges> references)
    {
        if (pageCount < MinPages || references.Count < Support)
        {
            return CreditCandidates.None;
        }

        var head = Covered(chapter.Head, [.. references.Select(r => r.Head)]);
        var tail = Covered(chapter.Tail, [.. references.Select(r => r.Tail)]);
        var grey = IsGrey((chapter.Head, head), (chapter.Tail, tail));
        var limit = Math.Min(MaxPagesPerEdge, pageCount / 3);
        return new CreditCandidates(
            pageCount,
            EdgeCandidates(chapter.Head, head, grey, limit),
            EdgeCandidates(chapter.Tail, tail, grey, limit));
    }

    /// <summary>
    /// Candidates at one edge of <paramref name="chapter"/> found against one credit region already
    /// accepted elsewhere (a bank entry: that chapter's strip of the same edge), as if two neighbours
    /// repeated it. A credit pasted into one chapter of a series, which nothing nearby repeats, is found
    /// this way when the same group's notice was seen in any other chapter. The text judge still
    /// decides: a bank match alone also catches blank margins.
    /// </summary>
    public static IReadOnlyList<CreditCandidate> BankCandidates(int pageCount, Edges chapter, Edge entry, bool tail)
    {
        var pair = tail
            ? new Edges(Edge.Of([], tail: false), entry)
            : new Edges(entry, Edge.Of([], tail: true));
        var found = Candidates(pageCount, chapter, [pair, pair]);
        // Tail partials come from repetition only: the bank route was not measured for them.
        return tail ? [.. found.Tail.Where(c => c.Share >= 1)] : found.Head;
    }

    /// <summary>Rows a <see cref="BankSignature"/> holds, from the first informative one.</summary>
    public const int SignatureRows = 12;

    /// <summary>A row whose grey values spread wider than this (standard deviation) shows something.</summary>
    private const double SignatureSpread = 12;

    /// <summary>
    /// The first informative rows at an edge, for <see cref="Alike"/>: a cheap test run before
    /// <see cref="BankCandidates"/>, which on its own would cost seconds per chapter against a few
    /// hundred entries. Null for an edge with too few rows to say anything.
    /// </summary>
    public static BankSignature? SignatureOf(Edge edge)
    {
        var rows = edge.Rows;
        for (var r = 0; r + SignatureRows <= edge.RowCount; r++)
        {
            if (Spread(rows.Slice(r * Width, Width)) > SignatureSpread)
            {
                return new BankSignature(r, rows.Slice(r * Width, SignatureRows * Width).ToArray());
            }
        }

        return null;
    }

    /// <summary>
    /// Whether two edges may show the same thing: their first informative rows start within a few rows
    /// of each other and, at some shift of up to two rows, at most three of the twelve differ by more
    /// than a mean of 24 grey levels. Measured on the 4,942-chapter scan (2026-11-13, git-ignored
    /// <c>research/credit-pages/2026-11-13-lone-credits</c>): 0.7% of pairs pass, and 33 of 34 credits
    /// the full match found still do.
    /// </summary>
    public static bool Alike(BankSignature a, BankSignature b)
    {
        if (Math.Abs(a.First - b.First) > 6)
        {
            return false;
        }

        for (var shift = -2; shift <= 2; shift++)
        {
            var bad = 0;
            for (var i = 0; i < SignatureRows && bad <= 3; i++)
            {
                var j = i + shift;
                if (j < 0 || j >= SignatureRows)
                {
                    continue;
                }

                var d = 0;
                for (var x = 0; x < Width; x++)
                {
                    d += Math.Abs(a.Rows[i * Width + x] - b.Rows[j * Width + x]);
                }

                if (d > 24 * Width)
                {
                    bad++;
                }
            }

            if (bad <= 3)
            {
                return true;
            }
        }

        return false;
    }

    private static double Spread(ReadOnlySpan<byte> row)
    {
        double sum = 0, squares = 0;
        foreach (var v in row)
        {
            sum += v;
            squares += v * (double)v;
        }

        var mean = sum / row.Length;
        return Math.Sqrt(Math.Max(0, squares / row.Length - mean * mean));
    }

    /// <summary>
    /// What to hide once <paramref name="headAccepted"/> candidates from the head and
    /// <paramref name="tailAccepted"/> from the tail are known to be a scanlator's: the run from each
    /// edge stops at the first that is not, and the caps apply after. A partial page at either edge counts
    /// only when the whole pages before it were all kept.
    /// </summary>
    public static CreditPages Settle(CreditCandidates candidates, int headAccepted, int tailAccepted)
    {
        var (headPages, headShare) = Accepted(candidates.Head, headAccepted);
        var (tailPages, tailShare) = Accepted(candidates.Tail, tailAccepted);

        if (headPages > MaxPagesPerEdge)
        {
            headPages = MaxPagesPerEdge;
            headShare = 0;
        }

        var allowed = candidates.PageCount / 3;
        if (headPages > allowed)
        {
            headPages = allowed;
            headShare = 0;
        }

        var cappedTail = Math.Max(0, Math.Min(Math.Min(tailPages, MaxPagesPerEdge), allowed - headPages));
        if (cappedTail != tailPages)
        {
            tailPages = cappedTail;
            tailShare = 0;
        }

        if (headShare < MinOffset)
        {
            headShare = 0;
        }

        if (tailShare < MinOffset)
        {
            tailShare = 0;
        }

        return new CreditPages(headPages, Math.Round(headShare, 4), tailPages, Math.Round(tailShare, 4));
    }

    private static (int Pages, double Share) Accepted(IReadOnlyList<CreditCandidate> edge, int accepted)
    {
        var pages = 0;
        var share = 0.0;
        for (var c = 0; c < Math.Min(accepted, edge.Count); c++)
        {
            if (edge[c].Share >= 1)
            {
                pages++;
            }
            else
            {
                share = edge[c].Share;
            }
        }

        return (pages, share);
    }

    /// <summary>Rows of the edge, before pairing, that are repeated at the same edge of the references; 0 for none.</summary>
    private static int Covered(Edge edge, IReadOnlyList<Edge> references)
    {
        var a = new Strip();
        a.Fill(edge, 0, 0);
        var work = new Matcher(a);
        return MayStart(a, references, work) ? Region(a, references, work) * 2 : 0;
    }

    /// <summary>
    /// Fills <paramref name="b"/> with a reference's strip at one <see cref="Down"/> and <see cref="Across"/>
    /// step, the unshifted one first. Aggregators paste the same notice a few pixels off from one chapter to the next
    /// (Thunderscans' on Shadow Slave moves 2 px across and 18 px down), and after shrinking that puts
    /// thin text lines part way between two paired rows or columns, where they match on no diagonal.
    /// Only the reference is shifted: the chapter's own rows stay sharp, so unrelated rows of thin
    /// line art come no closer.
    /// </summary>
    private static void Place(Strip b, Edge reference, int placement) =>
        b.Fill(reference, placement / Across.Length, Across[placement % Across.Length]);

    private static int Placements => Down * Across.Length;

    /// <summary>Steps of half a source row a reference is moved down by, so a quarter of a paired row at most is left over.</summary>
    private const int Down = 4;

    /// <summary>Shares of a column a reference is moved across by.</summary>
    private static readonly float[] Across = [0, -0.25f, 0.25f, -0.5f, 0.5f];

    /// <summary>
    /// Whether the chapter is black and white, judged on the rows beyond each edge's repeated region:
    /// the lower colour share of the edges with enough of them. Neither edge having enough counts as
    /// colour, the case that hides less.
    /// </summary>
    private static bool IsGrey(params (Edge Edge, int Covered)[] edges)
    {
        double? lowest = null;
        foreach (var (edge, covered) in edges)
        {
            var left = edge.RowCount - covered;
            if (left < MinChapterRows)
            {
                continue;
            }

            var share = edge.Shares(covered, left).Colour;
            lowest = lowest is { } low ? Math.Min(low, share) : share;
        }

        return lowest < ColourShare;
    }

    /// <summary>Whether rows of a repeated page look like a scanlator's: in colour, and in a colour chapter not mostly white.</summary>
    private static bool Scanlator(Edge edge, int from, int count, bool grey)
    {
        var (colour, white) = edge.Shares(from, count);
        return colour > ColourShare && (grey || white < MaxWhiteShare);
    }

    /// <summary>
    /// The whole pages inside the repeated region at this edge, then the page the region ends part way
    /// into (only when the region covers enough of it to move for), at most
    /// <paramref name="limit"/> whole pages. A page cut by the row budget was never seen whole, so it is
    /// never a whole candidate.
    /// </summary>
    private static List<CreditCandidate> EdgeCandidates(Edge edge, int covered, bool grey, int limit)
    {
        var found = new List<CreditCandidate>();
        if (covered == 0)
        {
            return found;
        }

        var start = 0;
        for (var p = 0; p < edge.Pages; p++)
        {
            var count = Math.Clamp(covered - start, 0, edge.Kept(p));
            if (count == 0)
            {
                return found;
            }

            var whole = edge.Kept(p) == edge.Full(p) && count >= WholeShare * edge.Full(p);
            if (!whole)
            {
                var share = (double)count / edge.Full(p);
                if (share >= MinOffset)
                {
                    found.Add(new CreditCandidate(p, share, Scanlator(edge, start, count, grey)));
                }

                return found;
            }

            if (found.Count == limit)
            {
                // A further whole page would be capped away, and so would the banner behind it.
                return found;
            }

            found.Add(new CreditCandidate(p, 1, Scanlator(edge, start, edge.Kept(p), grey)));
            start += edge.Kept(p);
        }

        return found;
    }

    /// <summary>
    /// Whether <see cref="Region"/> could find anything: it needs one of the first <see cref="MaxGap"/> + 1
    /// informative rows repeated in <see cref="Support"/> references. Looks at the runs over those rows only,
    /// which is a fraction of the strip, and takes a reference that is the same chapter again for one that
    /// counts, so it never says no where the full comparison would find a region.
    /// </summary>
    private static bool MayStart(Strip a, IReadOnlyList<Edge> references, Matcher work)
    {
        var first = new List<int>();
        for (var i = 0; i < Math.Min(a.Count, MaxRows) && first.Count <= MaxGap; i++)
        {
            if (a.Informative(i))
            {
                first.Add(i);
            }
        }

        if (first.Count == 0)
        {
            return false;
        }

        var support = new int[first.Count];
        var covered = new bool[first[^1] + 1];
        for (var r = 0; r < references.Count; r++)
        {
            Array.Clear(covered);
            for (var p = 0; p < Placements && !first.TrueForAll(i => covered[i]); p++)
            {
                Place(work.B, references[r], p);
                work.CoverStart(covered);
            }

            for (var k = 0; k < first.Count; k++)
            {
                if (covered[first[k]] && ++support[k] >= Support)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Paired rows from the edge that are repeated at the same edge of other chapters, or 0 for none.
    /// A row is repeated in a reference when it lies on a run against any of its placements. The
    /// region starts where <see cref="Support"/> references repeat it, and runs on as far as any one
    /// of them still does: a notice pasted a pixel off in each chapter matches its neighbours to
    /// different depths, and the closest one shows where it ends.
    /// </summary>
    private static int Region(Strip a, IReadOnlyList<Edge> references, Matcher work)
    {
        var support = new int[a.Count];
        var repeats = new List<bool[]>();
        foreach (var reference in references)
        {
            var covered = new bool[a.Count];
            var duplicate = false;
            for (var p = 0; p < Placements; p++)
            {
                Place(work.B, reference, p);
                if (work.Runs())
                {
                    duplicate = true;
                    break;
                }

                for (var i = 0; i < a.Count; i++)
                {
                    covered[i] |= work.Cover[i];
                }
            }

            if (duplicate)
            {
                continue;
            }

            repeats.Add(covered);
            for (var i = 0; i < a.Count; i++)
            {
                if (covered[i])
                {
                    support[i]++;
                }
            }
        }

        var end = Reach(a, 0, i => support[i] >= Support);
        if (end > 0)
        {
            end = repeats.Max(covered => Reach(a, end, i => covered[i]));
        }

        return end == 0 || end >= a.Count - EndSlack ? 0 : end;
    }

    /// <summary>Where a run of <paramref name="repeated"/> rows from <paramref name="from"/> ends, allowing <see cref="MaxGap"/> informative rows that are not.</summary>
    private static int Reach(Strip a, int from, Func<int, bool> repeated)
    {
        var end = from;
        var gap = 0;
        for (var i = from; i < Math.Min(a.Count, MaxRows); i++)
        {
            if (!a.Informative(i))
            {
                continue;
            }

            if (repeated(i))
            {
                end = i + 1;
                gap = 0;
            }
            else if (++gap > MaxGap)
            {
                break;
            }
        }

        return end;
    }

    /// <summary>
    /// Finds runs of matching rows between a chapter's strip and a reference's, along one diagonal of (row
    /// here, row there). Informative matches count toward a run; a flat row against a flat row passes through
    /// without counting; anything else ends it. Works row by row on one bit per pair, so only pairs that match
    /// cost anything past the first bound.
    /// </summary>
    private sealed class Matcher(Strip a)
    {
        private const int Words = (Strip.MaxCount + 63) / 64;

        private ulong[] _row = new ulong[Words];
        private ulong[] _next = new ulong[Words];

        /// <summary>Where the run on each reference row's diagonal started, and its informative rows, for the row above and this one.</summary>
        private short[] _start = new short[Strip.MaxCount], _startNext = new short[Strip.MaxCount];
        private short[] _score = new short[Strip.MaxCount], _scoreNext = new short[Strip.MaxCount];

        /// <summary>The reference's strip, filled again for each placement.</summary>
        public Strip B { get; } = new();

        /// <summary>The chapter's rows that lie on a run, after <see cref="Runs"/>.</summary>
        public bool[] Cover { get; } = new bool[a.Count];

        /// <summary>Fills <see cref="Cover"/> and says whether the reference is the same chapter again.</summary>
        public bool Runs()
        {
            Array.Clear(Cover);
            var b = B;
            if (a.Count == 0 || b.Count == 0)
            {
                return false;
            }

            var fromEdge = 0;
            Array.Clear(_row);
            for (var i = 0; i <= a.Count; i++)
            {
                if (i < a.Count)
                {
                    a.Matches(i, b, _next);
                }
                else
                {
                    Array.Clear(_next);
                }

                // Runs that reached the row above and do not go on into this one, or ran out of reference.
                for (var w = 0; w < Words; w++)
                {
                    var on = (_next[w] >> 1) | (w + 1 < Words ? _next[w + 1] << 63 : 0);
                    for (var ended = _row[w] & ~on; ended != 0; ended &= ended - 1)
                    {
                        var j = (w << 6) + BitOperations.TrailingZeroCount(ended);
                        if (_score[j] < MinRun)
                        {
                            continue;
                        }

                        var start = _start[j];
                        Cover.AsSpan(start, i - start).Fill(true);
                        if (start <= EdgeSlack && Math.Abs(j - (i - 1)) <= EdgeSlack)
                        {
                            fromEdge = Math.Max(fromEdge, i - start);
                        }
                    }
                }

                Extend(i);
            }

            var informative = 0;
            var covered = 0;
            for (var i = a.Count * 3 / 4; i < a.Count; i++)
            {
                if (a.Informative(i))
                {
                    informative++;
                    covered += Cover[i] ? 1 : 0;
                }
            }

            return fromEdge >= Math.Min(a.Count, b.Count) - DuplicateSlack
                || (informative >= MinRun && covered >= DuplicateShare * informative);
        }

        /// <summary>
        /// Sets the rows of <paramref name="covered"/>, the chapter's first few, that lie on a run. Rows past
        /// them are compared only where a run from them is still too short to count.
        /// </summary>
        public void CoverStart(bool[] covered)
        {
            var b = B;
            Array.Clear(_row);
            for (var i = 0; i < a.Count && b.Count > 0; i++)
            {
                if (i < covered.Length)
                {
                    a.Matches(i, b, _next);
                }
                else
                {
                    var any = 0UL;
                    for (var w = 0; w < Words; w++)
                    {
                        _next[w] = 0;
                        any |= _row[w];
                    }

                    if (any == 0)
                    {
                        return;
                    }

                    for (var w = 0; w < Words; w++)
                    {
                        for (var alive = _row[w]; alive != 0; alive &= alive - 1)
                        {
                            var j = (w << 6) + BitOperations.TrailingZeroCount(alive) + 1;
                            if (j < b.Count && a.Informative(i) == b.Informative(j) && a.Close(i, b, j))
                            {
                                _next[j >> 6] |= 1UL << (j & 63);
                            }
                        }
                    }
                }

                Extend(i);
                for (var w = 0; w < Words; w++)
                {
                    for (var on = _row[w]; on != 0; on &= on - 1)
                    {
                        var j = (w << 6) + BitOperations.TrailingZeroCount(on);
                        if (_score[j] < MinRun)
                        {
                            continue;
                        }

                        var from = Math.Min((int)_start[j], covered.Length);
                        covered.AsSpan(from, Math.Min(i + 1, covered.Length) - from).Fill(true);
                        if (i >= covered.Length)
                        {
                            // It counts already; nothing past here changes what it covers.
                            _row[w] &= ~(1UL << (j & 63));
                        }
                    }
                }
            }
        }

        /// <summary>Carries each run along its diagonal into row <paramref name="i"/>, whose matches are in <see cref="_next"/>, or starts one.</summary>
        private void Extend(int i)
        {
            var counts = i < a.Count && a.Informative(i) ? (short)1 : (short)0;
            for (var w = 0; w < Words; w++)
            {
                for (var on = _next[w]; on != 0; on &= on - 1)
                {
                    var j = (w << 6) + BitOperations.TrailingZeroCount(on);
                    var goes = j > 0 && (_row[(j - 1) >> 6] & (1UL << ((j - 1) & 63))) != 0;
                    _startNext[j] = goes ? _start[j - 1] : (short)i;
                    _scoreNext[j] = (short)((goes ? _score[j - 1] : 0) + counts);
                }
            }

            (_row, _next) = (_next, _row);
            (_start, _startNext) = (_startNext, _start);
            (_score, _scoreNext) = (_scoreNext, _score);
        }
    }

    /// <summary>Blocks of columns a strip row is summed over for <see cref="Close"/>'s second bound: one vector each.</summary>
    internal const int Blocks = Width / 8;

    /// <summary>Strip values are kept in sixteenths of a grey level, which every placement gives exactly.</summary>
    internal const int Unit = 16;

    private const int Limit = (int)MatchTolerance * Width * Unit;

    /// <summary>
    /// Whether two strip rows match: their summed absolute difference is under the tolerance. An exact lower
    /// bound on that sum rejects most pairs first: the summed differences of their <see cref="Blocks"/> block sums.
    /// </summary>
    internal static bool Close(ReadOnlySpan<ushort> a, ReadOnlySpan<ushort> blocksA, ReadOnlySpan<ushort> b, ReadOnlySpan<ushort> blocksB)
    {
        if (Sum(Apart(Vector128.Create(blocksA), Vector128.Create(blocksB))) >= Limit)
        {
            return false;
        }

        // Eight differences of at most 4,080 stay under a lane's 65,535.
        var total = Vector128<ushort>.Zero;
        for (var x = 0; x < Width; x += Vector128<ushort>.Count)
        {
            total += Apart(Vector128.Create(a.Slice(x, 8)), Vector128.Create(b.Slice(x, 8)));
        }

        return Sum(total) < Limit;
    }

    private static Vector128<ushort> Apart(Vector128<ushort> a, Vector128<ushort> b) => Vector128.Max(a, b) - Vector128.Min(a, b);

    private static int Sum(Vector128<ushort> v)
    {
        var (low, high) = Vector128.Widen(v);
        return (int)Vector128.Sum(low + high);
    }

    /// <summary>A strip row's sum, with its <see cref="Blocks"/> block sums written to <paramref name="blocks"/>.</summary>
    internal static int RowSums(ReadOnlySpan<ushort> row, Span<ushort> blocks)
    {
        var total = 0;
        for (var k = 0; k < Blocks; k++)
        {
            var block = Sum(Vector128.Create(row.Slice(k * 8, 8)));
            blocks[k] = (ushort)block;
            total += block;
        }

        return total;
    }

    /// <summary>An edge's rows averaged in pairs, with which of them say something. Filled again for each placement.</summary>
    private sealed class Strip
    {
        public const int MaxCount = EdgeRows / 2;

        private readonly ushort[] _rows = new ushort[MaxCount * Width];
        private readonly ushort[] _blocks = new ushort[MaxCount * Blocks];
        private readonly int[] _sums = new int[MaxCount];
        private readonly ulong[] _informative = new ulong[(MaxCount + 63) / 64];

        public int Count { get; private set; }

        public bool Informative(int i) => (_informative[i >> 6] & (1UL << (i & 63))) != 0;

        private ReadOnlySpan<ushort> Row(int i) => _rows.AsSpan(i * Width, Width);

        private ReadOnlySpan<ushort> BlocksOf(int i) => _blocks.AsSpan(i * Blocks, Blocks);

        public bool Close(int i, Strip other, int j) => CreditDetector.Close(Row(i), BlocksOf(i), other.Row(j), other.BlocksOf(j));

        /// <summary>
        /// Sets a bit in <paramref name="matches"/> for each of <paramref name="other"/>'s rows that row
        /// <paramref name="i"/> matches, both informative or both not. The difference of the rows' sums, a
        /// lower bound too, leaves most rows out four at a time.
        /// </summary>
        public void Matches(int i, Strip other, ulong[] matches)
        {
            var mine = Vector128.Create(_sums[i]);
            var limit = Vector128.Create(Limit);
            ReadOnlySpan<int> sums = other._sums;
            for (var w = 0; w < matches.Length; w++)
            {
                var near = 0UL;
                for (var at = 0; at < 64; at += 4)
                {
                    var apart = Vector128.Abs(mine - Vector128.Create(sums.Slice((w << 6) + at, 4)));
                    near |= (ulong)Vector128.LessThan(apart, limit).ExtractMostSignificantBits() << at;
                }

                var left = other.Count - (w << 6);
                near &= Informative(i) ? other._informative[w] : ~other._informative[w];
                near &= left >= 64 ? ulong.MaxValue : left <= 0 ? 0 : (1UL << left) - 1;
                var found = 0UL;
                for (; near != 0; near &= near - 1)
                {
                    var bit = BitOperations.TrailingZeroCount(near);
                    if (Close(i, other, (w << 6) + bit))
                    {
                        found |= 1UL << bit;
                    }
                }

                matches[w] = found;
            }
        }

        /// <summary>
        /// The edge's rows paired from <paramref name="down"/> half rows in, each moved
        /// <paramref name="across"/> of a column to the right (both interpolated).
        /// </summary>
        public void Fill(Edge edge, int down, float across)
        {
            var full = edge.Rows;
            var (skip, half) = (down / 2, down % 2 == 1);
            Count = Math.Max(0, full.Length / Width - skip - (half ? 1 : 0)) / 2;
            Array.Clear(_informative);

            // Quarters of a grey level after pairing, sixteenths after the move. One column more on either
            // side repeats the row's end.
            Span<ushort> paired = stackalloc ushort[Width + 2];
            var from = across < 0 ? 2 : 0;
            var moved = (int)(MathF.Abs(across) * 4);
            var (keep, take) = (Vector128.Create((ushort)(4 - moved)), Vector128.Create((ushort)moved));
            for (var i = 0; i < Count; i++)
            {
                var top = full.Slice((2 * i + skip) * Width, (half ? 3 : 2) * Width);
                for (var x = 0; x < Width; x += 8)
                {
                    var (one, two) = (Vector128.WidenLower(Vector128.CreateScalar(Eight(top, x)).AsByte()), Vector128.WidenLower(Vector128.CreateScalar(Eight(top, Width + x)).AsByte()));
                    var sum = half
                        ? one + two + two + Vector128.WidenLower(Vector128.CreateScalar(Eight(top, 2 * Width + x)).AsByte())
                        : (one + two) << 1;
                    sum.CopyTo(paired[(1 + x)..]);
                }

                paired[0] = paired[1];
                paired[Width + 1] = paired[Width];
                var row = _rows.AsSpan(i * Width, Width);
                var squares = Vector128<uint>.Zero;
                for (var x = 0; x < Width; x += 8)
                {
                    var value = Vector128.Create((ReadOnlySpan<ushort>)paired.Slice(1 + x, 8)) * keep + Vector128.Create((ReadOnlySpan<ushort>)paired.Slice(from + x, 8)) * take;
                    value.CopyTo(row[x..]);
                    var (low, high) = Vector128.Widen(value);
                    squares += low * low + high * high;
                }

                var total = RowSums(row, _blocks.AsSpan(i * Blocks, Blocks));
                _sums[i] = total;
                if (Informs(row, total, Vector128.Sum(squares)))
                {
                    _informative[i >> 6] |= 1UL << (i & 63);
                }
            }
        }

        private static ulong Eight(ReadOnlySpan<byte> rows, int at) => BinaryPrimitives.ReadUInt64LittleEndian(rows[at..]);
    }

    /// <summary>
    /// Whether a strip row's standard deviation is over <see cref="InfoSpread"/>. Stored answers rest on a
    /// test in floats, whose rounding can only matter right at the threshold, so there it is done that way.
    /// </summary>
    internal static bool Informs(ReadOnlySpan<ushort> row, int sum, uint squares)
    {
        const long one = Width * Width * Unit * Unit;
        const long threshold = (long)(InfoSpread * InfoSpread) * one;
        var variance = Width * (long)squares - (long)sum * sum;
        return Math.Abs(variance - threshold) > one ? variance > threshold : InformsInFloats(row);
    }

    internal static bool InformsInFloats(ReadOnlySpan<ushort> row)
    {
        var sum = 0f;
        var squares = 0f;
        foreach (var v in row)
        {
            var value = v / (float)Unit;
            sum += value;
            squares += value * value;
        }

        var mean = sum / Width;
        return MathF.Sqrt(MathF.Max(0, squares / Width - mean * mean)) > InfoSpread;
    }
}

/// <summary>
/// An edge's first informative rows (<see cref="CreditDetector.SignatureRows"/> of
/// <see cref="CreditDetector.Width"/> grey bytes) and where they start, for <see cref="CreditDetector.Alike"/>.
/// </summary>
public sealed record BankSignature(int First, byte[] Rows);
