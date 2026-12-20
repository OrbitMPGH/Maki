namespace Maki.Api.Dtos;

public record AchievementDto(
    string Key, string Name, string Description, string Track, string Icon, bool Graded, bool Hidden, int Tier, string? TierName,
    long Value, long? NextThreshold, IReadOnlyList<long> Tiers, DateTime? UnlockedAt, int? UnlockId = null);

public record LevelDto(int Level, long Xp, long IntoLevel, long LevelSpan, long NextLevelXp, double Progress);
public record ReadingGoalDto(int Id, string Period, string Metric, int Target, long Progress);

public record ProgressSummaryDto(
    bool Enabled, bool ShowStreaks, LevelDto Level, long ChaptersRead, long ReadingSeconds, long SeriesFinished, long DaysRead,
    long CurrentStreak, long LongestStreak, int Earned, int Total, IReadOnlyList<AchievementDto> Recent,
    IReadOnlyList<ReadingGoalDto> Goals);

public record HeatmapDayDto(DateOnly Date, int Chapters, int Seconds);
public record LeaderboardRowDto(int UserId, string? Name, int Level, long ChaptersRead, long? CurrentStreak);
