namespace Maki.Core.Komga;

public static class KomgaNumbering {
    public static double[] NumberSorts(IReadOnlyList<decimal?> numbers) {
        var result = new double[numbers.Count];
        double? last = null;
        for (var i = 0; i < numbers.Count; i++) {
            var value = numbers[i] is { } n ? (double)n : (last ?? 0) + 1;
            if (last is { } previous && value < previous) value = previous;
            result[i] = value;
            last = value;
        }
        return result;
    }

    public static double LastContinuousRead(IReadOnlyList<(double NumberSort, bool Read)> books) {
        var last = 0d;
        foreach (var group in books.GroupBy(b => b.NumberSort).OrderBy(g => g.Key)) {
            if (!group.Any(b => b.Read)) break;
            last = group.Key;
        }
        return last;
    }

    public static List<double> NewlyRead(IReadOnlyList<(double NumberSort, bool Read)> books, double upTo) =>
        books.GroupBy(b => b.NumberSort).Where(g => g.Key <= upTo && !g.Any(b => b.Read)).Select(g => g.Key).Order()
            .ToList();
}
