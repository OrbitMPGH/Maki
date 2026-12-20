using System.Linq.Expressions;

namespace Maki.Core.Entities;

public class ChapterFile {
    public const string RelinkSourceName = "relink";
    public static readonly Expression<Func<ChapterFile, bool>> IsNewContent =
        f => f.SourceName != RelinkSourceName && (f.ReplacedAtUtc == null || f.ReplacedAtUtc != f.DateAdded);
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string RelativePath { get; set; } = string.Empty;
    public long Size { get; set; }
    public string SourceName { get; set; } = string.Empty;
    public DateTime DateAdded { get; set; }
    public string? ReleaseHash { get; set; }
    public string? ReleaseName { get; set; }
    public QualityTier Tier { get; set; } = QualityTier.Unknown;
    public string? Group { get; set; }
    public bool NamedByMaki { get; set; }
    public int? PageCount { get; set; }
    public int? SplitPageCount { get; set; }
    public int? MedianWidth { get; set; }
    public int? MedianHeight { get; set; }
    public string? ImageFormat { get; set; }
    public double? UpscaleFactor { get; set; }
    public DateTime? UpscaleCheckedAtUtc { get; set; }
    public DateTime? MeasuredAtUtc { get; set; }
    public string? SourceChapterId { get; set; }
    public bool Trusted { get; set; }
    public DateTime? ReplacedAtUtc { get; set; }
    public DateTime? ConversionCheckedAtUtc { get; set; }
    public long ConversionSavedBytes { get; set; }
    public string? OriginalImageFormat { get; set; }
    public string? CheckedWith { get; set; }
    public DateTime? ConversionQueuedAtUtc { get; set; }
    public long QualitySize => Size + ConversionSavedBytes;
    public string? QualityImageFormat => OriginalImageFormat ?? ImageFormat;
    public void ForgetUpscaleCheck() {
        UpscaleFactor = null;
        UpscaleCheckedAtUtc = null;
    }

    public void ResetConversion() {
        ConversionCheckedAtUtc = null;
        CheckedWith = null;
        ConversionSavedBytes = 0;
        OriginalImageFormat = null;
        SplitPageCount = null;
    }
}
