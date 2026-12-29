namespace Maki.Metadata.MangaBaka;

/// <summary>One work of a story as the dump links it, its ids already resolved to canonical rows.</summary>
public sealed record StoryWork(
    long Id, int? Year, IReadOnlyList<long> Prequels, IReadOnlyList<long> Sequels,
    IReadOnlyList<long> MainStories, IReadOnlyList<long> SideStories, IReadOnlyList<long> SpinOffs);

/// <summary>A place in the story, seen from the series it was asked for.</summary>
/// <param name="Relation">One of the constants of <see cref="StoryOrder"/>, worded as <c>RelationKind</c> is.</param>
public sealed record StoryPlace(long Id, string Relation);

/// <summary>
/// Puts a series' story in reading order: the works its prequel, sequel and main story links join,
/// then its own side stories and spin-offs by year.
/// </summary>
public static class StoryOrder
{
    public const string Prequel = "Prequel";
    public const string Sequel = "Sequel";
    public const string MainStory = "Main story";
    public const string SideStory = "Side story";
    public const string SpinOff = "Spin-off";

    /// <summary>How many prequel or sequel links the story is followed away from the series.</summary>
    public const int MaxSteps = 6;

    /// <summary>What is followed next from a work reached as <paramref name="relation"/>, with the relation it gives them.</summary>
    public static IEnumerable<(long Id, string Relation)> Next(StoryWork work, string? relation)
    {
        // Beyond the main story everything is the main story too: seen from a side story, its sequel is no sequel.
        foreach (var id in work.Prequels)
        {
            yield return (id, relation ?? Prequel);
        }

        foreach (var id in work.Sequels)
        {
            yield return (id, relation ?? Sequel);
        }

        if (relation is null)
        {
            foreach (var id in work.MainStories)
            {
                yield return (id, MainStory);
            }
        }
    }

    /// <param name="chain">The works reached through <see cref="Next"/>, with the series itself.</param>
    public static IReadOnlyList<StoryPlace> Arrange(
        long self, IReadOnlyDictionary<long, StoryWork> works, IReadOnlyDictionary<long, string> chain)
    {
        var own = works[self];
        var extras = own.SideStories.Select(id => (Id: id, Relation: SideStory))
            .Concat(own.SpinOffs.Select(id => (Id: id, Relation: SpinOff)))
            .Where(x => x.Id != self && !chain.ContainsKey(x.Id) && works.ContainsKey(x.Id))
            .DistinctBy(x => x.Id)
            .ToList();

        // A side story joined to nothing but its main story stands with the side stories, not inside the chain.
        var ids = chain.Keys.Append(self).Where(works.ContainsKey).Distinct().ToList();
        var before = Before(ids, works);
        var apart = own.MainStories.Any(chain.ContainsKey) && before[self].Count == 0 && before.Values.All(b => !b.Contains(self));
        if (apart)
        {
            ids.Remove(self);
        }

        var ordered = Sort(ids, before, works);
        var selfAt = ordered.IndexOf(self);
        var places = ordered
            .Select((id, i) => new StoryPlace(id, id == self
                ? OwnPart(ordered[..i], own, works)
                : Seen(chain[id], i, selfAt)))
            .ToList();
        if (apart)
        {
            extras.Add((self, own.MainStories.Any(m => works.TryGetValue(m, out var main) && main.SpinOffs.Contains(self))
                ? SpinOff
                : SideStory));
        }

        places.AddRange(extras
            .OrderBy(x => works[x.Id].Year ?? int.MaxValue).ThenBy(x => x.Id)
            .Select(x => new StoryPlace(x.Id, x.Relation)));
        return places;
    }

    /// <summary>A prequel's other sequel can end up on either side, so the place decides, not the way it was reached.</summary>
    private static string Seen(string relation, int at, int selfAt) =>
        relation == MainStory || selfAt < 0 ? relation : at < selfAt ? Prequel : Sequel;

    /// <summary>A prequel drawn years after the series leaves the series the main story; one that came out first makes it a sequel.</summary>
    private static string OwnPart(IEnumerable<long> earlier, StoryWork own, IReadOnlyDictionary<long, StoryWork> works) =>
        own.Year is { } year && earlier.Any(id => works[id].Year < year) ? Sequel : MainStory;

    /// <summary>Which works come directly before each. A pair that each claim to come first is left to its years.</summary>
    private static Dictionary<long, HashSet<long>> Before(List<long> ids, IReadOnlyDictionary<long, StoryWork> works)
    {
        var before = ids.ToDictionary(id => id, _ => new HashSet<long>());
        foreach (var id in ids)
        {
            foreach (var prequel in works[id].Prequels.Where(p => p != id && before.ContainsKey(p)))
            {
                before[id].Add(prequel);
            }

            foreach (var sequel in works[id].Sequels.Where(s => s != id && before.ContainsKey(s)))
            {
                before[sequel].Add(id);
            }
        }

        foreach (var id in ids)
        {
            foreach (var other in before[id].Where(o => before[o].Contains(id)).ToList())
            {
                before[id].Remove(other);
                before[other].Remove(id);
            }
        }

        return before;
    }

    private static List<long> Sort(
        List<long> ids, Dictionary<long, HashSet<long>> before, IReadOnlyDictionary<long, StoryWork> works)
    {
        var left = ids.ToHashSet();
        var ordered = new List<long>(ids.Count);
        while (left.Count > 0)
        {
            // Nothing is free in a circle: the oldest of what is left opens it.
            var free = left.Where(id => !before[id].Overlaps(left)).ToList();
            var next = (free.Count > 0 ? free : [.. left])
                .OrderBy(id => works[id].Year ?? int.MaxValue).ThenBy(id => id)
                .First();
            ordered.Add(next);
            left.Remove(next);
        }

        return ordered;
    }
}

/// <summary>One place of <see cref="MangaBakaLocalStore.GetStoryAsync"/>.</summary>
/// <param name="Ids">Every MangaBaka id met for this work: its own and those merged into it.</param>
/// <param name="Here">The series the story was asked for.</param>
/// <param name="Pick">Null for a work that may not be offered: a novel, one that is gone, or one above the caller's rating.</param>
public sealed record MangaBakaStoryItem(
    IReadOnlyList<long> Ids, string Relation, bool Here, MangaBakaRecommendation? Pick);
