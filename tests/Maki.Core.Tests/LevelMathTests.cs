using Maki.Core.Progress;
namespace Maki.Core.Tests;
public class LevelMathTests {
    private static long Xp(long chapters, long hours, long finished = 0) => LevelMath.Xp(chapters, 0, hours * 3600, finished, []);
    [Fact] public void NobodyStartsBelowLevelOne() { Equal(1, LevelMath.LevelForXp(0)); Equal(1, LevelMath.LevelForXp(-5)); Equal(0, LevelMath.XpForLevel(1)); }
    [Fact] public void LevelForXpInvertsXpForLevel() {
        for (var level = 1; level <= 400; level++) {
            var at = LevelMath.XpForLevel(level);
            Equal(level, LevelMath.LevelForXp(at));
            Equal(level, LevelMath.LevelForXp(at + 1));
            if (level > 1) { Equal(level - 1, LevelMath.LevelForXp(at - 1)); }
        }
    }
    [Fact] public void CostPerLevelOnlyEverRises() {
        long previous = 0;
        for (var level = 2; level <= 300; level++) {
            var cost = LevelMath.XpForLevel(level) - LevelMath.XpForLevel(level - 1);
            True(cost >= previous, $"level {level} cost {cost} fell below {previous}");
            previous = cost;
        }
    }
    [Fact] public void ProgressStaysInsideItsLevel() {
        foreach (var xp in new long[] { 0, 1, 500, 12_345, 62_000, 620_000, 5_000_000 }) { var p = LevelMath.Progress(xp); InRange(p.Progress, 0, 1); True(p.IntoLevel >= 0); True(p.NextLevelXp > p.LevelStartXp); }
    }
    [Fact] public void ProgressionIsCalibratedForRealReaders() { InRange(LevelMath.LevelForXp(Xp(500, 100)), 45, 52); InRange(LevelMath.LevelForXp(Xp(5000, 1000)), 260, 290); }
    [Fact] public void TheFirstLevelArrivesWithinAHandfulOfChapters() { True(LevelMath.LevelForXp(Xp(10, 0)) >= 2); }
    [Fact] public void VolumesCountLikeChapters() { Equal(LevelMath.Xp(4, 0, 0, 0, []), LevelMath.Xp(0, 4, 0, 0, [])); }
    [Fact] public void UnknownTiersContributeNothing() { var baseline = LevelMath.Xp(10, 0, 0, 0, []); Equal(baseline, LevelMath.Xp(10, 0, 0, 0, [0, -1, 99])); True(LevelMath.Xp(10, 0, 0, 0, [1]) > baseline); }
}
