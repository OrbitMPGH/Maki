using System.Runtime.ExceptionServices;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

/// <summary>How a piece of a split page is written.</summary>
public enum SplitEncoding
{
    Jpeg,
    Png,
    Webp,
    LosslessWebp,
    Avif,
    Jxl
}

/// <summary>
/// Cuts a very tall webtoon strip into pages no taller than a set height, which e-readers and KOReader
/// handle far better than one 15000 px page. Each cut goes in the quietest gutter near the height (a
/// run of rows of one flat colour, the space between panels), so a cut does not go through art or a
/// speech bubble; with no gutter in reach it is a hard cut at the height. A short remainder stays on
/// the piece before it rather than becoming a sliver of its own.
/// </summary>
public static class TallPageSplitter
{
    public const int DefaultHeight = 5000;
    public const int MinHeight = 1000;

    /// <summary>A piece can be a fifth over the height when it takes the remainder, and has to stay under <see cref="PageConversion.MaxEdge"/>.</summary>
    public const int MaxHeight = 13000;

    /// <summary>Only strips are split: a page at least this many times as tall as it is wide. A large scan of an ordinary page never is.</summary>
    public const double MinAspect = 2.5;

    /// <summary>How far above the height a gutter is looked for, as a share of the height.</summary>
    public const double SearchWindow = 0.4;

    /// <summary>A remainder shorter than the height over this stays on the piece before it.</summary>
    public const int TailDivisor = 5;

    /// <summary>The most a row's luma may vary, as a standard deviation in levels, to count as gutter.</summary>
    public const double QuietDeviation = 4;

    /// <summary>The thinnest gutter worth cutting in. Thinner flat runs are often the space between two lines of text.</summary>
    public const int MinQuietRows = 4;

    /// <summary>Gutters at least this tall count as equally good, and the one nearest the height wins.</summary>
    private const int GoodGutterRows = 64;

    /// <summary>A JPEG piece of a JPEG page the plan keeps as JPEG.</summary>
    public const int JpegQuality = 90;

    public static bool IsTall(int width, int height, int maxHeight) =>
        height > maxHeight && height >= width * MinAspect;

    /// <summary>
    /// Where to cut a page of <paramref name="rowDeviation"/>.Length rows, as the first row of each piece
    /// after the first. Empty when the page stays whole.
    /// </summary>
    public static IReadOnlyList<int> PlanCuts(ReadOnlySpan<double> rowDeviation, int maxHeight)
    {
        var height = rowDeviation.Length;
        var cuts = new List<int>();
        var window = (int)(maxHeight * SearchWindow);
        var minTail = maxHeight / TailDivisor;
        var start = 0;
        while (height - start > maxHeight)
        {
            var target = start + maxHeight;
            var cut = QuietCut(rowDeviation, target - window, target) ?? target;
            if (height - cut < minTail)
            {
                break;
            }

            cuts.Add(cut);
            start = cut;
        }

        return cuts;
    }

    /// <summary>The middle of the best gutter that starts in [<paramref name="low"/>, <paramref name="high"/>], never below <paramref name="high"/>.</summary>
    private static int? QuietCut(ReadOnlySpan<double> rows, int low, int high)
    {
        low = Math.Max(1, low);
        var end = Math.Min(rows.Length, high + GoodGutterRows);
        int? best = null;
        var bestScore = 0;
        var y = low;
        while (y < end)
        {
            if (rows[y] > QuietDeviation)
            {
                y++;
                continue;
            }

            var runStart = y;
            while (y < end && rows[y] <= QuietDeviation) y++;
            if (runStart > high)
            {
                break;
            }

            var length = y - runStart;
            if (length < MinQuietRows)
            {
                continue;
            }

            var score = Math.Min(length, GoodGutterRows);
            if (score >= bestScore)
            {
                bestScore = score;
                best = Math.Min(runStart + length / 2, high);
            }
        }

        return best;
    }

