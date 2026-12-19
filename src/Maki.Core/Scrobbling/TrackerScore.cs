using Maki.Core.Ratings;

namespace Maki.Core.Scrobbling;

public static class TrackerScore
{
    public static int Hundred(double score) =>
        Math.Clamp((int)Math.Round(score * 10, MidpointRounding.AwayFromZero), 0, 100);

    public static double? FromHundred(double raw) =>
        raw >= 10 ? RatingScale.Round(Math.Min(raw / 10, 10)) : null;

    public static double Tenths(double score) => RatingScale.Round(Math.Clamp(score, 1, 10));

    public static int? KitsuTwenty(double score) =>
        score <= 0 ? null : Math.Clamp((int)Math.Round(score * 2, MidpointRounding.AwayFromZero), 2, 20);

    public static int Whole(double score) =>
        Math.Clamp((int)Math.Round(score, MidpointRounding.AwayFromZero), 0, 10);

    public static double ToStep(double rating, double step) =>
        step <= 0 ? rating : RatingScale.Round(Math.Round(rating / step, MidpointRounding.AwayFromZero) * step);

    public static bool Differs(double? local, double remote, double step) =>
        local is not { } rating || Math.Abs(ToStep(rating, step) - RatingScale.Round(remote)) > 0.001;
}
