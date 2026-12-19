namespace Maki.Metadata.Embedding;

public static class ReasonShare
{
    public static List<long> Keep(IReadOnlyList<(long Seed, double Contribution)> contributions, double minShare)
    {
        var positive = contributions.Where(c => c.Contribution > 0).ToList();
        var total = positive.Sum(c => c.Contribution);
        return positive
            .Where(c => minShare <= 0 || c.Contribution >= minShare * total)
            .OrderByDescending(c => c.Contribution)
            .ThenBy(c => c.Seed)
            .Select(c => c.Seed)
            .ToList();
    }
}
