namespace Maki.Core.Recommendations;

public static class ProvisionalRatingPolicy {
    public const double MinConfidence = 0.35;
    public const double DepthShare = 0.30;
    public const double RatioShare = 0.15;
    public const double DepthSaturationChapters = 60;
    public static double Confidence(int read, int? totalChapters, bool completed) {
        var depth = read <= 0 ? 0 : Math.Min(1, Math.Log(1 + read) / Math.Log(1 + DepthSaturationChapters));
        var ratio = completed && totalChapters is > 0 ? Math.Clamp((double)read / totalChapters.Value, 0, 1) : 0;
        return MinConfidence + DepthShare * depth + RatioShare * ratio;
    }

    public static double Weight(double rating, double confidence, TasteTuning tuning) {
        var weight = TasteWeights.Neutral + confidence * (rating / 5.0 - TasteWeights.Neutral);
        return tuning.WeightQuantum <= 0
            ? weight
            : Math.Round(Math.Round(weight / tuning.WeightQuantum) * tuning.WeightQuantum, 4);
    }

    public static double AvoidStrength(double rating, double confidence) =>
        RecommendationFeedbackPolicy.AvoidStrength(rating) * confidence;
}
