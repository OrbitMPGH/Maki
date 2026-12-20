namespace Maki.Core.Images;

public record PageAlignmentResult(List<int?[]> Slots, bool[] Aligned);

public static class PageAlignment {
    public const int MaxShift = 4;
    const int MinOverlap = 3;
    const double ConfidentDistance = 20;
    const double MinImprovement = 4;
    public static PageAlignmentResult Align(IReadOnlyList<IReadOnlyList<ulong?>> panels, int want) {
        var aligned = new bool[panels.Count];
        if (panels.Count == 0 || want <= 0 || panels.All(p => p.Count == 0)) return new PageAlignmentResult([], aligned);
        if (panels.Count == 1) {
            aligned[0] = true;
            return new PageAlignmentResult([.. Enumerable.Range(0, Min(want, panels[0].Count)).Select(r => new int?[] { r })], aligned);
        }
        var reference = PickReference(panels);
        var shifts = new int[panels.Count];
        aligned[reference] = true;
        for (var i = 0; i < panels.Count; i++)
            if (i != reference && BestShift(panels[reference], panels[i]) is { } shift) {
                shifts[i] = shift;
                aligned[i] = true;
            }

        var consensus = Consensus(shifts, aligned, reference);
        for (var i = 0; i < panels.Count; i++)
            if (!aligned[i]) shifts[i] = consensus;
        var slots = BuildSlots(panels, shifts, aligned, reference);

        var judges = Enumerable.Range(0, panels.Count).Where(i => aligned[i]).ToList();
        if (judges.Count >= 2) {
            var agreeing = slots.Where(row => Agrees(panels, row, judges)).ToList();
            if (agreeing.Count > 0) slots = agreeing;
        }
        return new PageAlignmentResult([.. slots.Take(want)], aligned);
    }

    static List<int?[]> BuildSlots(IReadOnlyList<IReadOnlyList<ulong?>> panels, int[] shifts, bool[] aligned, int reference) {
        List<int?[]> slots = [];
        for (var r = 0; r < panels[reference].Count; r++) {
            var row = new int?[panels.Count];
            var usable = true;
            for (var p = 0; p < panels.Count; p++) {
                var index = r + shifts[p];
                var inRange = index >= 0 && index < panels[p].Count;
                if (aligned[p]) {
                    if (!inRange) { usable = false; break; }
                    row[p] = index;
                } else row[p] = inRange ? index : null;
            }
            if (usable) slots.Add(row);
        }
        return slots;
    }

    static int PickReference(IReadOnlyList<IReadOnlyList<ulong?>> panels) {
        var best = 0;
        var bestAgreement = -1;
        for (var candidate = 0; candidate < panels.Count; candidate++) {
            if (panels[candidate].Count == 0) continue;
            var agreement = 0;
            for (var other = 0; other < panels.Count; other++)
                if (other != candidate && BestShift(panels[candidate], panels[other]) is not null) agreement++;
            if (agreement > bestAgreement || (agreement == bestAgreement && panels[candidate].Count > panels[best].Count)) {
                bestAgreement = agreement;
                best = candidate;
            }
        }
        return best;
    }

    static bool Agrees(IReadOnlyList<IReadOnlyList<ulong?>> panels, int?[] row, List<int> judges) {
        double total = 0;
        var pairs = 0;
        for (var a = 0; a < judges.Count; a++)
            for (var b = a + 1; b < judges.Count; b++) {
                if (Hash(panels, judges[a], row) is not { } left || Hash(panels, judges[b], row) is not { } right) continue;
                total += PerceptualHash.Distance(left, right);
                pairs++;
            }
        return pairs == 0 || total / pairs <= ConfidentDistance;
    }

    static ulong? Hash(IReadOnlyList<IReadOnlyList<ulong?>> panels, int panel, int?[] row) =>
        row[panel] is { } index ? panels[panel][index] : null;
    static int Consensus(int[] shifts, bool[] aligned, int reference) {
        var agreed = Enumerable.Range(0, shifts.Length).Where(i => aligned[i] && i != reference).Select(i => shifts[i]).ToList();
        return agreed.Count == 0
            ? 0
            : agreed.GroupBy(s => s).OrderByDescending(g => g.Count()).ThenBy(g => Abs(g.Key)).First().Key;
    }

    static int? BestShift(IReadOnlyList<ulong?> reference, IReadOnlyList<ulong?> other) {
        var best = 0;
        double bestScore = double.MaxValue, zeroScore = double.MaxValue;
        for (var shift = -MaxShift; shift <= MaxShift; shift++) {
            if (Score(reference, other, shift) is not { } score) continue;
            if (shift == 0) zeroScore = score;
            if (score < bestScore || (score == bestScore && Abs(shift) < Abs(best))) {
                bestScore = score;
                best = shift;
            }
        }
        if (bestScore > ConfidentDistance) return null;
        return zeroScore - bestScore >= MinImprovement ? best : 0;
    }

    static double? Score(IReadOnlyList<ulong?> reference, IReadOnlyList<ulong?> other, int shift) {
        double total = 0;
        var overlap = 0;
        for (var r = 0; r < reference.Count; r++) {
            var index = r + shift;
            if (index < 0 || index >= other.Count) continue;
            if (reference[r] is not { } left || other[index] is not { } right) continue;
            total += PerceptualHash.Distance(left, right);
            overlap++;
        }
        return overlap >= MinOverlap ? total / overlap : null;
    }
}
