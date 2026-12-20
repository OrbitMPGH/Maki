namespace Maki.Api.Dtos;

public record ReleaseOutlookDto(
    CadenceState State, int ReleaseDays, double? Interval, double? Spread, DateTime? LastRelease, DateTime? WindowStart,
    DateTime? WindowEnd, double Confidence, int Hits, int Checked, DateTime? AnnouncedAt, string? AnnouncedBy, bool Refreshing,
    RefreshTier RefreshTier, DateTime? LastCheckAt, DateTime? NextCheckAt);

public record UpcomingSeriesDto(int SeriesId, string Title, string? CoverUrl, ReleaseOutlookDto Outlook);
