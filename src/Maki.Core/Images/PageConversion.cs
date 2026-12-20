using Maki.Core.Download;
using NetVips;

namespace Maki.Core.Images;

public enum PageConversionFormat { Webp, Avif, Jxl }
public enum PageEncoding { Webp, LosslessWebp, Avif, Jxl }
public enum PageSkip { TooSmall, AlreadyCompact, Animated, HighBitDepth, TooLarge, NotSmaller, Lossless, SplitOnly }
public enum PageConversionStop { Smallest, Compact, Balanced, High, Lossless }
public sealed record PageTarget(PageConversionFormat Format, PageConversionStop Stop) {
    public PageTarget Normalised() =>
        Stop == PageConversionStop.Lossless ? this with { Format = PageConversionFormat.Webp } : this;
    public string Name() => Stop == PageConversionStop.Lossless
        ? PageConversionSettings.StopName(Stop)
        : $"{PageConversionSettings.FormatName(Format)}:{PageConversionSettings.StopName(Stop)}";
    public static PageTarget? Parse(string? name) {
        var value = name?.Trim().ToLowerInvariant();
        if (value == PageConversionSettings.StopName(PageConversionStop.Lossless))
            return new PageTarget(PageConversionFormat.Webp, PageConversionStop.Lossless);
        var parts = value?.Split(':');
        return parts is { Length: 2 } && PageConversionSettings.ParseFormat(parts[0]) is { } format &&
               PageConversionSettings.ParseStop(parts[1]) is { } stop && stop != PageConversionStop.Lossless
            ? new PageTarget(format, stop)
            : null;
    }
}

