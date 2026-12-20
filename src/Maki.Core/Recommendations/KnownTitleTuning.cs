namespace Maki.Core.Recommendations;

public enum KnownTitleMode { Off, Demote, Exclude }
public sealed record KnownTitleTuning {
    public static readonly KnownTitleTuning Default = new();
    public KnownTitleMode WatchedAnime { get; init; } = KnownTitleMode.Exclude;
    public double WatchedDemotion { get; init; } = 1.0;
    public double UnwatchedWeight { get; init; }
    public int UnwatchedMaxRank { get; init; } = 1000;
    public double FullAdaptationRate { get; init; } = 0.25;
    public int MinWatched { get; init; } = 20;
    public bool Active => WatchedAnime != KnownTitleMode.Off || UnwatchedWeight > 0;
    public double UnwatchedStrength(long rank, int watchedFamous, int famous) {
        if (rank < 1 || rank > UnwatchedMaxRank || UnwatchedMaxRank < 2 || famous <= 0 || watchedFamous < MinWatched || FullAdaptationRate <= 0)
            return 0;
        var rate = Math.Min(1, (double)watchedFamous / famous / FullAdaptationRate);
        var fame = 1 - (Math.Log(rank) / Math.Log(UnwatchedMaxRank));
        return rate * fame;
    }
}
