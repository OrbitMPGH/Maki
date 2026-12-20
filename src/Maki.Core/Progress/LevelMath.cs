namespace Maki.Core.Progress;

public static class LevelMath {
    public const int XpPerChapter = 100;
    public const int XpPerMinuteRead = 2;
    public const int XpPerSeriesFinished = 2500;
    public static readonly int[] XpPerTier = [500, 1500, 3000, 6000, 12000, 25000];
    private const double LevelScale = 350d;
    private const double LevelExponent = 4d / 3d;
    public static long Xp(long chaptersRead, long volumesRead, long readingSeconds, long seriesFinished, IEnumerable<int> unlockedTiers) {
        var xp = (chaptersRead + volumesRead) * XpPerChapter + readingSeconds / 60 * XpPerMinuteRead
                 + seriesFinished * (long)XpPerSeriesFinished;
        foreach (var tier in unlockedTiers)
            if (tier >= 1 && tier <= XpPerTier.Length) xp += XpPerTier[tier - 1];
        return Math.Max(0, xp);
    }

    public static long XpForLevel(int level) =>
        level <= 1 ? 0 : (long)Math.Floor(LevelScale * Math.Pow(level - 1, LevelExponent));
    public static int LevelForXp(long xp) {
        if (xp <= 0) return 1;
        var level = 1 + (int)Math.Floor(Math.Pow(xp / LevelScale, 1d / LevelExponent));
        // Floating-point pow is not exactly the inverse of floating-point pow. Nudge onto the right
        // side of the boundary so the level and the "XP into this level" figure can never disagree
        // by a level, which would render a progress bar past 100% or below 0.
        while (level > 1 && XpForLevel(level) > xp) level--;
        while (XpForLevel(level + 1) <= xp) level++;
        return Math.Max(1, level);
    }

    public readonly record struct LevelProgress(int Level, long Xp, long LevelStartXp, long NextLevelXp) {
        public long IntoLevel => Xp - LevelStartXp;
        public long LevelSpan => Math.Max(1, NextLevelXp - LevelStartXp);
        public double Progress => Math.Clamp((double)IntoLevel / LevelSpan, 0, 1);
    }

    public static LevelProgress Progress(long xp) {
        var level = LevelForXp(xp);
        return new LevelProgress(level, xp, XpForLevel(level), XpForLevel(level + 1));
    }
}
