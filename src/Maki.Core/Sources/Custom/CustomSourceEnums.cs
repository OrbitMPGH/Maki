namespace Maki.Core.Sources.Custom;

public static class CustomSourceEnums
{
    public static SourceKind? Kind(string? value) => value?.ToLowerInvariant() switch
    {
        "official" => SourceKind.Official,
        "scanlator" => SourceKind.Scanlator,
        "aggregator" => SourceKind.Aggregator,
        _ => null
    };

    public static SourceRating? Rating(string? value) => value?.ToLowerInvariant() switch
    {
        "general" => SourceRating.General,
        "mature" => SourceRating.Mature,
        "adult" => SourceRating.Adult,
        _ => null
    };

    public static SourceContent? Content(IEnumerable<string>? values)
    {
        var content = SourceContent.None;
        foreach (var value in values ?? [])
        {
            content |= value.ToLowerInvariant() switch
            {
                "manga" => SourceContent.Manga,
                "manhwa" => SourceContent.Manhwa,
                "manhua" => SourceContent.Manhua,
                "webtoon" => SourceContent.Webtoon,
                "doujinshi" => SourceContent.Doujinshi,
                _ => (SourceContent)(-1)
            };
        }

        return content is SourceContent.None || (int)content < 0 ? null : content;
    }

    public static string? Status(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "ongoing" or "on going" or "publishing" or "releasing" => "Ongoing",
        "completed" or "complete" or "finished" or "end" or "ended" => "Completed",
        "hiatus" or "on hiatus" => "Hiatus",
        "cancelled" or "canceled" or "dropped" or "discontinued" => "Cancelled",
        _ => null
    };

    public static CultureInfo Culture(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return CultureInfo.InvariantCulture;
        try { return CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { return CultureInfo.InvariantCulture; }
    }
}
