namespace Maki.Api.Dtos;

public record ProfileTierDto(string Tier, bool Allowed, bool Grouped = false);
public record FormatScoreDto(int FormatId, int Score);

public record UpgradeProfileDto(
    int Id, string Name, string? Description, IReadOnlyList<ProfileTierDto> Tiers, string Cutoff, bool UpgradesEnabled,
    int MinScoreDelta, int? MaxTierScoreDrop, int UpgradeUntilScore, IReadOnlyList<FormatScoreDto> FormatScores,
    int ResolutionWeight, int CompressionWeight, int PageTolerancePercent, bool AllowReplacingUnknown, int Version,
    int SeriesCount) {
    public static UpgradeProfileDto From(UpgradeProfile p, int seriesCount) => new(
        p.Id, p.Name, p.Description,
        [.. p.Tiers.Select(t => new ProfileTierDto(QualityNames.Tier(t.Tier), t.Allowed, t.Grouped))],
        QualityNames.Tier(p.Cutoff), p.UpgradesEnabled, p.MinScoreDelta, p.MaxTierScoreDrop, p.UpgradeUntilScore,
        [.. p.FormatScores.Select(s => new FormatScoreDto(s.FormatId, s.Score))], p.ResolutionWeight, p.CompressionWeight,
        p.PageTolerancePercent, p.AllowReplacingUnknown, p.Version, seriesCount);
}

public record UpgradeProfileWriteDto(
    string? Name, List<ProfileTierDto>? Tiers, string? Cutoff, bool UpgradesEnabled, int MinScoreDelta, int UpgradeUntilScore,
    List<FormatScoreDto>? FormatScores, int PageTolerancePercent, bool AllowReplacingUnknown, int ResolutionWeight = 0,
    int CompressionWeight = 0, string? Description = null, int? MaxTierScoreDrop = null);

public record FormatConditionDto(string Type, string Value, bool Required, bool Negate);

public record QualityFormatDto(int Id, string Name, IReadOnlyList<FormatConditionDto> Conditions, int Version, int ProfileCount) {
    public static QualityFormatDto From(QualityFormat f, int profileCount) => new(
        f.Id, f.Name,
        [.. f.Conditions.Select(c => new FormatConditionDto(QualityNames.ConditionType(c.Type), c.Value, c.Required, c.Negate))],
        f.Version, profileCount);
}

public record QualityFormatWriteDto(string? Name, List<FormatConditionDto>? Conditions);

public record CutoffUnmetRowDto(
    int SeriesId, string SeriesTitle, int ChapterId, decimal? ChapterNumber, string? ChapterTitle, int FileId, string FileName,
    ChapterFileQualityDto Quality, int ProfileId, string ProfileName, string Cutoff, string? SeriesCoverUrl = null);

public record CutoffUnmetPageDto(IReadOnlyList<CutoffUnmetRowDto> Rows, int Total, int Page, int PageSize);

public record UpgradeSummaryDto(
    bool ProfilesConfigured, long TrashBytes = 0, int TrashFiles = 0, string? LastScanDate = null, bool ScanRunning = false,
    int PendingProposals = 0, string? LastVolumeSearchDate = null);

public record QualitySnapshotDto(
    string Tier, string? SourceName, string? Group, int? PageCount, int? MedianWidth, int? MedianHeight, string? ImageFormat,
    long? SizeBytes, int Score) {
    public static QualitySnapshotDto From(QualitySnapshot s) => new(
        QualityNames.TryParseTier(s.Tier, out var tier) ? QualityNames.Tier(tier) : "unknown",
        s.SourceName, s.Group, s.PageCount, s.MedianWidth, s.MedianHeight, s.ImageFormat, s.SizeBytes, s.Score);
}

public record SourceOrderDto(
    string? SeriesMode, string DefaultMode, string Mode, IReadOnlyList<int> Order, IReadOnlyList<SourceQualityDto> Sources,
    ScoutSnapshot? Scout, IReadOnlyList<int> QualityOrder, IReadOnlyDictionary<int, string> Tiers,
    IReadOnlyDictionary<int, string> Demoted, FoldCheckSnapshot? FoldCheck = null);

public record SourceQualityDto(
    int MappingId, int Samples, int MedianWidth, double BitsPerPixel, string? ImageFormat, DateTime LatestUtc, bool Reliable,
    int? ResolutionPoints, int? CompressionPoints) {
    public static SourceQualityDto From(int mappingId, SourceQualityEstimate estimate, UpgradeProfile? profile, DateTime nowUtc) {
        var candidate = estimate.Apply(new QualityCandidate(QualityTier.Unknown, null, null, null, null, null, null, null, null, null));
        var points = profile is null ? ((int, int)?)null : MeasuredQuality.Points(profile, candidate);
        return new SourceQualityDto(mappingId, estimate.Samples, estimate.MedianWidth,
            Math.Round(MeasuredQuality.BitsPerPixel(candidate) ?? 0, 2), estimate.ImageFormat, estimate.LatestUtc,
            estimate.IsReliable(nowUtc), points?.Item1, points?.Item2);
    }
}