    /// <summary>The page's size and the rows it would be cut at, or null when it is not a strip over the height or does not decode.</summary>
    public static (int Width, int Height, IReadOnlyList<int> Cuts)? Preview(byte[] bytes, int maxHeight)
    {
        if (ImageCodec.TryShape(bytes) is not { } shape)
        {
            return null;
        }

        if (!IsTall(shape.Width, shape.Height, maxHeight))
        {
            return (shape.Width, shape.Height, []);
        }

        try
        {
            using var image = ImageCodec.LoadForSplit(bytes);
            if (image is null)
            {
                return (shape.Width, shape.Height, []);
            }

            return (image.Width, image.Height,
                IsTall(image.Width, image.Height, maxHeight) ? PlanCuts(ImageCodec.RowDeviation(image), maxHeight) : []);
        }
        catch (NetVips.VipsException)
        {
            return null;
        }
    }

    /// <summary>
    /// The pieces of a strip taller than the settings' split height, top to bottom, or null when the page
    /// stays whole. Where the plan would convert the page the pieces are in that format, unless together
    /// they come out larger than the page; otherwise, and then, each piece is in the page's own format:
    /// JPEG at <see cref="JpegQuality"/>, PNG, lossless WebP for a lossless WebP, lossy WebP, AVIF and
    /// JPEG XL at the plan's stop (High when the plan is Lossless). Throws <see cref="NetVips.VipsException"/>
    /// when the page does not decode cleanly.
    /// </summary>
    public static IReadOnlyList<PageConversion.Page>? Split(byte[] bytes, string extension, PageConversionSettings settings) =>
        Split(bytes.AsSpan(), openStream: null, extension, settings, ImageWorkGate.DefaultJxlThreads(), maxPieceParallelism: 1);

    internal static IReadOnlyList<PageConversion.Page>? Split(ReadOnlySpan<byte> bytes, Func<Stream>? openStream, string extension,
        PageConversionSettings settings, int jxlThreads, int maxPieceParallelism)
    {
        if (settings.SplitHeight is not { } maxHeight)
        {
            return null;
        }

        var format = PageConversion.FormatOf(bytes, extension);
        if (format is not ("jpg" or "png" or "webp" or "avif" or "jxl") ||
            (format == "png" && PageConversion.IsAnimatedPng(bytes)) ||
            ImageCodec.TryShape(bytes) is not { } shape || !IsTall(shape.Width, shape.Height, maxHeight))
        {
            return null;
        }

        using var image = ImageCodec.LoadForSplit(bytes, openStream);
        if (image is null || !IsTall(image.Width, image.Height, maxHeight))
        {
            return null;
        }

        var cuts = PlanCuts(ImageCodec.RowDeviation(image), maxHeight);
        if (cuts.Count == 0)
        {
            return null;
        }

        var colour = settings.ByColour && ImageCodec.IsColour(image);
        var target = settings.Target(colour);
        List<PageConversion.Page> Encode(SplitEncoding encoding, int quality, float distance, string pieceExtension) =>
            EncodePieces(image, cuts, new PieceEncoding(encoding, quality, distance, pieceExtension, format, colour),
                jxlThreads, maxPieceParallelism);

        if (!settings.SplitOnly && PageConversion.EncodingFor(bytes, extension, settings, colour) is { } converted)
        {
            var (quality, distance) = PageConversion.LevelOf(converted, target.Stop);
            var pieces = Encode(converted switch
            {
                PageEncoding.Avif => SplitEncoding.Avif,
                PageEncoding.LosslessWebp => SplitEncoding.LosslessWebp,
                PageEncoding.Jxl => SplitEncoding.Jxl,
                _ => SplitEncoding.Webp
            }, quality, distance, PageConversion.ExtensionOf(converted));
            if (pieces.Sum(p => (long)p.Bytes.Length) <= bytes.Length)
            {
                return pieces;
            }
        }

        var (own, ownQuality, ownDistance) = OwnEncoding(format, bytes, target);
        return Encode(own, ownQuality, ownDistance, extension);
    }

    /// <summary>How every piece of one split is written, and what each resulting page records.</summary>
    private readonly record struct PieceEncoding(
        SplitEncoding Encoding, int Quality, float Distance, string Extension, string SourceFormat, bool Colour);

