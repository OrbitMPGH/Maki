using Maki.Core.Entities;
using Maki.Metadata.MangaBaka;

namespace Maki.Api.Services;

/// <summary>Why a weekly pick was chosen, as stored: a key, an optional tag and the reader's titles it can name.</summary>
public static class WeeklyReasons
{
    /// <summary>Close in feel to one of the reader's titles.</summary>
    public const string Feel = "feel";

    /// <summary>Readers who finished one of the reader's titles finished this too.</summary>
    public const string CoRead = "coread";

    /// <summary>Shares the week's theme (a story tag) with the reader's titles.</summary>
    public const string Theme = "theme";

    /// <summary>Readers with a similar shelf read it, without a single title to name.</summary>
    public const string Readers = "readers";

    /// <summary>The safe fallback: close to the reader's shelf as a whole.</summary>
    public const string Shelf = "shelf";
}

/// <summary>One chosen pick before it is stored.</summary>
public sealed record WeeklySelection(
    RankedRecommendationPick Pick,
    WeeklyPickSource Source,
    string ReasonKey,
    string? ReasonTerm,
    IReadOnlyList<long> SupportingIds);

/// <summary>What the selector needs from one generation: the two rankings and everything ruled out.</summary>
/// <param name="Shelf">The whole-shelf ranking under the reader's saved defaults, suppressions applied, in display order.</param>
/// <param name="ShelfRelated">The relation cards shown beside the first page, with their franchises where known.</param>
/// <param name="Focus">The focused ranking for this week's group of seeds.</param>
/// <param name="FocusSeeds">The group of seeds the focused ranking used, best first.</param>
/// <param name="FocusTerm">The interest the group came from, or null for the reader's favourites.</param>
/// <param name="Excluded">Works never to offer: earlier weekly picks and their editions, owned, shortlisted, known, recently seen.</param>
/// <param name="ExcludedFranchises">Franchises picked in the last 52 weeks.</param>
/// <param name="VisibleShelf">
/// The ranking the reader's Recommended tab actually shows, when <paramref name="Shelf"/> differs from
/// it (saved seeds the weekly selection may not use). Its first page and top 200 are what is avoided.
/// </param>
public sealed record WeeklySelectorInput(
    IReadOnlyList<RankedRecommendationPick> Shelf,
    IReadOnlyList<(long Id, int? Franchise)> ShelfRelated,
    IReadOnlyList<RankedRecommendationPick> Focus,
    IReadOnlyList<long> FocusSeeds,
    string? FocusTerm,
    IReadOnlySet<long> Excluded,
    IReadOnlySet<int> ExcludedFranchises,
    IReadOnlyList<RankedRecommendationPick>? VisibleShelf = null);

/// <summary>
/// Chooses a week's picks from two rankings of the same engine: the whole shelf and a focused group
/// of seeds. Two focused picks from outside the whole-shelf top <see cref="ReferenceSize"/>, two
/// strong matches from below the ordinary first page, and one adjacent pick with its own evidence,
/// alternating the two sources. Which focused titles go first follows the reader's own ranking. Nothing
/// here reads the catalogue: the caller supplies the rankings and a closeness test, which keeps the rules
/// testable and the selection offline-replayable.
/// </summary>
public static class DiscoverWeeklySelector
{
    /// <summary>Bump when the rules change, so issues written by different rules can be told apart.</summary>
    public const int Version = 2;

    /// <summary>The most picks in one week.</summary>
    public const int Target = 5;

    /// <summary>The ordinary Recommended first page, whose cards are never repeated as weekly picks.</summary>
    public const int FirstPage = 40;

    /// <summary>The whole-shelf reference set the focused picks try to stay out of.</summary>
    public const int ReferenceSize = 200;

    /// <summary>How deep into each ranking a first pass looks.</summary>
    public const int Depth = 160;

    /// <summary>
    /// How many of the focused ranking's best titles take the reader's own order. 40 finds fewer starts and
    /// may bring more titles everybody knows, 120 takes a quarter of the picks from far down the focus
    /// (<c>distribution/history/v28-weekly-own-order.md</c>).
    /// </summary>
    public const int OwnOrderHead = 80;

    /// <summary>How deep a second pass, with another group of seeds, may look when the first fell short.</summary>
    public const int ShortageDepth = 200;

    private enum Slot { FocusOutside, ShelfBelow, Wildcard }

    private static readonly Slot[] Plan =
        [Slot.FocusOutside, Slot.ShelfBelow, Slot.FocusOutside, Slot.ShelfBelow, Slot.Wildcard];

