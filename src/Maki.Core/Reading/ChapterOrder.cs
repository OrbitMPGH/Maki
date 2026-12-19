namespace Maki.Core.Reading;

/// <summary>Orders chapters by number (one-shots last), placing volume-level Ch. 0 entries at their own volume's start.</summary>
public static class ChapterOrder
{
    public static List<T> Sort<T>(
        IEnumerable<T> chapters, Func<T, decimal?> number, Func<T, int?> volume, Func<T, int> id)
    {
        var list = chapters as IReadOnlyCollection<T> ?? chapters.ToList();
        var numbered = list.Where(c => number(c) > 0).ToList();
        var volumeStart = numbered
            .Where(c => volume(c) is not null)
            .GroupBy(c => volume(c)!.Value)
            .ToDictionary(g => g.Key, g => (Start: g.Min(c => number(c)!.Value), End: g.Max(c => number(c)!.Value)));

        // Returns (sort key, tie-break side: -1 before / 0 on / 1 after a chapter with the same key).
        (decimal Key, int Side) Position(T c)
        {
            var n = number(c)!.Value;
            if (n != 0) return (n, 0);
            if (volume(c) is not { } v || v <= 1) return (0, -1);
            if (volumeStart.TryGetValue(v, out var own)) return (own.Start, -1);

            var below = volumeStart.Keys.Where(k => k < v).DefaultIfEmpty(0).Max();
            var above = volumeStart.Keys.Where(k => k > v).DefaultIfEmpty(0).Min();
            if (above > 0)
            {
                var (fromVolume, fromNumber) = below > 0 ? (below, volumeStart[below].Start) : (1, 0m);
                var to = volumeStart[above].Start;
                return (fromNumber + (to - fromNumber) * (v - fromVolume) / (above - fromVolume), -1);
            }

            if (below > 0) return (volumeStart[below].End, 1);
            return numbered.Count > 0 ? (numbered.Max(x => number(x)!.Value), 1) : (0, -1);
        }

        return list
            .OrderBy(c => number(c) is null ? 1 : 0)
            .ThenBy(c => number(c) is null ? 0 : Position(c).Key)
            .ThenBy(c => number(c) is null ? 0 : Position(c).Side)
            .ThenBy(c => volume(c))
            .ThenBy(id)
            .ToList();
    }
}
