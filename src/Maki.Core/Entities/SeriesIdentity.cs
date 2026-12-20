namespace Maki.Core.Entities;

public static partial class SeriesIdentity {
    public static string For(Series series) =>
        series.MangaBakaId is int mb ? $"mb:{mb}"
        : !string.IsNullOrWhiteSpace(series.MangaDexUuid) ? $"md:{series.MangaDexUuid}"
        : series.AniListId is int al ? $"al:{al}" : series.MalId is int mal ? $"mal:{mal}" : ForTitle(series.Title);
    public static string ForTitle(string title) => $"t:{NormalizeTitle(title)}";
    public static string NormalizeTitle(string title) {
        var decomposed = title.Normalize(NormalizationForm.FormD);
        var stripped = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) stripped.Append(ch);
        var t = stripped.ToString().Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        t = NonWord().Replace(t, " ");
        return Whitespace().Replace(t, " ").Trim();
    }

    [GeneratedRegex(@"[^\w\s]")]
    private static partial Regex NonWord();
    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