    /// <summary>
    /// Fills up to <see cref="Target"/> picks, continuing <paramref name="chosen"/> (a first pass's
    /// picks when this is the shortage pass). <paramref name="tooClose"/> answers whether two works
    /// share a premise or a creator closely enough that one week should not hold both.
    /// </summary>
    public static List<WeeklySelection> Select(
        WeeklySelectorInput input,
        Func<long, long, bool> tooClose,
        int depth = Depth,
        IReadOnlyList<WeeklySelection>? chosen = null)
    {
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
            !blocked.Contains(c.SeriesId)
            && (c.FranchiseId is not int f || !blockedFranchises.Contains(f))
            && picks.All(p => p.Pick.SeriesId != c.SeriesId
                && (c.FranchiseId is null || p.Pick.FranchiseId != c.FranchiseId)
                && !tooClose(p.Pick.SeriesId, c.SeriesId));

        var focus = InOwnOrder(input, reference, depth);
        // Below the first page the reader sees: the shelf ranking with that page taken out.
        var below = input.Shelf.Take(Math.Max(depth, ReferenceSize))
            .Where(p => !blocked.Contains(p.SeriesId))
            .ToList();

        WeeklySelection? FromFocus(bool outsideOnly, bool needEvidence)
        {
            foreach (var c in focus)
            {
                if ((outsideOnly && reference.Contains(c.SeriesId)) || !Eligible(c))
                {
                    continue;
                }

                var reason = ReasonFor(c, input.FocusSeeds, input.FocusTerm);
                if (needEvidence && !HasEvidence(reason))
                {
                    continue;
                }

                var source = needEvidence ? WeeklyPickSource.Wildcard
                    : reference.Contains(c.SeriesId) ? WeeklyPickSource.FocusInside
                    : WeeklyPickSource.FocusOutside;
                return new WeeklySelection(c, source, reason.Key, reason.Term, reason.Ids);
            }

            return null;
        }

        WeeklySelection? FromShelf(bool needEvidence)
        {
            foreach (var c in below)
            {
                if (!Eligible(c))
                {
                    continue;
                }

                var reason = ReasonFor(c, [], null);
                if (needEvidence && !HasEvidence(reason))
                {
                    continue;
                }

                return new WeeklySelection(
                    c, needEvidence ? WeeklyPickSource.Wildcard : WeeklyPickSource.ShelfBelow,
                    reason.Key, reason.Term, reason.Ids);
            }

            return null;
        }

        // A pass continuing earlier picks starts its plan where they stopped, so the alternation holds.
        for (var slot = picks.Count; slot < Plan.Length && picks.Count < Target; slot++)
        {
            var next = Plan[slot] switch
            {
                // The outside-200 target is soft: a weak focus falls back inside the reference set
                // (still never on the first page) before it hands the slot to the other ranking.
                Slot.FocusOutside => FromFocus(outsideOnly: true, needEvidence: false)
                    ?? FromFocus(outsideOnly: false, needEvidence: false)
                    ?? FromShelf(needEvidence: false),
                Slot.ShelfBelow => FromShelf(needEvidence: false)
                    ?? FromFocus(outsideOnly: false, needEvidence: false),
                _ => FromFocus(outsideOnly: true, needEvidence: true)
                    ?? FromFocus(outsideOnly: false, needEvidence: true)
                    ?? FromShelf(needEvidence: true),
            };
            if (next is not null)
            {
                picks.Add(next);
            }
        }

        return picks;
    }

    /// <summary>
    /// The focused ranking with its best titles from outside <paramref name="reference"/> first, sorted by where
    /// the whole shelf ranks them. A place that held a title with the week's theme still holds one, because the
    /// week names that theme.
    /// </summary>
    private static List<RankedRecommendationPick> InOwnOrder(
        WeeklySelectorInput input, IReadOnlySet<long> reference, int depth)
    {
        bool OnTheme(RankedRecommendationPick p) =>
            input.FocusTerm is { } term && p.CandidateTags.Contains(term, StringComparer.OrdinalIgnoreCase);

        var focus = input.Focus.Take(depth).ToList();
        var head = focus.Take(OwnOrderHead).Where(p => !reference.Contains(p.SeriesId)).ToList();
        var places = new Dictionary<long, int>(input.Shelf.Count);
        foreach (var pick in input.Shelf)
        {
            places.TryAdd(pick.SeriesId, places.Count);
        }

        // OrderBy is stable, so titles the shelf does not rank keep the focus's order, after the ones it does.
        var sorted = head.OrderBy(p => places.GetValueOrDefault(p.SeriesId, int.MaxValue)).ToLookup(OnTheme);
        var (themed, others) = (new Queue<RankedRecommendationPick>(sorted[true]), new Queue<RankedRecommendationPick>(sorted[false]));
        var ordered = head.Select(p => (OnTheme(p) ? themed : others).Dequeue()).ToList();
        return [.. ordered, .. focus.ExceptBy(head.Select(p => p.SeriesId), p => p.SeriesId)];
    }

    /// <summary>The strongest reason a pick has, naming the reader's own titles where it can.</summary>
    internal static (string Key, string? Term, IReadOnlyList<long> Ids) ReasonFor(
        RankedRecommendationPick pick, IReadOnlyList<long> focusSeeds, string? focusTerm)
    {
        if (pick.FeelSeedIds is { Count: > 0 } feel)
        {
            return (WeeklyReasons.Feel, null, feel.Take(3).ToList());
        }

        if (pick.CoReadSeedIds is { Count: > 0 } coRead)
        {
            return (WeeklyReasons.CoRead, null, coRead.Take(3).ToList());
        }

        if (focusTerm is not null && focusSeeds.Count > 0
            && pick.CandidateTags.Contains(focusTerm, StringComparer.OrdinalIgnoreCase))
        {
            return (WeeklyReasons.Theme, focusTerm, focusSeeds.Take(3).ToList());
        }

        if (pick.TasteMatch || pick.CoRecommended || pick.CoRead)
        {
            return (WeeklyReasons.Readers, null, focusSeeds.Take(3).ToList());
        }

        return (WeeklyReasons.Shelf, null, []);
    }

    private static bool HasEvidence((string Key, string? Term, IReadOnlyList<long> Ids) reason) =>
        reason.Key is WeeklyReasons.Feel or WeeklyReasons.CoRead or WeeklyReasons.Theme;

    /// <summary>
    /// A stable number for one reader's week, so ties (between interests, between seed groups) break the
    /// same way on every run and on every instance.
    /// </summary>
    public static int TieBreak(int userId, DateOnly week, string key)
    {
        unchecked
        {
            var hash = (int)2166136261;
            foreach (var c in $"{userId}|{week.DayNumber}|{key}")
            {
                hash = (hash ^ c) * 16777619;
            }

            return hash & int.MaxValue;
        }
    }
}
