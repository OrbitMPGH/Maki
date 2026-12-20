namespace Maki.Core.Quality;

public sealed class UpgradeInfo {
    public int ChapterFileId { get; set; }
    public int AttemptId { get; set; }
    public int ProfileId { get; set; }
    public int ProfileVersion { get; set; }
    public QualitySnapshot Before { get; set; } = new();
    public QualitySnapshot Predicted { get; set; } = new();
    public QualitySnapshot? After { get; set; }
    public string Outcome { get; set; } = UpgradeOutcomes.Pending;
    public string? Reason { get; set; }
    public int? HistoryId { get; set; }
    public bool Force { get; set; }
    public bool IgnoreGuards { get; set; }
    public bool Requested { get; set; }
    public string Serialize() => JsonSerializer.Serialize(this, QualitySnapshot.Json);
    public static UpgradeInfo? Parse(string? json) {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<UpgradeInfo>(json, QualitySnapshot.Json); } catch (JsonException) { return null; }
    }
}

public static class UpgradeOutcomes {
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Rejected = "rejected";
}

public sealed class QualitySnapshot {
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string Tier { get; set; } = "unknown";
    public string? SourceName { get; set; }
    public string? SourceChapterId { get; set; }
    public string? Group { get; set; }
    public int? PageCount { get; set; }
    public int? MedianWidth { get; set; }
    public int? MedianHeight { get; set; }
    public double? UpscaleFactor { get; set; }
    public string? ImageFormat { get; set; }
    public long? SizeBytes { get; set; }
    public int Score { get; set; }
    public string? StoredImageFormat { get; set; }
    public long? ConversionSavedBytes { get; set; }
    public string? CheckedWith { get; set; }
    public int? SplitPageCount { get; set; }
    public void RestoreFormatOnto(Entities.ChapterFile file, DateTime now) {
        file.ResetConversion();
        file.ConversionQueuedAtUtc = null;
        file.ImageFormat = StoredImageFormat ?? ImageFormat;
        if (StoredImageFormat is not null) {
            file.OriginalImageFormat = ImageFormat;
            file.ConversionSavedBytes = ConversionSavedBytes ?? 0;
            file.ConversionCheckedAtUtc = now;
        }
        if (CheckedWith is not null) {
            file.CheckedWith = CheckedWith;
            file.ConversionCheckedAtUtc = now;
        }
        file.SplitPageCount = SplitPageCount;
    }

    public string? ReleaseName { get; set; }
    public string? ReleaseHash { get; set; }
    public static string TierName(QualityTier tier) => tier.ToString().ToLowerInvariant();
    public QualityTier ParsedTier() =>
        Enum.TryParse<QualityTier>(Tier, ignoreCase: true, out var tier) && Enum.IsDefined(tier) ? tier : QualityTier.Unknown;
    public string Serialize() => JsonSerializer.Serialize(this, Json);
    public static QualitySnapshot? Parse(string? json) {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<QualitySnapshot>(json, Json); } catch (JsonException) { return null; }
    }
}
