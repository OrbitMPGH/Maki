namespace Maki.Metadata.Embedding;

public static class ShelfFame
{
    public static readonly int[] Thresholds = [100, 300, 1_000];

    public static double[] Limits(IEnumerable<(int Rank, double Weight)> shelf, double ratio, double pseudoSeeds)
    {
        var inside = new double[Thresholds.Length];
        var total = 0.0;
        foreach (var (rank, weight) in shelf)
        {
            if (weight <= 0) continue;
            total += weight;
            for (var t = 0; t < Thresholds.Length; t++)
            {
                if (rank > 0 && rank <= Thresholds[t]) inside[t] += weight;
            }
        }

        var limits = new double[Thresholds.Length];
        for (var t = 0; t < limits.Length; t++)
            limits[t] = total + pseudoSeeds <= 0 ? 1 : ratio * (inside[t] + pseudoSeeds) / (total + pseudoSeeds);

        return limits;
    }

    public static List<T> Defer<T>(IReadOnlyList<T> ranked, Func<T, int> rankOf, double[] limits, int take)
    {
        var result = new List<T>(Math.Min(take, ranked.Count));
        var deferred = new List<T>();
        var counts = new int[Thresholds.Length];

        bool Fits(T pick)
        {
            var rank = rankOf(pick);
            if (rank <= 0) return true;
            var slot = result.Count + 1;
            for (var t = 0; t < Thresholds.Length; t++)
            {
                if (rank <= Thresholds[t] && counts[t] + 1 > Math.Ceiling(limits[t] * slot)) return false;
            }

            return true;
        }

        void Place(T pick)
        {
            var rank = rankOf(pick);
            for (var t = 0; t < Thresholds.Length; t++)
            {
                if (rank > 0 && rank <= Thresholds[t]) counts[t]++;
            }

            result.Add(pick);
        }

        void PlaceDeferred()
        {
            for (var i = 0; i < deferred.Count && result.Count < take;)
            {
                if (Fits(deferred[i]))
                {
                    Place(deferred[i]);
                    deferred.RemoveAt(i);
                    i = 0;
                }
                else i++;
            }
        }

        foreach (var pick in ranked)
        {
            PlaceDeferred();
            if (result.Count >= take) break;
            if (Fits(pick)) Place(pick);
            else deferred.Add(pick);
        }

        PlaceDeferred();
        foreach (var pick in deferred)
        {
            if (result.Count >= take) break;
            result.Add(pick);
        }

        return result;
    }
}
