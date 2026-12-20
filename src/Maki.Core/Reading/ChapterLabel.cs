namespace Maki.Core.Reading;

public static class ChapterLabel {
    public static string For(Chapter chapter) => For(chapter.Number, chapter.Volume, chapter.Title, chapter.IsOneShot);
    public static string For(decimal? number, int? volume, string? title, bool isOneShot) {
        if (!isOneShot && number is null && volume is { } entry) return $"Vol.{entry}";
        if (isOneShot || number is null) return title ?? "One-shot";
        var formatted = number.Value.ToString("0.###", CultureInfo.InvariantCulture);
        return volume is { } v ? $"Vol.{v} Ch.{formatted}" : $"Ch.{formatted}";
    }
}