    /// <summary>
    /// <paramref name="image"/> cut at <paramref name="cuts"/>, each piece encoded as <paramref name="how"/> says,
    /// top to bottom. Pieces encode side by side when <paramref name="maxPieceParallelism"/> and the encoding allow,
    /// sharing <paramref name="jxlThreads"/> between them.
    /// </summary>
    private static List<PageConversion.Page> EncodePieces(VipsImage image, IReadOnlyList<int> cuts, PieceEncoding how,
        int jxlThreads, int maxPieceParallelism)
    {
        var pieceCount = cuts.Count + 1;
        var parallelism = maxPieceParallelism > 1
            ? Math.Min(ImageWorkGate.SplitPieceParallelism(how.Encoding, maxPieceParallelism), pieceCount)
            : 1;
        var results = new PageConversion.Page[pieceCount];

        PageConversion.Page Piece(VipsImage piece, int threads) => new(
            ImageCodec.EncodePiece(piece, how.Encoding, how.Quality, how.Distance, threads),
            how.Extension, how.SourceFormat, null, how.Colour);

        if (parallelism <= 1)
        {
            var top = 0;
            for (var i = 0; i < pieceCount; i++)
            {
                var bottom = i < cuts.Count ? cuts[i] : image.Height;
                using var piece = image.Crop(0, top, image.Width, bottom - top);
                results[i] = Piece(piece, jxlThreads);
                top = bottom;
            }

            return [.. results];
        }

        // Pre-create cropped views sequentially on the memory-backed image, then encode pieces concurrently.
        var crops = new VipsImage[pieceCount];
        try
        {
            var top = 0;
            for (var i = 0; i < pieceCount; i++)
            {
                var bottom = i < cuts.Count ? cuts[i] : image.Height;
                crops[i] = image.Crop(0, top, image.Width, bottom - top);
                top = bottom;
            }

            var pieceJxlThreads = Math.Max(1, jxlThreads / parallelism);
            try
            {
                Parallel.For(0, pieceCount, new ParallelOptions { MaxDegreeOfParallelism = parallelism },
                    i => results[i] = Piece(crops[i], pieceJxlThreads));
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
            {
                ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
            }
        }
        finally
        {
            foreach (var crop in crops)
            {
                crop?.Dispose();
            }
        }

        return [.. results];
    }

    /// <summary>
    /// How a piece is written in the page's own format, at the stop of the target the page takes. A JPEG XL
    /// page's pieces stay JPEG XL even without libjxl: the page did not decode then, so it is never split.
    /// </summary>
    internal static (SplitEncoding Encoding, int Quality, float Distance) OwnEncoding(string format, ReadOnlySpan<byte> bytes, PageTarget target)
    {
        var stop = target.Stop == PageConversionStop.Lossless ? PageConversionStop.High : target.Stop;
        return format switch
        {
            "jpg" => (SplitEncoding.Jpeg, JpegQuality, 0),
            "png" => (SplitEncoding.Png, 100, 0),
            "webp" when IsLosslessWebp(bytes) => (SplitEncoding.LosslessWebp, 100, 0),
            "webp" => (SplitEncoding.Webp, PageConversionSettings.Quality(PageConversionFormat.Webp, stop), 0),
            "jxl" => (SplitEncoding.Jxl, 0, PageConversionSettings.Distance(stop)),
            _ => (SplitEncoding.Avif, PageConversionSettings.Quality(PageConversionFormat.Avif, stop), 0)
        };
    }

    /// <summary>What a split of this page weighs on the conversion gate: the encoding its pieces most likely take.</summary>
    internal static PageEncoding WeightEncoding(ReadOnlySpan<byte> bytes, string extension, PageConversionSettings settings, bool colour) =>
        (settings.SplitOnly ? null : PageConversion.EncodingFor(bytes, extension, settings, colour)) ??
        OwnWeightEncoding(bytes, extension, settings, colour);

    /// <summary>The fallback encoding used when split pieces are written in the page's own format.</summary>
    internal static PageEncoding OwnWeightEncoding(ReadOnlySpan<byte> bytes, string extension, PageConversionSettings settings, bool colour) =>
        OwnEncoding(PageConversion.FormatOf(bytes, extension), bytes, settings.Target(colour)).Encoding switch
        {
            SplitEncoding.Avif => PageEncoding.Avif,
            SplitEncoding.Jxl => PageEncoding.Jxl,
            SplitEncoding.Png or SplitEncoding.LosslessWebp => PageEncoding.LosslessWebp,
            _ => PageEncoding.Webp
        };

    /// <summary>A simple-format WebP whose first chunk is VP8L, the lossless bitstream.</summary>
    private static bool IsLosslessWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 16 && bytes[12..16].SequenceEqual("VP8L"u8);
}
