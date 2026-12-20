using System.Numerics;
using NetVips;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

public sealed record CreditPages(int HeadPages, double HeadOffset, int TailPages, double TailOffset = 0) {
    public static readonly CreditPages None = new(0, 0, 0, 0);
}

public sealed record CreditCandidate(int Page, double Share, bool Colour);

public sealed record CreditCandidates(int PageCount, IReadOnlyList<CreditCandidate> Head, IReadOnlyList<CreditCandidate> Tail) {
    public static readonly CreditCandidates None = new(0, [], []);
}

public sealed record CreditPage(GreyPage Grey, byte[] Colour, byte[] White) {
    public int Height => Grey.Height;
}

public static class CreditDetector {
    public const int Width = RecapDetector.Width;
    private const byte RowCountCeiling = Width;
    public const int Version = 2;
    public const int StripVersion = 1;
    public const int EdgePages = 4;
    public const int EdgeRows = 384;
    public const int References = 3;
    public const int MinReferencePages = 4;
    public const int MinPages = 6;
    private const float MatchTolerance = 12f;
    private const float InfoSpread = 8f;
    private const int MinRun = 6;
    private const int Support = 2;
    private const int MaxGap = 4;
    private const int MaxRows = 160;
    private const int EdgeSlack = 2;
    private const int DuplicateSlack = 4;
    private const double DuplicateShare = 0.9;
    private const int EndSlack = 2;
    private const double WholeShare = 0.9;
    private const int MaxPagesPerEdge = 3;
    private const double MinOffset = 0.03;
    private const int ColourSpread = 40;
    private const int WhiteFloor = 235;
    private const double ColourShare = 0.02;
    private const int MinChapterRows = 64;
    private const double MaxWhiteShare = 0.5;
    public sealed record Edges(Edge Head, Edge Tail) {
        public int Bytes => Head.Bytes + Tail.Bytes;
        public void Write(BinaryWriter writer) {
            Head.Write(writer);
            Tail.Write(writer);
        }
        public static Edges Read(BinaryReader reader) => new(Edge.Read(reader), Edge.Read(reader));
    }

