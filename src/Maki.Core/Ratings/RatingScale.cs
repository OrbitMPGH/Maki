namespace Maki.Core.Ratings;

public static class RatingScale {
    public const double Min = 1;
    public const double Max = 10;
    public static bool InRange(double rating) => rating is >= Min and <= Max;
    public static double Round(double rating) => Math.Round(rating, 1, MidpointRounding.AwayFromZero);
}
