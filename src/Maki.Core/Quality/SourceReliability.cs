namespace Maki.Core.Quality;

public static class SourceReliability {
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);
    public const int MinFailures = 3;
    public const int FailuresPerSuccess = 3;
    public readonly record struct Outcome(int Completed, int Failed) {
        public int Attempts => Completed + Failed;
    }

    public static bool IsUnreliable(Outcome outcome) =>
        outcome.Failed >= MinFailures && outcome.Failed >= outcome.Completed * FailuresPerSuccess;
    public static IReadOnlyList<T> Demote<T>(IReadOnlyList<T> ordered, Func<T, bool> isBad) {
        var bad = ordered.Where(isBad).ToList();
        return bad.Count == 0 ? ordered : [.. ordered.Except(bad), .. bad];
    }
}
