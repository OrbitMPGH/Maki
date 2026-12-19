namespace Maki.Core.Images;

public record PageAlignmentResult(List<int?[]> Slots, bool[] Aligned);

// Whole-sequence offset search lining up pages across sources despite extra leading credits/covers.
public static class PageAlignment
{
    public const int MaxShift = 4;
    private const int MinOverlap = 3;
    private const double ConfidentDistance = 20;
    private const double MinImprovement = 4;

    public static PageAlignmentResult Align(IReadOnlyList<IReadOnlyList<ulong?>> panels, int want)
    {
        var aligned = new bool[panels.Count];
        if (panels.Count == 0 || want <= 0 || panels.All(p => p.Count == 0))
            return new PageAlignmentResult([], aligned);

        if (panels.Count == 1)
        {
            aligned[0] = true;
            return new PageAlignmentResult(
                [.. Enumerable.Range(0, Math.Min(want, panels[0].Count)).Select(r => new int?[] { r })],
                aligned);
        }

        var reference = PickReference(panels);
        var shifts = new int[panels.Count];
        aligned[reference] = true;

        for (var i = 0; i < panels.Count; i++)
        {
            if (i != reference && BestShift(panels[reference], panels[i]) is { } shift)
            {
                shifts[i] = shift;
                aligned[i] = true;
            }
        }

        // Unmatched panels follow the consensus shift so a reference with extra leading pages stays neutral.
        var consensus = Consensus(shifts, aligned, reference);
        for (var i = 0; i < panels.Count; i++)
            if (!aligned[i]) shifts[i] = consensus;

        var slots = BuildSlots(panels, shifts, aligned, reference);

        // Drop front-matter rows where aligned panels plainly disagree, starting where sources converge.
        var judges = Enumerable.Range(0, panels.Count).Where(i => aligned[i]).ToList();
        if (judges.Count >= 2)
        {
            var agreeing = slots.Where(row => Agrees(panels, row, judges)).ToList();
            if (agreeing.Count > 0) slots = agreeing;
        }

        return new PageAlignmentResult([.. slots.Take(want)], aligned);
    }

    // Aligned panels bound row range; unmatched panels emit null gaps instead of shortening the grid.
    private static List<int?[]> BuildSlots(
        IReadOnlyList<IReadOnlyList<ulong?>> panels, int[] shifts, bool[] aligned, int reference)
    {
        var slots = new List<int?[]>();
        for (var r = 0; r < panels[reference].Count; r++)
        {
            var row = new int?[panels.Count];
            var usable = true;
            for (var p = 0; p < panels.Count; p++)
            {
                var index = r + shifts[p];
                var inRange = index >= 0 && index < panels[p].Count;
                if (aligned[p])
                {
                    if (!inRange) { usable = false; break; }
                    row[p] = index;
                }
                else
                {
                    row[p] = inRange ? index : null;
                }
            }
            if (usable) slots.Add(row);
        }
        return slots;
    }

    // Pick the panel most others align with (ties broken by longest page list).
    private static int PickReference(IReadOnlyList<IReadOnlyList<ulong?>> panels)
    {
        var best = 0;
        var bestAgreement = -1;
        for (var candidate = 0; candidate < panels.Count; candidate++)
        {
            if (panels[candidate].Count == 0) continue;
            var agreement = 0;
            for (var other = 0; other < panels.Count; other++)
                if (other != candidate && BestShift(panels[candidate], panels[other]) is not null) agreement++;

            if (agreement > bestAgreement || (agreement == bestAgreement && panels[candidate].Count > panels[best].Count))
            {
                bestAgreement = agreement;
                best = candidate;
            }
        }
        return best;
    }

    private static bool Agrees(IReadOnlyList<IReadOnlyList<ulong?>> panels, int?[] row, List<int> judges)
    {
        double total = 0;
        var pairs = 0;
        for (var a = 0; a < judges.Count; a++)
        {
            for (var b = a + 1; b < judges.Count; b++)
            {
                if (Hash(panels, judges[a], row) is not { } left || Hash(panels, judges[b], row) is not { } right) continue;
                total += PerceptualHash.Distance(left, right);
                pairs++;
            }
        }
        return pairs == 0 || total / pairs <= ConfidentDistance;
    }

    private static ulong? Hash(IReadOnlyList<IReadOnlyList<ulong?>> panels, int panel, int?[] row) =>
        row[panel] is { } index ? panels[panel][index] : null;

    private static int Consensus(int[] shifts, bool[] aligned, int reference)
    {
        var agreed = Enumerable.Range(0, shifts.Length)
            .Where(i => aligned[i] && i != reference)
            .Select(i => shifts[i])
            .ToList();
        return agreed.Count == 0
            ? 0
            : agreed.GroupBy(s => s).OrderByDescending(g => g.Count()).ThenBy(g => Math.Abs(g.Key)).First().Key;
    }

    // Returns shift where other[r + shift] matches reference[r], 0 if already aligned, or null if unrelated.
    private static int? BestShift(IReadOnlyList<ulong?> reference, IReadOnlyList<ulong?> other)
    {
        var best = 0;
        double bestScore = double.MaxValue, zeroScore = double.MaxValue;
        for (var shift = -MaxShift; shift <= MaxShift; shift++)
        {
            if (Score(reference, other, shift) is not { } score) continue;
            if (shift == 0) zeroScore = score;
            if (score < bestScore || (score == bestScore && Math.Abs(shift) < Math.Abs(best)))
            {
                bestScore = score;
                best = shift;
            }
        }
        if (bestScore > ConfidentDistance) return null;
        return zeroScore - bestScore >= MinImprovement ? best : 0;
    }

    private static double? Score(IReadOnlyList<ulong?> reference, IReadOnlyList<ulong?> other, int shift)
    {
        double total = 0;
        var overlap = 0;
        for (var r = 0; r < reference.Count; r++)
        {
            var index = r + shift;
            if (index < 0 || index >= other.Count) continue;
            if (reference[r] is not { } left || other[index] is not { } right) continue;
            total += PerceptualHash.Distance(left, right);
            overlap++;
        }
        return overlap >= MinOverlap ? total / overlap : null;
    }
}
