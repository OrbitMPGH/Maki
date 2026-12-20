using Maki.Core.Progress;
namespace Maki.Core.Tests;
public class AchievementCatalogTests {
    [Fact] public void KeysAreUnique() { var keys = AchievementCatalog.All.Select(a => a.Key).ToList(); Equal(keys.Count, keys.Distinct(StringComparer.Ordinal).Count()); }
    [Fact] public void KeysAreStableSlugs() {
        All(AchievementCatalog.All, a => { False(string.IsNullOrWhiteSpace(a.Key)); Equal(a.Key.Trim().ToLowerInvariant(), a.Key); });
    }
    [Fact] public void TiersAscendAndFitTheTierNames() {
        All(AchievementCatalog.All, a => { NotEmpty(a.Tiers); True(a.Tiers.Count <= AchievementCatalog.MaxTier, $"{a.Key} has more tiers than there are names for"); for (var i = 1; i < a.Tiers.Count; i++) { True(a.Tiers[i] > a.Tiers[i - 1], $"{a.Key} tier {i + 1} does not exceed tier {i}"); } });
    }
    [Fact] public void NoTierStepIsACliff() {
        All(AchievementCatalog.All.Where(a => a.Graded), a => { for (var i = 1; i < a.Tiers.Count; i++) { var ratio = (double)a.Tiers[i] / Math.Max(1, a.Tiers[i - 1]); True(ratio <= 5.5, $"{a.Key} jumps {ratio:F1}x from {a.Tiers[i - 1]} to {a.Tiers[i]}"); } });
    }
    [Fact] public void UngradedAchievementsShowNoTierName() { All(AchievementCatalog.All.Where(a => !a.Graded), a => Null(AchievementCatalog.TierName(a, 1))); }
    [Fact] public void TierForCountsEveryRungReached() {
        var reader = AchievementCatalog.Find("reader");
        NotNull(reader);
        Equal(0, reader.TierFor(new UserMetrics { ChaptersRead = 9 }));
        Equal(1, reader.TierFor(new UserMetrics { ChaptersRead = 10 }));
        Equal(reader.Tiers.Count, reader.TierFor(new UserMetrics { ChaptersRead = 1_000_000 }));
    }
    [Fact] public void HiddenAchievementsAreAllUngraded() { All(AchievementCatalog.All.Where(a => a.Hidden), a => False(a.Graded)); }
    [Fact] public void EveryAchievementReadsAnEmptySnapshotWithoutThrowing() { var empty = new UserMetrics(); All(AchievementCatalog.All, a => Equal(0, a.TierFor(empty))); }
    [Fact] public void LibraryTrackIsOnlyTheLibraryCounters() { var library = AchievementCatalog.All.Where(a => a.Track == AchievementTrack.Library).Select(a => a.Key).OrderBy(k => k, StringComparer.Ordinal); Equal(["archivist", "librarian"], library); }
}
