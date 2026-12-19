using System.Runtime.ExceptionServices;
using VipsImage = NetVips.Image;

namespace Maki.Core.Images;

public enum SplitEncoding { Jpeg, Png, Webp, LosslessWebp, Avif, Jxl }

// Cuts tall webtoon strips along quiet gutters into bounded-height pages; short remainders stay on the prior piece.
public static class TallPageSplitter
{
    public const int DefaultHeight = 5000;
    public const int MinHeight = 1000;
    public const int MaxHeight = 13000; // Must stay below PageConversion.MaxEdge even with a 1/5 tail remainder.
    public const double MinAspect = 2.5;
    public const double SearchWindow = 0.4;
    public const int TailDivisor = 5;
    public const double QuietDeviation = 4;
    public const int MinQuietRows = 4;
    private const int GoodGutterRows = 64;
    public const int JpegQuality = 90;

    public static bool IsTall(int width, int height, int maxHeight) =>
        height > maxHeight && height >= width * MinAspect;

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
            if (height - cut < minTail) break;
            cuts.Add(cut);
            start = cut;
        }
        return cuts;
    }

    private static int? QuietCut(ReadOnlySpan<double> rows, int low, int high)
    {
        low = Math.Max(1, low);
        var end = Math.Min(rows.Length, high + GoodGutterRows);
        int? best = null;
        var bestScore = 0;
        var y = low;
        while (y < end)
        {
            if (rows[y] > QuietDeviation) { y++; continue; }
            var runStart = y;
            while (y < end && rows[y] <= QuietDeviation) y++;
            if (runStart > high) break;
            var length = y - runStart;
            if (length < MinQuietRows) continue;
            var score = Math.Min(length, GoodGutterRows);
            if (score >= bestScore) { bestScore = score; best = Math.Min(runStart + length / 2, high); }
        }
        return best;
    }

    public static (int Width, int Height, IReadOnlyList<int> Cuts)? Preview(byte[] bytes, int maxHeight)
    {
        if (ImageCodec.TryShape(bytes) is not { } shape) return null;
        if (!IsTall(shape.Width, shape.Height, maxHeight)) return (shape.Width, shape.Height, []);
        try
        {
            using var image = ImageCodec.LoadForSplit(bytes);
            if (image is null) return (shape.Width, shape.Height, []);
            return (image.Width, image.Height,
                IsTall(image.Width, image.Height, maxHeight) ? PlanCuts(ImageCodec.RowDeviation(image), maxHeight) : []);
        }
        catch (NetVips.VipsException) { return null; }
    }

    public static IReadOnlyList<PageConversion.Page>? Split(byte[] bytes, string extension, PageConversionSettings settings) =>
        Split(bytes.AsSpan(), openStream: null, extension, settings, ImageWorkGate.DefaultJxlThreads(), maxPieceParallelism: 1);

    internal static IReadOnlyList<PageConversion.Page>? Split(ReadOnlySpan<byte> bytes, Func<Stream>? openStream, string extension,
        PageConversionSettings settings, int jxlThreads, int maxPieceParallelism)
    {
        if (settings.SplitHeight is not { } maxHeight) return null;
        var format = PageConversion.FormatOf(bytes, extension);
        if (format is not ("jpg" or "png" or "webp" or "avif" or "jxl") ||
            (format == "png" && PageConversion.IsAnimatedPng(bytes)) ||
            ImageCodec.TryShape(bytes) is not { } shape || !IsTall(shape.Width, shape.Height, maxHeight))
            return null;

        using var image = ImageCodec.LoadForSplit(bytes, openStream);
        if (image is null || !IsTall(image.Width, image.Height, maxHeight)) return null;

        var cuts = PlanCuts(ImageCodec.RowDeviation(image), maxHeight);
        if (cuts.Count == 0) return null;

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
            if (pieces.Sum(p => (long)p.Bytes.Length) <= bytes.Length) return pieces;
        }

        var (own, ownQuality, ownDistance) = OwnEncoding(format, bytes, target);
        return Encode(own, ownQuality, ownDistance, extension);
    }

    private readonly record struct PieceEncoding(
        SplitEncoding Encoding, int Quality, float Distance, string Extension, string SourceFormat, bool Colour);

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
            foreach (var crop in crops) crop?.Dispose();
        }
        return [.. results];
    }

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

    internal static PageEncoding WeightEncoding(ReadOnlySpan<byte> bytes, string extension, PageConversionSettings settings, bool colour) =>
        (settings.SplitOnly ? null : PageConversion.EncodingFor(bytes, extension, settings, colour)) ??
        OwnWeightEncoding(bytes, extension, settings, colour);

    internal static PageEncoding OwnWeightEncoding(ReadOnlySpan<byte> bytes, string extension, PageConversionSettings settings, bool colour) =>
        OwnEncoding(PageConversion.FormatOf(bytes, extension), bytes, settings.Target(colour)).Encoding switch
        {
            SplitEncoding.Avif => PageEncoding.Avif,
            SplitEncoding.Jxl => PageEncoding.Jxl,
            SplitEncoding.Png or SplitEncoding.LosslessWebp => PageEncoding.LosslessWebp,
            _ => PageEncoding.Webp
        };

    private static bool IsLosslessWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 16 && bytes[12..16].SequenceEqual("VP8L"u8);
}
