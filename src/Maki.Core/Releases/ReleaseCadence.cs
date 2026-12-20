namespace Maki.Core.Releases;

public enum CadenceState { Unknown, Irregular, Expected, Late, Stalled }
public sealed record ReleaseCadenceEstimate(
    CadenceState State, int ReleaseDays, double? Interval, double? Spread, DateTime? LastRelease, DateTime? WindowStart,
    DateTime? WindowEnd, double Confidence, int Hits, int Checked);

public static class ReleaseCadence {
    public const int MinReleaseDays = 4;
    public const int RecentGaps = 10;
    public const int Backtest = 10;
    public const int MinChecked = 3;
    public const double MinConfidence = 0.55;
    public const double HighConfidence = 0.75;
    public const double MaxIntervalDays = 90;
    public static ReleaseCadenceEstimate Estimate(IEnumerable<DateTime> releases, DateTime now) {
        var times = releases.Where(r => r <= now).Order().ToList();
        var days = times.Select(t => DateOnly.FromDateTime(t)).Distinct().ToList();
        if (days.Count < MinReleaseDays)
            return new ReleaseCadenceEstimate(
                CadenceState.Unknown, days.Count, null, null, times.Count > 0 ? times[^1] : (DateTime?)null, null, null, 0.5, 0, 0);
        var (interval, spread, halfWidth) = Fit(days, days.Count);
        var hits = 0;
        var tested = 0;
        for (var i = Math.Max(MinReleaseDays, days.Count - Backtest); i < days.Count; i++) {
            var (m, _, w) = Fit(days, i);
            var predicted = days[i - 1].AddDays((int)Math.Round(m));
            tested++;
            if (Math.Abs(days[i].DayNumber - predicted.DayNumber) <= w) hits++;
        }
        var confidence = (hits + 1.0) / (tested + 2.0);
        var last = times[^1];
        // A window wider than two thirds of the cycle says no more than the cycle itself does.
        // The one-day floor on the window is not a wandering rhythm, so a daily series is not held to it.
        var state = tested < MinChecked
            ? CadenceState.Unknown
            : interval > MaxIntervalDays || confidence < MinConfidence || halfWidth > Math.Max(1, interval / 3)
                ? CadenceState.Irregular
                : CadenceState.Expected;
        DateTime? start = null, end = null;
        if (state == CadenceState.Expected) {
            var expected = last.AddDays(Math.Round(interval));
            start = expected.AddDays(-halfWidth);
            end = expected.AddDays(halfWidth);
            var staleAfter = last.AddDays(2 * Math.Round(interval) + halfWidth);
            if (now > staleAfter) {
                state = CadenceState.Stalled;
                start = end = null;
            } else if (now > end) state = CadenceState.Late;
        }
        return new ReleaseCadenceEstimate(state, days.Count, interval, spread, last, start, end, confidence, hits, tested);
    }

    private static (double Interval, double Spread, int HalfWidth) Fit(List<DateOnly> days, int end) {
        var from = Math.Max(0, end - RecentGaps - 1);
        var gaps = new List<double>();
        for (var i = from + 1; i < end; i++) gaps.Add(days[i].DayNumber - days[i - 1].DayNumber);
        var interval = Median(gaps);
        var spread = Median(gaps.Select(g => Math.Abs(g - interval)).ToList());
        // A day either side at least; wider when the gaps wander or the cadence is long, so a
        // monthly series gets roughly a week rather than a day.
        var halfWidth = Math.Max(1, Math.Max((int)Math.Ceiling(spread), (int)(interval / 5)));
        return (interval, spread, halfWidth);
    }

    private static double Median(List<double> values) {
        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }
}
