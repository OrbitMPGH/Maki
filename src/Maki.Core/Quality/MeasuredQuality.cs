namespace Maki.Core.Quality;

public static class MeasuredQuality {
    public const int ReferenceWidth = 1000;
    public const int MinWidth = 500;
    public const int MaxWidth = 2000;
    public const double ReferenceBitsPerPixel = 1.5;
    public const double MinBitsPerPixel = ReferenceBitsPerPixel / 4;
    public const double MaxBitsPerPixel = ReferenceBitsPerPixel * 4;
    public static double MaxResolutionUnits { get; } = Math.Log2((double)MaxWidth / ReferenceWidth);
    public static double MaxCompressionUnits { get; } = Math.Log2(MaxBitsPerPixel / ReferenceBitsPerPixel);
    public static double FormatEfficiency(string? imageFormat) => imageFormat?.ToLowerInvariant() switch {
        "png" => 0.65,
        "webp" => 1.4,
        "jxl" => 1.5,
        "avif" => 2.0,
        _ => 1.0
    };
    public static double? BitsPerPixel(QualityCandidate c) =>
        c is { SizeBytes: > 0 and var size, PageCount: > 0 and var pages, MedianWidth: > 0 and var width, MedianHeight: > 0 and var height }
            ? size * 8.0 / pages / ((double)width * height) * FormatEfficiency(c.ImageFormat)
            : c.EstimatedBitsPerPixel;
    public static int? EffectiveWidth(QualityCandidate c) => EffectiveWidth(c.MedianWidth, c.UpscaleFactor);
    public static int? EffectiveWidth(int? width, double? upscaleFactor) =>
        width is > 0 and var w
            ? upscaleFactor is > UpscaleDetector.Native and var f ? (int)Math.Round(w / f) : w
            : null;
    public static bool IsUpscaled(QualityCandidate c) => c.UpscaleFactor is > UpscaleDetector.Native;
    public static double? ResolutionUnits(QualityCandidate c) =>
        EffectiveWidth(c) is { } width
            ? Math.Log2((double)Math.Clamp(width, MinWidth, MaxWidth) / ReferenceWidth)
            : null;
    public static double? CompressionUnits(QualityCandidate c) =>
        BitsPerPixel(c) is { } bpp
            ? Math.Log2(Math.Clamp(bpp, MinBitsPerPixel, MaxBitsPerPixel) / ReferenceBitsPerPixel)
            : null;
    public static (int Resolution, int Compression) Points(UpgradeProfile profile, QualityCandidate c) =>
        (Weigh(profile.ResolutionWeight, ResolutionUnits(c)), Weigh(profile.CompressionWeight, CompressionUnits(c)));
    public static (int Resolution, int Compression) OptimisticPoints(UpgradeProfile profile, QualityCandidate c) =>
        (Weigh(profile.ResolutionWeight, ResolutionUnits(c) ?? MaxResolutionUnits),
         Weigh(profile.CompressionWeight, CompressionUnits(c) ?? MaxCompressionUnits));
    public static (int Resolution, int Compression) PessimisticPoints(UpgradeProfile profile) =>
        (Weigh(profile.ResolutionWeight, Math.Log2((double)MinWidth / ReferenceWidth)),
         Weigh(profile.CompressionWeight, Math.Log2(MinBitsPerPixel / ReferenceBitsPerPixel)));
    private static int Weigh(int weight, double? units) =>
        weight == 0 || units is null ? 0 : (int)Math.Round(weight * units.Value, MidpointRounding.AwayFromZero);
}