public sealed record PageConversionSettings(
    PageConversionFormat Format, PageConversionStop Stop, bool PngLossless, int? SplitHeight = null, bool SplitOnly = false,
    PageTarget? Colour = null) {
    public PageTarget Grey => new PageTarget(Format, Stop).Normalised();
    public PageTarget ColourTarget => (Colour ?? Grey).Normalised();
    public bool ByColour => ColourTarget != Grey;
    public PageTarget Target(bool colour) => colour ? ColourTarget : Grey;
    public bool UsesFormat(PageConversionFormat format) =>
        (Grey.Stop != PageConversionStop.Lossless && Grey.Format == format) ||
        (ColourTarget.Stop != PageConversionStop.Lossless && ColourTarget.Format == format);
    public static PageConversionStop DefaultStop => PageConversionStop.High;
    private static readonly PageConversionStop[] LossyStops =
        [PageConversionStop.Smallest, PageConversionStop.Compact, PageConversionStop.Balanced, PageConversionStop.High];
    public static int Quality(PageConversionFormat format, PageConversionStop stop) => (format, stop) switch {
        (PageConversionFormat.Webp, PageConversionStop.Smallest) => 50,
        (PageConversionFormat.Webp, PageConversionStop.Compact) => 70,
        (PageConversionFormat.Webp, PageConversionStop.Balanced) => 80,
        (PageConversionFormat.Webp, PageConversionStop.High) => 90,
        (PageConversionFormat.Avif, PageConversionStop.Smallest) => 50,
        (PageConversionFormat.Avif, PageConversionStop.Compact) => 60,
        (PageConversionFormat.Avif, PageConversionStop.Balanced) => 65,
        (PageConversionFormat.Avif, PageConversionStop.High) => 80,
        _ => throw new ArgumentOutOfRangeException(nameof(stop), stop, null)
    };
    public static float Distance(PageConversionStop stop) => stop switch {
        PageConversionStop.Smallest => 4.5f,
        PageConversionStop.Compact => 3.35f,
        PageConversionStop.Balanced => 2.3f,
        PageConversionStop.High => 1.35f,
        _ => throw new ArgumentOutOfRangeException(nameof(stop), stop, null)
    };
    public static PageConversionStop NearestStop(PageConversionFormat format, int quality) {
        var nearest = LossyStops[0];
        foreach (var stop in LossyStops)
            if (Math.Abs(Quality(format, stop) - quality) <= Math.Abs(Quality(format, nearest) - quality)) nearest = stop;
        return nearest;
    }

    public string Name() {
        var split = SplitHeight is { } height ? SplitName(height) : null;
        if (SplitOnly && split is not null) return split;
        var grey = Grey;
        var colour = ColourTarget;
        var lossy = grey.Stop != PageConversionStop.Lossless || (ByColour && colour.Stop != PageConversionStop.Lossless);
        var name = (ByColour ? $"{grey.Name()}/{colour.Name()}" : grey.Name()) + (lossy && PngLossless ? "+png" : "");
        return split is null ? name : $"{name}+{split}";
    }

    public static string SplitName(int height) => $"split{height.ToString(CultureInfo.InvariantCulture)}";
    public static PageConversionSettings? Parse(string? name) {
        var value = name?.Trim().ToLowerInvariant();
        if (value is null) return null;
        int? split = null;
        var plus = value.LastIndexOf('+');
        var last = plus < 0 ? value : value[(plus + 1)..];
        if (last.StartsWith("split", StringComparison.Ordinal)) {
            if (!int.TryParse(last.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height <= 0)
                return null;
            split = height;
            if (plus < 0)
                return new PageConversionSettings(PageConversionFormat.Webp, DefaultStop, false, split, SplitOnly: true);
            value = value[..plus];
        }
        var png = value.EndsWith("+png", StringComparison.Ordinal);
        var targets = (png ? value[..^4] : value).Split('/');
        if (targets.Length is not (1 or 2) || PageTarget.Parse(targets[0]) is not { } grey) return null;
        PageTarget? colour = null;
        if (targets.Length == 2 && (PageTarget.Parse(targets[1]) is not { } parsed || (colour = parsed) == grey)) return null;
        var lossy = grey.Stop != PageConversionStop.Lossless || colour is { Stop: not PageConversionStop.Lossless };
        if (png && !lossy) return null;
        return new PageConversionSettings(grey.Format, grey.Stop, png, split, Colour: colour);
    }

    public static string FormatName(PageConversionFormat format) => format switch {
        PageConversionFormat.Avif => "avif",
        PageConversionFormat.Jxl => "jxl",
        _ => "webp"
    };
    public static PageConversionFormat? ParseFormat(string? value) => value?.Trim().ToLowerInvariant() switch {
        "webp" => PageConversionFormat.Webp,
        "avif" => PageConversionFormat.Avif,
        "jxl" => PageConversionFormat.Jxl,
        _ => null
    };
    public static string StopName(PageConversionStop stop) => stop.ToString().ToLowerInvariant();
    public static PageConversionStop? ParseStop(string? value) => value?.Trim().ToLowerInvariant() switch {
        "smallest" => PageConversionStop.Smallest,
        "compact" => PageConversionStop.Compact,
        "balanced" => PageConversionStop.Balanced,
        "high" => PageConversionStop.High,
        "lossless" => PageConversionStop.Lossless,
        _ => null
    };
}

public static class PageConversion {
    public const int MinPageBytes = 16 * 1024;
    public const int MaxEdge = 16383;
    public const double MinPageSaving = 0.05;
    public const double MinFileSaving = 0.05;
    public readonly record struct Page(byte[] Bytes, string Extension, string SourceFormat, PageSkip? Skipped, bool Colour = false) {
        public bool Converted => Skipped is null;
    }

    public static Page Convert(byte[] bytes, string extension, PageConversionSettings settings) {
        var converted = ConvertSpan(bytes.AsSpan(), () => new MemoryStream(bytes, writable: false), extension, settings,
            ImageWorkGate.DefaultJxlThreads());
        return converted.Converted ? converted : converted with { Bytes = bytes };
    }

    internal static Page ConvertSpan(ReadOnlySpan<byte> span, Func<Stream> openStream, string extension, PageConversionSettings settings, int jxlThreads) {
        var colour = settings.ByColour && Convertible(span, extension) && ImageCodec.IsColour(span, openStream) == true;
        var target = settings.Target(colour);
        if (Decide(span, extension, target, settings.PngLossless, out var format, out var kept) is not { } encoding)
            return new Page([], extension, format, kept, colour);
        var (quality, distance) = LevelOf(encoding, target.Stop);
        var encoded = ImageCodec.EncodePage(span, openStream, encoding, quality, out var skipped, distance, jxlThreads);
        if (encoded is null) return new Page([], extension, format, skipped, colour);
        if (encoded.Length > span.Length * (1 - MinPageSaving))
            return new Page([], extension, format, PageSkip.NotSmaller, colour);
        return new Page(encoded, ExtensionOf(encoding), format, null, colour);
    }

    public static IReadOnlyList<Page> ConvertPage(byte[] bytes, string extension, PageConversionSettings settings) {
        if (TallPageSplitter.Split(bytes, extension, settings) is { } pieces) return pieces;
        return settings.SplitOnly
            ? [new Page(bytes, extension, FormatOf(bytes, extension), PageSkip.SplitOnly)]
            : [Convert(bytes, extension, settings)];
    }

    internal static IReadOnlyList<Page> ConvertPageSpan(ReadOnlySpan<byte> span, Func<Stream> openStream, string extension,
        PageConversionSettings settings, int jxlThreads, int maxSplitPieces) {
        if (TallPageSplitter.Split(span, openStream, extension, settings, jxlThreads, maxSplitPieces) is { } pieces)
            return pieces;
        return settings.SplitOnly
            ? [new Page([], extension, FormatOf(span, extension), PageSkip.SplitOnly)]
            : [ConvertSpan(span, openStream, extension, settings, jxlThreads)];
    }

    public static PageEncoding? EncodingFor(byte[] bytes, string extension, PageConversionSettings settings, bool colour) =>
        EncodingFor(bytes.AsSpan(), extension, settings, colour);
    internal static PageEncoding? EncodingFor(ReadOnlySpan<byte> bytes, string extension, PageConversionSettings settings, bool colour) =>
        Decide(bytes, extension, settings.Target(colour), settings.PngLossless, out _, out _);
    public static ConversionWeight WeightOf(byte[] bytes, string extension, PageConversionSettings settings) =>
        WeightOf(bytes.AsSpan(), extension, settings, openStream: null);
    internal static ConversionWeight WeightOf(ReadOnlySpan<byte> bytes, string extension, PageConversionSettings settings, Func<Stream>? openStream = null) {
        if (ImageCodec.TryOrientedShape(bytes, openStream) is not { } shape) return ImageWorkGate.LightConversion;
        var sourceFormat = FormatOf(bytes, extension);
        var heavySourceDecoder = sourceFormat is "webp" or "avif" or "jxl";
        ConversionWeight? Weigh(ReadOnlySpan<byte> data, bool colour) {
            if (settings.SplitHeight is { } height && TallPageSplitter.IsTall(shape.Width, shape.Height, height)) {
                var maxPieceHeight = Math.Min(shape.Height, height + height / TallPageSplitter.TailDivisor);
                var convertedWeight = ImageWorkGate.WeighSplitConversion(shape.Width, shape.Height, maxPieceHeight, shape.Bands,
                    TallPageSplitter.WeightEncoding(data, extension, settings, colour), heavySourceDecoder);
                var ownEncoding = TallPageSplitter.OwnWeightEncoding(data, extension, settings, colour);
                var ownWeight = ImageWorkGate.WeighSplitConversion(shape.Width, shape.Height, maxPieceHeight, shape.Bands, ownEncoding, heavySourceDecoder);
                return new ConversionWeight(
                    Math.Max(convertedWeight.Megabytes, ownWeight.Megabytes), convertedWeight.Avif || ownWeight.Avif,
                    convertedWeight.MultiThreaded || ownWeight.MultiThreaded, convertedWeight.HeavySplit || ownWeight.HeavySplit,
                    Math.Max(convertedWeight.SplitPieces, ownWeight.SplitPieces));
            }
            return !settings.SplitOnly && EncodingFor(data, extension, settings, colour) is { } encoding
                ? ImageWorkGate.WeighConversion(shape.Width, shape.Height, shape.Bands, encoding)
                : null;
        }
        var grey = Weigh(bytes, false);
        var colour = settings.ByColour && shape.Bands >= 3 ? Weigh(bytes, true) : grey;
        return (grey, colour) switch {
            (null, null) => ImageWorkGate.LightConversion,
            ({ } g, null) => g,
            (null, { } c) => c,
            ({ } g, { } c) => new ConversionWeight(
            Math.Max(g.Megabytes, c.Megabytes), g.Avif || c.Avif, g.MultiThreaded || c.MultiThreaded,
            g.HeavySplit || c.HeavySplit, Math.Max(g.SplitPieces, c.SplitPieces))
        };
    }

    public static string ExtensionOf(PageEncoding encoding) => encoding switch {
        PageEncoding.Avif => ".avif",
        PageEncoding.Jxl => ".jxl",
        _ => ".webp"
    };
    internal static (int Quality, float Distance) LevelOf(PageEncoding encoding, PageConversionStop stop) => encoding switch {
        PageEncoding.LosslessWebp => (100, 0),
        PageEncoding.Jxl => (0, PageConversionSettings.Distance(stop)),
        PageEncoding.Avif => (PageConversionSettings.Quality(PageConversionFormat.Avif, stop), 0),
        _ => (PageConversionSettings.Quality(PageConversionFormat.Webp, stop), 0)
    };
    internal static PageEncoding LossyEncoding(PageConversionFormat format) => format switch {
        PageConversionFormat.Avif => PageEncoding.Avif,
        PageConversionFormat.Jxl when JpegXl.IsAvailable => PageEncoding.Jxl,
        _ => PageEncoding.Webp
    };
    private static bool Convertible(ReadOnlySpan<byte> bytes, string extension) =>
        FormatOf(bytes, extension) is var format && (format == "jpg" || (format == "png" && !IsAnimatedPng(bytes))) &&
        bytes.Length >= MinPageBytes;
    private static PageEncoding? Decide(ReadOnlySpan<byte> bytes, string extension, PageTarget target, bool pngLossless, out string format, out PageSkip? kept) {
        format = FormatOf(bytes, extension);
        kept = format is not ("jpg" or "png") ? PageSkip.AlreadyCompact
            : format == "jpg" && target.Stop == PageConversionStop.Lossless ? PageSkip.Lossless
            : bytes.Length < MinPageBytes ? PageSkip.TooSmall
            : format == "png" && IsAnimatedPng(bytes) ? PageSkip.Animated : null;
        if (kept is not null) return null;
        return format == "png" && (target.Stop == PageConversionStop.Lossless || pngLossless)
            ? PageEncoding.LosslessWebp
            : LossyEncoding(target.Format);
    }

    public static string FormatOf(byte[] bytes, string extension) => FormatOf(bytes.AsSpan(), extension);
    internal static string FormatOf(ReadOnlySpan<byte> bytes, string extension) {
        var sniffed = ImageValidator.SniffMediaType(bytes) switch {
            "image/jpeg" => "jpg",
            "image/png" => "png",
            "image/gif" => "gif",
            "image/webp" => "webp",
            "image/avif" => "avif",
            _ => null
        };
        if (sniffed is not null) return sniffed;
        if (JpegXl.HasSignature(bytes)) return "jxl";
        if (bytes.Length > 1 && bytes[0] == 'B' && bytes[1] == 'M') return "bmp";
        return extension.TrimStart('.').ToLower(CultureInfo.InvariantCulture) switch {
            "jpeg" => "jpg",
            var other => other
        };
    }

    internal static bool IsAnimatedPng(ReadOnlySpan<byte> bytes) {
        var offset = 8;
        while (offset + 8 <= bytes.Length) {
            var length = (int)Math.Min(System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes[offset..]), int.MaxValue);
            var type = bytes.Slice(offset + 4, 4);
            if (type.SequenceEqual("acTL"u8)) return true;
            if (type.SequenceEqual("IDAT"u8)) return false;
            if (length > bytes.Length - offset - 12) return false;
            offset += 12 + length;
        }
        return false;
    }

    public static string ResolveFormat(IEnumerable<string> formats) {
        var distinct = formats.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return distinct.Count switch {
            0 => "unknown",
            1 => distinct[0],
            _ => "mixed"
        };
    }
}
