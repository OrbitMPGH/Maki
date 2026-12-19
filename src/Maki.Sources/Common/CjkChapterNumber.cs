namespace Maki.Sources.Common;

internal static partial class CjkChapterNumber
{
    [GeneratedRegex(@"第?\s*([0-9]+(?:\.[0-9]+)?)\s*[话話回]")]
    private static partial Regex ChapterMarkerRegex();

    [GeneratedRegex(@"第?\s*([0-9]+)\s*[卷巻]")]
    private static partial Regex VolumeMarkerRegex();

    // NFKC-normalize first so fullwidth digits read as ASCII.
    public static decimal? Chapter(string label) =>
        ChapterMarkerRegex().Match(label.Normalize(NormalizationForm.FormKC)) is { Success: true } m
        && decimal.TryParse(m.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : null;

    public static int? Volume(string label) =>
        VolumeMarkerRegex().Match(label.Normalize(NormalizationForm.FormKC)) is { Success: true } m
        && int.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
}
