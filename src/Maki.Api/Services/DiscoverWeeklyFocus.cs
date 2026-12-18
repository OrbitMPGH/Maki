namespace Maki.Api.Services;

/// <summary>One of the reader's eligible titles, as the focus planner sees it.</summary>
/// <param name="Weight">Its effective seed weight; higher is a stronger positive signal.</param>
/// <param name="CoreTags">Non-spoiler core story tags, as <see cref="SideInterestRailService.CoreStoryTags"/> reads them.</param>
public sealed record WeeklyFocusSeed(long Id, double Weight, IReadOnlyList<string> CoreTags);

/// <summary>An earlier week's focus, read back from its issue.</summary>
public sealed record WeeklyFocusHistory(DateOnly Week, string? Focus, IReadOnlyList<long> Seeds);

/// <summary>A focus for one query: an interest (a story tag, or null for favourites) and up to four seeds.</summary>
public sealed record WeeklyFocus(string? Term, IReadOnlyList<long> Seeds);

/// <summary>
/// Picks the week's interest and its group of seeds. An interest is a core story tag at least two of
/// the reader's titles share, the same evidence <see cref="SideInterestRailService"/> names rows by,
/// without its minority ceiling, since a weekly focus may as well be a main interest. The interest used
/// least recently goes first, ties broken by positive support; within it, the seeds used least
/// recently, so groups rotate. A shelf with no shared interest rotates its favourites.
/// </summary>
public static class DiscoverWeeklyFocus
{
    /// <summary>Seeds per focused query. The probe passed on every shelf with groups of four.</summary>
    public const int GroupSize = 4;

    /// <summary>A tag on more than this share of a shelf describes the shelf, not an interest in it.</summary>
    private const double MaxShare = 0.8;

    /// <summary>
    /// The primary focus and, where the shelf has one, an alternate for a week the primary falls short.
    /// Empty only when there are no seeds at all.
    /// </summary>
    public static IReadOnlyList<WeeklyFocus> Plan(
        int userId, DateOnly week, IReadOnlyList<WeeklyFocusSeed> seeds, IReadOnlyList<WeeklyFocusHistory> history)
    {
        var shelf = seeds.DistinctBy(s => s.Id).ToList();
        if (shelf.Count == 0)
        {
            return [];
        }

        var lastFocus = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
        var lastSeed = new Dictionary<long, DateOnly>();
        foreach (var h in history.OrderBy(h => h.Week))
        {
            lastFocus[h.Focus ?? string.Empty] = h.Week;
            foreach (var id in h.Seeds)
            {
                lastSeed[id] = h.Week;
            }
        }

        var interests = Interests(shelf)
            .OrderBy(i => lastFocus.TryGetValue(i.Term, out var w) ? w.DayNumber : int.MinValue)
            .ThenByDescending(i => i.Seeds.Sum(s => s.Weight))
            .ThenBy(i => DiscoverWeeklySelector.TieBreak(userId, week, i.Term))
            .ToList();

        List<long> Group(IEnumerable<WeeklyFocusSeed> members, IReadOnlySet<long>? avoid = null) =>
            members
                .Where(s => avoid is null || !avoid.Contains(s.Id))
                .OrderBy(s => lastSeed.TryGetValue(s.Id, out var w) ? w.DayNumber : int.MinValue)
                .ThenByDescending(s => s.Weight)
                .ThenBy(s => DiscoverWeeklySelector.TieBreak(userId, week, s.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                .Take(GroupSize)
                .Select(s => s.Id)
                .ToList();

        var plan = new List<WeeklyFocus>();
        if (interests.Count == 0)
        {
            var first = Group(shelf);
            plan.Add(new WeeklyFocus(null, first));
            var rest = Group(shelf, first.ToHashSet());
            if (rest.Count > 0)
            {
                plan.Add(new WeeklyFocus(null, rest));
            }

            return plan;
        }

        plan.Add(new WeeklyFocus(interests[0].Term, Group(interests[0].Seeds)));
        if (interests.Count > 1)
        {
            plan.Add(new WeeklyFocus(interests[1].Term, Group(interests[1].Seeds)));
        }
        else
        {
            // A narrow shelf: rotate its favourites within the one interest, then the rest of the shelf.
            var used = plan[0].Seeds.ToHashSet();
            var rest = Group(interests[0].Seeds, used);
            plan.Add(rest.Count > 0 ? new WeeklyFocus(interests[0].Term, rest) : new WeeklyFocus(null, Group(shelf, used)));
            if (plan[^1].Seeds.Count == 0)
            {
                plan.RemoveAt(plan.Count - 1);
            }
        }

        return plan;
    }

    private sealed record Interest(string Term, IReadOnlyList<WeeklyFocusSeed> Seeds);

    private static List<Interest> Interests(IReadOnlyList<WeeklyFocusSeed> shelf)
    {
        var ceiling = shelf.Count >= 5 ? shelf.Count * MaxShare : double.MaxValue;
        var candidates = shelf
            .SelectMany(s => s.CoreTags.Select(t => (Tag: t.Trim(), Seed: s)))
            .Where(x => x.Tag.Length > 0)
            .GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Interest(g.First().Tag, g.Select(x => x.Seed).DistinctBy(s => s.Id).ToList()))
            .Where(i => i.Seeds.Count >= 2 && i.Seeds.Count <= ceiling)
            .OrderByDescending(i => i.Seeds.Sum(s => s.Weight))
            .ThenBy(i => i.Term, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Two tags that mostly name the same titles are one interest; keep the better supported.
        var selected = new List<Interest>();
        foreach (var candidate in candidates)
        {
            var ids = candidate.Seeds.Select(s => s.Id).ToHashSet();
            if (selected.Any(t => t.Seeds.Count(s => ids.Contains(s.Id))
                >= Math.Min(t.Seeds.Count, candidate.Seeds.Count) * 0.5))
            {
                continue;
            }

            selected.Add(candidate);
        }

        return selected;
    }
}
