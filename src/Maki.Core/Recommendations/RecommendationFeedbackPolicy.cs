namespace Maki.Core.Recommendations;

public static class RecommendationFeedbackPolicy {
    public static bool Apply(RecommendationFeedback state, string action, RecommendationExposure medium, DateTime nowUtc) {
        var suppression = state.Suppression;
        var expiry = state.DismissedUntilUtc;
        var exposure = state.Exposure;
        var sentiment = state.Sentiment;
        switch (action) {
            // Liking clears suppression because the two contradict: a reader who says they liked a
            // title has answered the question hiding it was asking. Exposure is left alone, since
            // "I read this and liked it" is both facts at once.
            case "like":
                state.Sentiment = RecommendationSentiment.Liked;
                state.Suppression = RecommendationSuppression.None;
                state.DismissedUntilUtc = null;
                break;
            // Disliking hides, because continuing to recommend something the reader just rejected is
            // the complaint this exists to answer. It also joins the avoided set, so titles that
            // resemble this one rank lower. That resemblance is a vector neighbourhood: no genre,
            // author or franchise is named, and nothing is excluded outright.
            case "dislike":
                state.Sentiment = RecommendationSentiment.Disliked;
                state.Suppression = RecommendationSuppression.Hidden;
                state.DismissedUntilUtc = null;
                break;
            // Only the opinion. Clearing a dislike deliberately leaves the title hidden, the same way
            // clearing exposure leaves a hide alone: one action, one dimension. Restoring it to the
            // queue is clear-suppression, which the menu offers separately.
            case "clear-sentiment": state.Sentiment = RecommendationSentiment.None; break;
            case "hide":
                state.Suppression = RecommendationSuppression.Hidden;
                state.DismissedUntilUtc = null;
                break;
            case "dismiss" when state.Suppression != RecommendationSuppression.Hidden:
                if (state.Suppression != RecommendationSuppression.Dismissed || state.DismissedUntilUtc is null || state.DismissedUntilUtc <= nowUtc) {
                    state.Suppression = RecommendationSuppression.Dismissed;
                    state.DismissedUntilUtc = nowUtc.AddDays(30);
                }
                break;
            case "mark-exposed":
                state.Exposure |= medium == RecommendationExposure.None ? RecommendationExposure.Unspecified : medium;
                break;
            case "clear-suppression":
                state.Suppression = RecommendationSuppression.None;
                state.DismissedUntilUtc = null;
                break;
            case "clear-exposure": state.Exposure = RecommendationExposure.None; break;
        }
        return state.Suppression != suppression || state.DismissedUntilUtc != expiry || state.Exposure != exposure || state.Sentiment != sentiment;
    }

    public static bool Suppresses(RecommendationFeedback state, DateTime nowUtc) =>
        state.Exposure != RecommendationExposure.None || state.Suppression == RecommendationSuppression.Hidden ||
        state.Suppression == RecommendationSuppression.Dismissed && state.DismissedUntilUtc > nowUtc;
    public static double AddedWeight(DateTime addedAtUtc, DateTime nowUtc) =>
        1 + 0.5 * Math.Pow(2, -Math.Max(0, (nowUtc - addedAtUtc).TotalDays) / 90);
    public const double LikedWeight = 1.6;
    public const int AvoidRatingCeiling = 4;
    public static double AvoidStrength(double rating) => rating is >= 1 and <= AvoidRatingCeiling ? (5 - rating) / 4.0 : 0;
}