public record UpgradeHistoryState(bool Reverted, bool TrashAvailable);

public record UpgradeQueueInfoDto(
    string Outcome, string? Reason, QualitySnapshotDto? Before, QualitySnapshotDto? Predicted, QualitySnapshotDto? After,
    int? HistoryId, bool Reverted, bool TrashAvailable, bool Force, string? HistoryGroupId = null, int ReplacedFiles = 0) {
    public static UpgradeQueueInfoDto? From(string? json, UpgradeHistoryState? history = null) {
        if (TorrentUpgradeInfo.Parse(json) is { } torrent)
            return new UpgradeQueueInfoDto(
                torrent.Outcome, null, null, null, null, null, history?.Reverted ?? false, history?.TrashAvailable ?? false,
                false, torrent.HistoryGroupId?.ToString(), torrent.ReplacedFileIds.Count);
        return UpgradeInfo.Parse(json) is { } info
            ? new UpgradeQueueInfoDto(
            info.Outcome, info.Reason, QualitySnapshotDto.From(info.Before), QualitySnapshotDto.From(info.Predicted),
            info.After is null ? null : QualitySnapshotDto.From(info.After), info.HistoryId, history?.Reverted ?? false,
            history?.TrashAvailable ?? false, info.Force)
            : null;
    }
}

public record UpgradeHistoryRowDto(
    int Id, int SeriesId, string SeriesTitle, int ChapterId, decimal? ChapterNumber, string? ChapterTitle, int FileId,
    string FileName, QualitySnapshotDto Before, QualitySnapshotDto After, string ProfileName, long TrashBytes,
    bool TrashAvailable, DateTime CreatedAt, DateTime? RevertedAt, string? GroupId = null, int GroupSize = 1,
    string? SeriesCoverUrl = null);

public record UpgradeHistoryPageDto(IReadOnlyList<UpgradeHistoryRowDto> Rows, int Total, int Page, int PageSize);

public record UpgradeCandidateOutcomeDto(
    int MappingId, string SourceName, string SourceChapterId, string Reason, bool Probed, int? PageCount,
    int? MedianWidth, int? Score);

public record UpgradeScanResultDto(
    int SeriesScanned, int ChaptersChecked, int CandidatesProbed, int Enqueued, IReadOnlyDictionary<string, int> Skipped,
    IReadOnlyList<UpgradeCandidateOutcomeDto> Candidates, int? QueuedFromMappingId) {
    public static UpgradeScanResultDto From(Services.UpgradeScanResult r) => new(
        r.SeriesScanned, r.ChaptersChecked, r.CandidatesProbed, r.Enqueued, r.Skipped,
        [.. r.Candidates.Select(c => new UpgradeCandidateOutcomeDto(c.MappingId, c.SourceName, c.SourceChapterId, c.Reason, c.Probed, c.PageCount, c.MedianWidth, c.Score))],
        r.QueuedFromMappingId);
}

public record UpgradeScanRequest(int? SeriesId, int? ChapterId = null);
public record NumberRangeDto(decimal Start, decimal End);

public record ReleaseSpanDto(decimal? VolumeStart, decimal? VolumeEnd, IReadOnlyList<NumberRangeDto> Chapters, bool WholeSeries) {
    public static ReleaseSpanDto From(ReleaseSpan span, bool wholeSeries = false) => new(
        span.Volumes?.Start, span.Volumes?.End,
        [.. span.ChapterSegments.Select(s => new NumberRangeDto(s.Start, s.End))], wholeSeries);
}

public record TorrentProposalDto(
    int Id, int SeriesId, string SeriesTitle, string Title, string Indexer, long SizeBytes, ReleaseSpanDto Span,
    IReadOnlyList<string> Reasons, int UpgradeCount, int AlreadyMetCount, int SkippedCount, int MissingCount,
    int UnknownCount, int Score, string Tier, string Status, DateTime CreatedAtUtc, DateTime? ResolvedAtUtc,
    int? QueueItemId, string? SeriesCoverUrl = null);

public record ReleaseParsedDto(
    ReleaseSpanDto Span, string Tier, int Score, string Verdict, IReadOnlyList<string> Reasons, int UpgradeCount,
    int AlreadyMetCount, int MissingCount, bool TitleMatched, string? RivalTitle);

public record SeriesVolumeSearchResultDto(bool Searched, int ResultCount, int? Grabbed, int? ProposalId, string? Reason);
public record VolumeSearchRequest(int? SeriesId);
public record SetTrustedRequest(bool Trusted);
public record TrustedDto(bool Trusted);

public static class QualityNames {
    public static string Tier(QualityTier tier) => QualitySnapshot.TierName(tier);
    public static bool TryParseTier(string? value, out QualityTier tier) =>
        Enum.TryParse(value, ignoreCase: true, out tier) && Enum.IsDefined(tier) && !int.TryParse(value, out _);
    public static string ConditionType(FormatConditionType type) {
        var name = type.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    public static bool TryParseConditionType(string? value, out FormatConditionType type) =>
        Enum.TryParse(value, ignoreCase: true, out type) && Enum.IsDefined(type) && !int.TryParse(value, out _);
}
