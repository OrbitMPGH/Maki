namespace Maki.Core.Parsing;

/// <summary>
/// Whether a series numbers its chapters from 1 again in every volume (or season). Then "chapter 2" alone
/// names several chapters, and the volume has to tell them apart. For every other series the volume must not
/// be asked: sources and release names often disagree on which volume a chapter is in.
/// </summary>
public static class VolumeNumbering
{
    /// <summary>Chapter 1 is in two volumes.</summary>
    public static bool Restarts(IEnumerable<(decimal? Number, int? Volume)> chapters)
    {
        int? seen = null;
        foreach (var (number, volume) in chapters)
        {
            if (number != 1 || volume is not { } v)
            {
                continue;
            }

            if (seen is { } other && other != v)
            {
                return true;
            }

            seen = v;
        }

        return false;
    }

    /// <summary>The same, over a series in several languages: two of them can disagree about the volume of one chapter 1.</summary>
    public static bool Restarts(IEnumerable<(decimal? Number, int? Volume, string Language)> chapters) => chapters
        .Where(c => c is { Number: 1, Volume: not null })
        .GroupBy(c => c.Language)
        .Any(g => Restarts(g.Select(c => (c.Number, c.Volume))));

    /// <summary>
    /// What a chapter sorts by before its number where the numbers start over: its volume. One without a volume is
    /// newer than the volumes, unless its number says it comes before chapter 1. Zero for every other series.
    /// </summary>
    public static int PartOf(decimal? number, int? volume, bool byVolume = true) =>
        !byVolume ? 0 : volume ?? (number < 1 ? int.MinValue : int.MaxValue);

    public static bool SameVolume(int? a, int? b) => a is null || b is null || a == b;
}