    public sealed class Edge {
        private readonly byte[] _rows;
        private readonly byte[] _colour;
        private readonly byte[] _white;
        private readonly int[] _kept;
        private readonly int[] _full;
        private Edge(byte[] rows, byte[] colour, byte[] white, int[] kept, int[] full) {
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
        public void Write(BinaryWriter writer) {
            writer.Write(_kept.Length);
            for (var p = 0; p < _kept.Length; p++) {
                writer.Write(_kept[p]);
                writer.Write(_full[p]);
            }
            writer.Write(_colour.Length);
            writer.Write(_rows);
            writer.Write(_colour);
            writer.Write(_white);
        }
        public static Edge Read(BinaryReader reader) {
            var pages = reader.ReadInt32();
            if (pages is < 0 or > EdgePages) throw new InvalidDataException("Not a credit edge strip.");
            var kept = new int[pages];
            var full = new int[pages];
            for (var p = 0; p < pages; p++) {
                kept[p] = reader.ReadInt32();
                full[p] = reader.ReadInt32();
            }
            var count = reader.ReadInt32();
            if (count < 0 || count > EdgeRows || kept.Sum() != count) throw new InvalidDataException("Not a credit edge strip.");
            var rows = reader.ReadBytes(count * Width);
            var colour = reader.ReadBytes(count);
            var white = reader.ReadBytes(count);
            if (rows.Length != count * Width || colour.Length != count || white.Length != count) throw new EndOfStreamException();
            return new Edge(rows, colour, white, kept, full);
        }
        internal (double Colour, double White) Shares(int from, int count) {
            if (count <= 0) return (0, 0);
            var (colour, white) = (0, 0);
            for (var r = from; r < from + count; r++) {
                colour += _colour[r];
                white += _white[r];
            }
            return ((double)colour / (count * Width), (double)white / (count * Width));
        }
        public static Edge Of(IReadOnlyList<CreditPage?> pages, bool tail) {
            var kept = new List<int>();
            var full = new List<int>();
            var rows = new List<byte>();
            var colour = new List<byte>();
            var white = new List<byte>();
            for (var p = 0; p < Math.Min(EdgePages, pages.Count) && colour.Count < EdgeRows; p++) {
                if (pages[p] is not { } page || page.Height <= 0) break;
                var keep = Math.Min(page.Height, EdgeRows - colour.Count);
                for (var r = 0; r < keep; r++) {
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

    public static CreditPage Shrink(byte[] image) {
        using var thumb = ImageCodec.Thumbnail(image, Width, 10_000_000, Enums.Size.Both);
        return ShrinkThumb(thumb);
    }

    public static CreditPage Shrink(Stream image) {
        using var thumb = ImageCodec.ThumbnailLoaded(image, Width, 10_000_000, Enums.Size.Both);
        try {
            var result = ShrinkThumb(thumb.Image);
            thumb.ThrowIfReadFailed();
            return result;
        } catch {
            thumb.ThrowIfReadFailed();
            throw;
        }
    }

    private static CreditPage ShrinkThumb(VipsImage thumb) {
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
            for (var y = 0; y < height; y++) {
                var at = y * Width * bands;
                byte rowColour = 0;
                byte rowWhite = 0;
                for (var x = 0; x < Width; x++, at += bands) {
                    int r = pixels[at], g = pixels[at + 1], b = pixels[at + 2];
                    if (r == g && g == b) {
                        if (r > WhiteFloor) rowWhite++;
                    } else {
                        hasChroma = true;
                        var max = Math.Max(r, Math.Max(g, b));
                        var min = Math.Min(r, Math.Min(g, b));
                        if (max - min > ColourSpread) rowColour++;
                        if (min > WhiteFloor) rowWhite++;
                    }
                }
                colour[y] = rowColour;
                white[y] = rowWhite;
            } else {
            hasChroma = true;
            for (var y = 0; y < height; y++) {
                var at = y * Width * bands;
                byte rowColour = 0;
                byte rowWhite = 0;
                for (var x = 0; x < Width; x++, at += bands) {
                    int max = pixels[at], min = pixels[at];
                    for (var c = 1; c < bands; c++) {
                        max = Math.Max(max, pixels[at + c]);
                        min = Math.Min(min, pixels[at + c]);
                    }
                    if (max - min > ColourSpread) rowColour++;
                    if (min > WhiteFloor) rowWhite++;
                }
                colour[y] = rowColour;
                white[y] = rowWhite;
            }
        }
        byte[] grey;
        if (hasChroma) {
            // Keep colour-to-grey conversion bit-identical to libvips Colourspace(Bw) so stored StripVersion 1
            // strips, bank entries and notice fingerprints match across installs and versions.
            using var fromMem = VipsImage.NewFromMemory(pixels, Width, height, bands, Enums.BandFormat.Uchar);
            using var tagged = fromMem.Copy(interpretation: Enums.Interpretation.Srgb);
            using var bw = tagged.Colourspace(Enums.Interpretation.Bw);
            using var band = bw.Bands > 1 ? bw.ExtractBand(0) : bw.Copy();
            using var greyImg = band.Format == Enums.BandFormat.Uchar ? band.Copy() : band.Cast(Enums.BandFormat.Uchar);
            grey = greyImg.WriteToMemory<byte>();
        } else {
            // Every pixel is neutral, so its grey level is any one channel.
            grey = new byte[height * Width];
            for (int i = 0, at = 0; i < grey.Length; i++, at += bands) grey[i] = pixels[at];
        }
        return new CreditPage(new GreyPage(grey, height), colour, white);
    }

    public static CreditPages Find(int pageCount, Edges chapter, IReadOnlyList<Edges> references) {
        var candidates = Candidates(pageCount, chapter, references);
        return Settle(candidates, Leading(candidates.Head), Leading(candidates.Tail));
    }

    private static int Leading(IReadOnlyList<CreditCandidate> edge) {
        var count = 0;
        while (count < edge.Count && edge[count].Colour) count++;
        return count;
    }

    public static CreditCandidates Candidates(int pageCount, Edges chapter, IReadOnlyList<Edges> references) {
        if (pageCount < MinPages || references.Count < Support) return CreditCandidates.None;
        var head = Covered(chapter.Head, references.Select(r => r.Head));
        var tail = Covered(chapter.Tail, references.Select(r => r.Tail));
        var grey = IsGrey((chapter.Head, head), (chapter.Tail, tail));
        var limit = Math.Min(MaxPagesPerEdge, pageCount / 3);
        return new CreditCandidates(pageCount, EdgeCandidates(chapter.Head, head, grey, limit), EdgeCandidates(chapter.Tail, tail, grey, limit));
    }

    public static IReadOnlyList<CreditCandidate> BankCandidates(int pageCount, Edges chapter, Edge entry, bool tail) {
        var pair = tail ? new Edges(Edge.Of([], tail: false), entry) : new Edges(entry, Edge.Of([], tail: true));
        var found = Candidates(pageCount, chapter, [pair, pair]);
        // Tail partials come from repetition only: the bank route was not measured for them.
        return tail ? [.. found.Tail.Where(c => c.Share >= 1)] : found.Head;
    }

    public const int SignatureRows = 12;
    private const double SignatureSpread = 12;
    public static BankSignature? SignatureOf(Edge edge) {
        var rows = edge.Rows;
        for (var r = 0; r + SignatureRows <= edge.RowCount; r++)
            if (Spread(rows.Slice(r * Width, Width)) > SignatureSpread)
                return new BankSignature(r, rows.Slice(r * Width, SignatureRows * Width).ToArray());
        return null;
    }

    public static bool Alike(BankSignature a, BankSignature b) {
        if (Math.Abs(a.First - b.First) > 6) return false;
        for (var shift = -2; shift <= 2; shift++) {
            var bad = 0;
            for (var i = 0; i < SignatureRows && bad <= 3; i++) {
                var j = i + shift;
                if (j < 0 || j >= SignatureRows) continue;
                var d = 0;
                for (var x = 0; x < Width; x++) d += Math.Abs(a.Rows[i * Width + x] - b.Rows[j * Width + x]);
                if (d > 24 * Width) bad++;
            }
            if (bad <= 3) return true;
        }
        return false;
    }

    private static double Spread(ReadOnlySpan<byte> row) {
        double sum = 0, squares = 0;
        foreach (var v in row) {
            sum += v;
            squares += v * (double)v;
        }
        var mean = sum / row.Length;
        return Math.Sqrt(Math.Max(0, squares / row.Length - mean * mean));
    }

    public static CreditPages Settle(CreditCandidates candidates, int headAccepted, int tailAccepted) {
        var (headPages, headShare) = Accepted(candidates.Head, headAccepted);
        var (tailPages, tailShare) = Accepted(candidates.Tail, tailAccepted);
        if (headPages > MaxPagesPerEdge) {
            headPages = MaxPagesPerEdge;
            headShare = 0;
        }
        var allowed = candidates.PageCount / 3;
        if (headPages > allowed) {
            headPages = allowed;
            headShare = 0;
        }
        var cappedTail = Math.Max(0, Math.Min(Math.Min(tailPages, MaxPagesPerEdge), allowed - headPages));
        if (cappedTail != tailPages) {
            tailPages = cappedTail;
            tailShare = 0;
        }
        if (headShare < MinOffset) headShare = 0;
        if (tailShare < MinOffset) tailShare = 0;
        return new CreditPages(headPages, Math.Round(headShare, 4), tailPages, Math.Round(tailShare, 4));
    }

    private static (int Pages, double Share) Accepted(IReadOnlyList<CreditCandidate> edge, int accepted) {
        var pages = 0;
        var share = 0.0;
        for (var c = 0; c < Math.Min(accepted, edge.Count); c++)
            if (edge[c].Share >= 1) pages++;
            else share = edge[c].Share;
        return (pages, share);
    }

    private static int Covered(Edge edge, IEnumerable<Edge> references) =>
        Region(Strip.Of(edge, 0, 0), references.Select(Placements)) * 2;
    private static List<Strip> Placements(Edge reference) =>
        [.. Enumerable.Range(0, Down).SelectMany(down => Across.Select(across => Strip.Of(reference, down, across)))];
    private const int Down = 4;
    private static readonly float[] Across = [0, -0.25f, 0.25f, -0.5f, 0.5f];
    private static bool IsGrey(params (Edge Edge, int Covered)[] edges) {
        double? lowest = null;
        foreach (var (edge, covered) in edges) {
            var left = edge.RowCount - covered;
            if (left < MinChapterRows) continue;
            var share = edge.Shares(covered, left).Colour;
            lowest = lowest is { } low ? Math.Min(low, share) : share;
        }
        return lowest < ColourShare;
    }

    private static bool Scanlator(Edge edge, int from, int count, bool grey) {
        var (colour, white) = edge.Shares(from, count);
        return colour > ColourShare && (grey || white < MaxWhiteShare);
    }

    private static List<CreditCandidate> EdgeCandidates(Edge edge, int covered, bool grey, int limit) {
        var found = new List<CreditCandidate>();
        if (covered == 0) return found;
        var start = 0;
        for (var p = 0; p < edge.Pages; p++) {
            var count = Math.Clamp(covered - start, 0, edge.Kept(p));
            if (count == 0) return found;
            var whole = edge.Kept(p) == edge.Full(p) && count >= WholeShare * edge.Full(p);
            if (!whole) {
                var share = (double)count / edge.Full(p);
                if (share >= MinOffset) found.Add(new CreditCandidate(p, share, Scanlator(edge, start, count, grey)));
                return found;
            }
            if (found.Count == limit) {
                // A further whole page would be capped away, and so would the banner behind it.
                return found;
            }
            found.Add(new CreditCandidate(p, 1, Scanlator(edge, start, edge.Kept(p), grey)));
            start += edge.Kept(p);
        }
        return found;
    }

    private static int Region(Strip a, IEnumerable<List<Strip>> references) {
        var support = new int[a.Count];
        var repeats = new List<bool[]>();
        foreach (var placements in references) {
            var covered = new bool[a.Count];
            var duplicate = false;
            foreach (var b in placements) {
                var (cover, same) = Runs(a, b);
                if (same) {
                    duplicate = true;
                    break;
                }
                for (var i = 0; i < a.Count; i++) covered[i] |= cover[i];
            }
            if (duplicate) continue;
            repeats.Add(covered);
            for (var i = 0; i < a.Count; i++)
                if (covered[i]) support[i]++;
        }
        var end = Reach(a, 0, i => support[i] >= Support);
        if (end > 0) end = repeats.Max(covered => Reach(a, end, i => covered[i]));
        return end == 0 || end >= a.Count - EndSlack ? 0 : end;
    }

    private static int Reach(Strip a, int from, Func<int, bool> repeated) {
        var end = from;
        var gap = 0;
        for (var i = from; i < Math.Min(a.Count, MaxRows); i++) {
            if (!a.Informative(i)) continue;
            if (repeated(i)) {
                end = i + 1;
                gap = 0;
            } else if (++gap > MaxGap) break;
        }
        return end;
    }

    private static (bool[] Cover, bool Duplicate) Runs(Strip a, Strip b) {
        var cover = new bool[a.Count];
        if (a.Count == 0 || b.Count == 0) return (cover, false);
        var fromEdge = 0;
        for (var offset = -(a.Count - 1); offset < b.Count; offset++) {
            var start = -1;
            var score = 0;
            for (int i = Math.Max(0, -offset), j = i + offset; i <= a.Count && j <= b.Count; i++, j++) {
                var matched = false;
                var counts = false;
                if (i < a.Count && j < b.Count && a.Informative(i) == b.Informative(j) && a.Close(i, b, j)) {
                    matched = true;
                    counts = a.Informative(i);
                }
                if (matched) {
                    if (start < 0) {
                        start = i;
                        score = 0;
                    }
                    if (counts) score++;
                    continue;
                }
                if (start >= 0 && score >= MinRun) {
                    Array.Fill(cover, true, start, i - start);
                    if (start <= EdgeSlack && Math.Abs(offset) <= EdgeSlack) fromEdge = Math.Max(fromEdge, i - start);
                }
                start = -1;
            }
        }
        var informative = 0;
        var covered = 0;
        for (var i = a.Count * 3 / 4; i < a.Count; i++)
            if (a.Informative(i)) {
                informative++;
                covered += cover[i] ? 1 : 0;
            }
        var duplicate = fromEdge >= Math.Min(a.Count, b.Count) - DuplicateSlack
            || (informative >= MinRun && covered >= DuplicateShare * informative);
        return (cover, duplicate);
    }

    private const int BlockWidth = Width / Blocks;
    internal const int Blocks = 8;
    internal static bool Close(
        ReadOnlySpan<float> a, float sumA, ReadOnlySpan<float> blocksA,
        ReadOnlySpan<float> b, float sumB, ReadOnlySpan<float> blocksB) {
        const float limit = MatchTolerance * Width;
        if (MathF.Abs(sumA - sumB) >= limit) return false;
        var bound = 0f;
        for (var k = 0; k < Blocks; k++) bound += MathF.Abs(blocksA[k] - blocksB[k]);
        if (bound >= limit) return false;
        var width = Vector<float>.Count;
        var acc = Vector<float>.Zero;
        var x = 0;
        for (; x + width <= Width; x += width)
            acc += Vector.Abs(new Vector<float>(a.Slice(x, width)) - new Vector<float>(b.Slice(x, width)));
        var sum = Vector.Sum(acc);
        for (; x < Width; x++) sum += MathF.Abs(a[x] - b[x]);
        return sum < limit;
    }

    internal static float RowSums(ReadOnlySpan<float> row, Span<float> blocks) {
        var total = 0f;
        for (var k = 0; k < Blocks; k++) {
            var block = 0f;
            for (var x = 0; x < BlockWidth; x++) block += row[k * BlockWidth + x];
            blocks[k] = block;
            total += block;
        }
        return total;
    }

    private sealed class Strip {
        private readonly float[] _rows;
        private readonly bool[] _informative;
        private readonly float[] _sums;
        private readonly float[] _blocks;
        private Strip(float[] rows, bool[] informative) {
            _rows = rows;
            _informative = informative;
            _sums = new float[informative.Length];
            _blocks = new float[informative.Length * Blocks];
            for (var i = 0; i < informative.Length; i++) _sums[i] = RowSums(Row(i), _blocks.AsSpan(i * Blocks, Blocks));
        }
        public int Count => _informative.Length;
        public ReadOnlySpan<float> Row(int i) => _rows.AsSpan(i * Width, Width);
        public bool Informative(int i) => _informative[i];
        public bool Close(int i, Strip other, int j) => CreditDetector.Close(
            Row(i), _sums[i], _blocks.AsSpan(i * Blocks, Blocks),
            other.Row(j), other._sums[j], other._blocks.AsSpan(j * Blocks, Blocks));
        public static Strip Of(Edge edge, int down, float across) {
            var full = edge.Rows;
            var (skip, half) = (down / 2, down % 2 == 1);
            var count = Math.Max(0, full.Length / Width - skip - (half ? 1 : 0)) / 2;
            var rows = new float[count * Width];
            var informative = new bool[count];
            var paired = new float[Width];
            var (step, keep) = (across < 0 ? 1 : -1, 1 - MathF.Abs(across));
            for (var i = 0; i < count; i++) {
                var top = (2 * i + skip) * Width;
                for (var x = 0; x < Width; x++)
                    paired[x] = half
                        ? (full[top + x] / 2f + full[top + Width + x] + full[top + 2 * Width + x] / 2f) / 2f
                        : (full[top + x] + full[top + Width + x]) / 2f;
                var sum = 0f;
                var squares = 0f;
                for (var x = 0; x < Width; x++) {
                    var value = paired[x] * keep + paired[Math.Clamp(x + step, 0, Width - 1)] * (1 - keep);
                    rows[i * Width + x] = value;
                    sum += value;
                    squares += value * value;
                }
                var mean = sum / Width;
                informative[i] = MathF.Sqrt(MathF.Max(0, squares / Width - mean * mean)) > InfoSpread;
            }
            return new Strip(rows, informative);
        }
    }
}

public sealed record BankSignature(int First, byte[] Rows);
