namespace Maki.Core.Recommendations;

public readonly record struct SeriesReadSignal(int Completed, int Downloaded, long Seconds, DateTime? LastReadAt, bool StatusCompleted = false, int? KnownChapters = null) {
    public bool HasReading => Completed > 0 || StatusCompleted;
}

public static class TasteWeights {
    public const double Neutral = 1.0;
    public const int DefaultCompletedChapters = 10;
    public static int EffectiveDepth(SeriesReadSignal signal) {
        if (!signal.StatusCompleted) return signal.Completed;
        var known = Max(signal.Completed, Max(signal.Downloaded, signal.KnownChapters ?? 0));
        return known > 0 ? known : DefaultCompletedChapters;
    }

    public static double Weight(SeriesReadSignal signal, DateOnly today, TasteTuning tuning) {
        if (tuning.IsUniform || !signal.HasReading) return Neutral;
        var depth = Curve(EffectiveDepth(signal), tuning.DepthSaturationChapters);
        var ratio = signal.StatusCompleted
            ? 1.0
            : signal.Downloaded > 0 ? Clamp((double)signal.Completed / signal.Downloaded, 0, 1) : 0;

        var hasTime = signal.Seconds > 0;
        var total = tuning.DepthWeight + tuning.RatioWeight + (hasTime ? tuning.EngageWeight : 0);
        if (total <= 0) return Neutral;
        var evidence = (tuning.DepthWeight * depth + tuning.RatioWeight * ratio) / total;
        if (hasTime) {
            var engage = Curve(signal.Seconds / 60.0, tuning.EngageSaturationMinutes);
            evidence += tuning.EngageWeight * engage / total;
        }
        var raw = Map(evidence * Recency(signal.LastReadAt, today, tuning), tuning);
        return Quantize(raw, tuning.WeightQuantum);
    }

    public static double Blend(double ratingWeight, double behaviouralWeight, TasteTuning tuning) {
        var alpha = Clamp(tuning.RatingBlendAlpha, 0, 1);
        return alpha >= 1.0
            ? ratingWeight
            : Quantize(alpha * ratingWeight + (1 - alpha) * behaviouralWeight, tuning.WeightQuantum);
    }

    static double Curve(double value, double saturation) {
        if (value <= 0 || saturation <= 0) return 0;
        return Clamp(Log(1 + value) / Log(1 + saturation), 0, 1);
    }

    static double Recency(DateTime? lastReadAt, DateOnly today, TasteTuning tuning) {
        var floor = Clamp(tuning.RecencyFloor, 0, 1);
        if (lastReadAt is null || tuning.RecencyHalfLifeDays <= 0) return floor;
        var days = Max(0, today.DayNumber - DateOnly.FromDateTime(lastReadAt.Value).DayNumber);
        return floor + (1 - floor) * Pow(2, -days / tuning.RecencyHalfLifeDays);
    }

    static double Map(double signal, TasteTuning tuning) {
        var neutral = Clamp(tuning.NeutralSignal, 0, 1);
        signal = Clamp(signal, 0, 1);
        if (signal <= neutral) {
            var min = Min(tuning.MinWeight, Neutral);
            return neutral <= 0 ? Neutral : min + (Neutral - min) * (signal / neutral);
        }
        var max = Max(tuning.MaxWeight, Neutral);
        return neutral >= 1 ? Neutral : Neutral + (max - Neutral) * ((signal - neutral) / (1 - neutral));
    }

    static double Quantize(double weight, double quantum) =>
        quantum <= 0 ? weight : Round(Round(weight / quantum) * quantum, 4);
}
