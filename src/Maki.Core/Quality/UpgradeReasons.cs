namespace Maki.Core.Quality;

public static class UpgradeReasons {
    public const string TierNotAllowed = "tier_not_allowed";
    public const string ScoreNotHigher = "score_not_higher";
    public const string FewerPages = "fewer_pages";
    public const string Unmeasurable = "unmeasurable";
    public const string QuietPeriod = "quiet_period";
    public const string ProbeFailed = "probe_failed";
    public const string SourceCooldown = "source_cooldown";
    public const string Enqueued = "enqueued";
    public const string UpgradeRejected = "upgrade_rejected";
    public const string RevertedByUser = "reverted_by_user";
    public const string RepeatedFailure = "repeated_failure";
    public const string EstimateNotHigher = "estimate_not_higher";
    public static readonly TimeSpan EstimateMemoLifetime = TimeSpan.FromDays(30);
    public const string NoOtherSource = "no_other_source";
    public const string SharedFile = "shared_file";
    public const string SameCopy = "same_copy";
    public const string UnsupportedFile = "unsupported_file";
    public const string RemovalScheduled = "removal_scheduled";
    public const string AlreadyRead = "already_read";
    public static string Explain(UpgradeProfile profile, int? currentPageCount, QualityScore candidate, int? candidateWidth, int? candidatePageCount) {
        if (!QualityScorer.Allows(profile, candidate.Tier)) return TierNotAllowed;
        if (candidateWidth is null) return Unmeasurable;
        if (candidatePageCount < currentPageCount * (1 - profile.PageTolerancePercent / 100.0)) return FewerPages;
        return ScoreNotHigher;
    }
}
