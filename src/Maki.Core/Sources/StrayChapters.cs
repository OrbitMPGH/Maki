namespace Maki.Core.Sources;

/// <summary>
/// Finds chapter numbers a source made up, such as a notice listed as chapter 9000 of a 52-chapter series.
/// The jump is what gives one away, not the distance from the metadata total: totals go stale, so a source
/// that lists 1 to 115 against a total of 13 is right and every chapter of it stays.
/// </summary>
public static class StrayChapters
{
    public const int DefaultLimit = 20;

    /// <summary>
    /// This many whole chapters together past a jump are the source's own numbering (a second season
    /// starting at 201), not strays.
    /// </summary>
    internal const int RunLength = 5;

    /// <param name="numbers">Every number known for the series: the listing's and the stored chapters'.</param>
    /// <param name="total">The series' total chapters. Without one nothing is stray.</param>
    /// <param name="limit">How far past the total, or past the chapter before it, a number may jump. 0 is off.</param>
    public static HashSet<decimal> Find(IEnumerable<decimal?> numbers, int? total, int limit)
    {
        var stray = new HashSet<decimal>();
        if (limit <= 0 || total is not > 0)
        {
            return stray;
        }

        var past = numbers.OfType<decimal>().Where(n => n > total).Distinct().Order().ToList();
        for (int start = 0, end; start < past.Count; start = end)
        {
            end = start + 1;
            while (end < past.Count && past[end] - past[end - 1] <= limit)
            {
                end++;
            }

            var together = past[start..end];
            if (together[0] - total > limit && together.Select(decimal.Floor).Distinct().Count() < RunLength)
            {
                stray.UnionWith(together);
            }
        }

        return stray;
    }
}
