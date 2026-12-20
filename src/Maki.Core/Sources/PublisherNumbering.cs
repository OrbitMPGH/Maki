namespace Maki.Core.Sources;

public static class PublisherNumbering {
    public static string? Format(IReadOnlyCollection<decimal>? numbers) =>
        numbers is { Count: > 0 }
            ? string.Join(';', numbers.Distinct().Order().Select(n => n.ToString("0.####", Inv)))
            : null;
    public static IReadOnlyList<decimal> Parse(string? stored) =>
        Empty(stored)
            ? []
            : [.. stored.Split(';', RemoveEmptyEntries | TrimEntries)
                .Select(s => decimal.TryParse(s, Number, Inv, out var n) ? n : (decimal?)null)
                .OfType<decimal>()];
}
