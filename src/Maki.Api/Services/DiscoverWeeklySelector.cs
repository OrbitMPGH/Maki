namespace Maki.Api.Services;

public static class WeeklyReasons {
    public const string Feel = "feel";
    public const string CoRead = "coread";
    public const string Theme = "theme";
    public const string Readers = "readers";
    public const string Shelf = "shelf";
}

public sealed record WeeklySelection(
    RankedRecommendationPick Pick, WeeklyPickSource Source, string ReasonKey, string? ReasonTerm,
    IReadOnlyList<long> SupportingIds);

public sealed record WeeklySelectorInput(
    IReadOnlyList<RankedRecommendationPick> Shelf, IReadOnlyList<(long Id, int? Franchise)> ShelfRelated,
    IReadOnlyList<RankedRecommendationPick> Focus, IReadOnlyList<long> FocusSeeds, string? FocusTerm, IReadOnlySet<long> Excluded,
    IReadOnlySet<int> ExcludedFranchises, IReadOnlyList<RankedRecommendationPick>? VisibleShelf = null);

public static class DiscoverWeeklySelector {
    public const int Version = 1;
    public const int Target = 5;
    public const int FirstPage = 40;
    public const int ReferenceSize = 200;
    public const int Depth = 160;
    public const int ShortageDepth = 200;
    private enum Slot { FocusOutside, ShelfBelow, Wildcard }
    private static readonly Slot[] Plan = [Slot.FocusOutside, Slot.ShelfBelow, Slot.FocusOutside, Slot.ShelfBelow, Slot.Wildcard];
    public static List<WeeklySelection> Select(
        WeeklySelectorInput input, Func<long, long, bool> tooClose, int depth = Depth,
        IReadOnlyList<WeeklySelection>? chosen = null) {
        var picks = new List<WeeklySelection>(chosen ?? []);
        var visible = input.VisibleShelf ?? input.Shelf;
        var firstPage = visible.Take(FirstPage).ToList();
        var reference = visible.Take(ReferenceSize).Select(p => p.SeriesId).ToHashSet();
        var blocked = new HashSet<long>(input.Excluded);
        blocked.UnionWith(firstPage.Select(p => p.SeriesId));
        blocked.UnionWith(input.ShelfRelated.Select(r => r.Id));
        var blockedFranchises = new HashSet<int>(input.ExcludedFranchises);
        blockedFranchises.UnionWith(firstPage.Select(p => p.FranchiseId).OfType<int>());
        blockedFranchises.UnionWith(input.ShelfRelated.Select(r => r.Franchise).OfType<int>());
        bool Eligible(RankedRecommendationPick c) =>
            !blocked.Contains(c.SeriesId) && (c.FranchiseId is not int f || !blockedFranchises.Contains(f))
            && picks.All(p => p.Pick.SeriesId != c.SeriesId && (c.FranchiseId is null || p.Pick.FranchiseId != c.FranchiseId)
                && !tooClose(p.Pick.SeriesId, c.SeriesId));
        var focus = input.Focus.Take(depth).ToList();
        // Below the first page the reader sees: the shelf ranking with that page taken out.
        var below = input.Shelf.Take(Math.Max(depth, ReferenceSize)).Where(p => !blocked.Contains(p.SeriesId)).ToList();
        WeeklySelection? FromFocus(bool outsideOnly, bool needEvidence) {
            foreach (var c in focus) {
                if ((outsideOnly && reference.Contains(c.SeriesId)) || !Eligible(c)) continue;
                var reason = ReasonFor(c, input.FocusSeeds, input.FocusTerm);
                if (needEvidence && !HasEvidence(reason)) continue;
                var source = needEvidence ? WeeklyPickSource.Wildcard
                    : reference.Contains(c.SeriesId) ? WeeklyPickSource.FocusInside : WeeklyPickSource.FocusOutside;
                return new WeeklySelection(c, source, reason.Key, reason.Term, reason.Ids);
            }
            return null;
        }
        WeeklySelection? FromShelf(bool needEvidence) {
            foreach (var c in below) {
                if (!Eligible(c)) continue;
                var reason = ReasonFor(c, [], null);
                if (needEvidence && !HasEvidence(reason)) continue;
                return new WeeklySelection(
                    c, needEvidence ? WeeklyPickSource.Wildcard : WeeklyPickSource.ShelfBelow, reason.Key, reason.Term, reason.Ids);
            }
            return null;
        }
        // A pass continuing earlier picks starts its plan where they stopped, so the alternation holds.
        for (var slot = picks.Count; slot < Plan.Length && picks.Count < Target; slot++) {
            var next = Plan[slot] switch {
                // The outside-200 target is soft: a weak focus falls back inside the reference set
                // (still never on the first page) before it hands the slot to the other ranking.
                Slot.FocusOutside => FromFocus(outsideOnly: true, needEvidence: false)
                    ?? FromFocus(outsideOnly: false, needEvidence: false) ?? FromShelf(needEvidence: false),
                Slot.ShelfBelow => FromShelf(needEvidence: false) ?? FromFocus(outsideOnly: false, needEvidence: false),
                _ => FromFocus(outsideOnly: true, needEvidence: true)
                    ?? FromFocus(outsideOnly: false, needEvidence: true) ?? FromShelf(needEvidence: true),
            };
            if (next is not null) picks.Add(next);
        }
        return picks;
    }

    internal static (string Key, string? Term, IReadOnlyList<long> Ids) ReasonFor(RankedRecommendationPick pick, IReadOnlyList<long> focusSeeds, string? focusTerm) {
        if (pick.FeelSeedIds is { Count: > 0 } feel) return (WeeklyReasons.Feel, null, feel.Take(3).ToList());
        if (pick.CoReadSeedIds is { Count: > 0 } coRead) return (WeeklyReasons.CoRead, null, coRead.Take(3).ToList());
        if (focusTerm is not null && focusSeeds.Count > 0
            && pick.CandidateTags.Contains(focusTerm, StringComparer.OrdinalIgnoreCase))
            return (WeeklyReasons.Theme, focusTerm, focusSeeds.Take(3).ToList());
        if (pick.TasteMatch || pick.CoRecommended || pick.CoRead)
            return (WeeklyReasons.Readers, null, focusSeeds.Take(3).ToList());
        return (WeeklyReasons.Shelf, null, []);
    }

    private static bool HasEvidence((string Key, string? Term, IReadOnlyList<long> Ids) reason) =>
        reason.Key is WeeklyReasons.Feel or WeeklyReasons.CoRead or WeeklyReasons.Theme;
    public static int TieBreak(int userId, DateOnly week, string key) {
        unchecked {
            var hash = (int)2166136261;
            foreach (var c in $"{userId}|{week.DayNumber}|{key}") hash = (hash ^ c) * 16777619;
            return hash & int.MaxValue;
        }
    }
}
