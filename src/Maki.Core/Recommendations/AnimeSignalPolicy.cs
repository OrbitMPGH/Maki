namespace Maki.Core.Recommendations;

public enum AnimeSignalRole { Neutral, Positive, Avoided }
public enum AnimeSignalStrength { Subtle, Balanced, Full }
public enum AnimeSupersededBy { None, Library, Feedback, Ignored }
public readonly record struct AnimeSignalPrecedence(IReadOnlySet<long> Library, IReadOnlySet<long> Opinion, IReadOnlySet<long> Ignored) {
    public AnimeSupersededBy Reason(long mangaBakaId) =>
        Library.Contains(mangaBakaId) ? AnimeSupersededBy.Library
        : Opinion.Contains(mangaBakaId) ? AnimeSupersededBy.Feedback
        : Ignored.Contains(mangaBakaId) ? AnimeSupersededBy.Ignored : AnimeSupersededBy.None;
    public bool Supersedes(long mangaBakaId) => Reason(mangaBakaId) != AnimeSupersededBy.None;
}

public static class AnimeSignalPolicy {
    public const AnimeSignalStrength DefaultStrength = AnimeSignalStrength.Balanced;
    public static double RatingShareOf(AnimeSignalStrength strength) => strength switch {
        AnimeSignalStrength.Subtle => 0.35,
        AnimeSignalStrength.Full => 1.0,
        _ => 0.5,
    };
    private const double RatingSeedScale = 2.0;
    public static double SeedScaleOf(AnimeSignalStrength strength) => RatingSeedScale * RatingShareOf(strength);
    public const int PositiveScoreFloor = 7;
    public const int AvoidScoreCeiling = 4;
    public const double DroppedStrength = 0.75;
    public static AnimeSignalRole RoleOf(AnimeWatchStatus status, double score) {
        if (status == AnimeWatchStatus.Dropped || RawAvoidStrengthOf(status, score) > 0) return AnimeSignalRole.Avoided;
        if (status == AnimeWatchStatus.Planning) return AnimeSignalRole.Neutral;
        return score >= PositiveScoreFloor ? AnimeSignalRole.Positive : AnimeSignalRole.Neutral;
    }

    public static double AvoidStrengthOfScore(double score) =>
        score is >= 1 and <= AvoidScoreCeiling ? (AvoidScoreCeiling + 1 - score) / AvoidScoreCeiling : 0;
    private static double RawAvoidStrengthOf(AnimeWatchStatus status, double score) {
        // Planning is not evidence either way: nobody drops a show they never started, and a score
        // on an unwatched entry is somebody rating the premise.
        if (status == AnimeWatchStatus.Planning) return 0;
        var rated = AvoidStrengthOfScore(score);
        return status == AnimeWatchStatus.Dropped ? Math.Max(rated, DroppedStrength) : rated;
    }

    public static double AvoidStrengthOf(AnimeWatchStatus status, double score, AnimeSignalStrength strength) =>
        RawAvoidStrengthOf(status, score) * RatingShareOf(strength);
    public static double SeedWeightOf(AnimeWatchStatus status, double score, AnimeSignalStrength strength) =>
        RoleOf(status, score) != AnimeSignalRole.Positive ? 0 : score / 10.0 * SeedScaleOf(strength);
    public static AnimeSignalStrength ParseStrength(string? raw) => raw?.ToLowerInvariant() switch {
        "subtle" => AnimeSignalStrength.Subtle,
        "full" => AnimeSignalStrength.Full,
        _ => DefaultStrength,
    };
    public static string NameOf(AnimeSignalStrength strength) => strength switch {
        AnimeSignalStrength.Subtle => "subtle",
        AnimeSignalStrength.Full => "full",
        _ => "balanced",
    };
}
