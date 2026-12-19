namespace Maki.Core.Sources;

public static class PublisherNumbering
{
    public static string? Format(IReadOnlyCollection<decimal>? numbers) =>
        numbers is { Count: > 0 }
            ? string.Join(';', numbers.Distinct().Order().Select(n => n.ToString("0.####", CultureInfo.InvariantCulture)))
            : null;

    public static IReadOnlyList<decimal> Parse(string? stored) =>
        string.IsNullOrEmpty(stored)
            ? []
            : [.. stored.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : (decimal?)null)
                .OfType<decimal>()];
}
