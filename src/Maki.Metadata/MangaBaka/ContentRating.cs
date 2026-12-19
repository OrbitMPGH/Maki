namespace Maki.Metadata.MangaBaka;

public static class ContentRating
{
    public const string Safe = "safe";
    public const string Suggestive = "suggestive";
    public const string Erotica = "erotica";
    public const string Pornographic = "pornographic";
    public static readonly string[] All = [Safe, Suggestive, Erotica, Pornographic];
    public const string Default = Erotica;
    public static bool IsValid(string? rating) => rating is not null && Array.IndexOf(All, rating) >= 0;

    public static IReadOnlyList<string>? Clamp(IReadOnlyList<string>? requested, string? max)
    {
        if (requested is not { Count: > 0 }) return null;
        var allowed = Allowed(max);
        var kept = requested.Where(allowed.Contains).Distinct().ToList();
        return kept.Count > 0 ? kept : allowed;
    }

    public static bool CoversAll(IReadOnlyCollection<string>? ratings) =>
        ratings is not null && All.All(all => ratings.Contains(all, StringComparer.OrdinalIgnoreCase));

    public static bool Permits(string? rating, string? max)
    {
        var allowed = Allowed(max);
        return allowed.Count == All.Length || (rating is not null && allowed.Contains(rating));
    }

    public static IReadOnlyList<string> Allowed(string? max)
    {
        var index = max is null ? -1 : Array.IndexOf(All, max);
        return All.Take(index < 0 ? 1 : index + 1).ToList();
    }
}
