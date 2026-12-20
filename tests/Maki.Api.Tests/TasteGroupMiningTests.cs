namespace Maki.Api.Tests;
public class TasteGroupMiningTests {
    private static TasteGroupMining.Facet Facet(int key, double share) => new(key, Math.Log(1 / share));
    private const int Romance = 1;
    private const int Comedy = 2;
    private const int FakeRelationship = 3;
    private const int Monsters = 4;
    private const int Skills = 5;
    private const int Classmates = 6;
    private static IReadOnlyList<TasteGroupMining.Facet> Work(params (int Key, double Share)[] facets) => [.. facets.Select(f => Facet(f.Key, f.Share))];
    private static List<IReadOnlyList<TasteGroupMining.Facet>> RomanceLibrary() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 5; i++) { works.Add(Work((Romance, 0.3), (FakeRelationship, 0.004))); }
        for (var i = 0; i < 7; i++) { works.Add(Work((Romance, 0.3))); }
        return works;
    }
    [Fact] public void Prefers_the_specific_habit_over_the_broad_one() { var groups = TasteGroupMining.Mine(RomanceLibrary()); Equal([FakeRelationship], groups[0].Keys); Equal(5, groups[0].Members.Count); }
    [Fact] public void A_facet_on_most_of_the_library_cannot_be_a_group_on_its_own() { var groups = TasteGroupMining.Mine(RomanceLibrary()); DoesNotContain(groups, g => g.Keys.Count == 1 && g.Keys[0] == Romance); }
    private static IEnumerable<IReadOnlyList<TasteGroupMining.Facet>> Filler(int count) => Enumerable.Range(0, count).Select(i => Work((900 + i, 0.001)));
    [Fact] public void Names_a_pair_of_broad_facets_that_travel_together() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 6; i++) { works.Add(Work((Romance, 0.3), (Comedy, 0.3))); }
        for (var i = 0; i < 6; i++) { works.Add(Work((Monsters, 0.2), (Skills, 0.2))); }
        works.AddRange(Filler(4));
        var groups = TasteGroupMining.Mine(works);
        Contains(groups, g => g.Keys.SequenceEqual([Romance, Comedy]));
        Contains(groups, g => g.Keys.SequenceEqual([Monsters, Skills]));
    }
    [Fact] public void Groups_overlap_rather_than_partition() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 4; i++) { works.Add(Work((Romance, 0.3), (Comedy, 0.3), (FakeRelationship, 0.004))); }
        for (var i = 0; i < 5; i++) { works.Add(Work((Romance, 0.3), (Comedy, 0.3), (Monsters, 0.02))); }
        for (var i = 0; i < 6; i++) { works.Add(Work((Monsters, 0.02), (Skills, 0.02))); }
        works.AddRange(Filler(6));
        var groups = TasteGroupMining.Mine(works);
        var fake = groups.Single(g => g.Keys.SequenceEqual([FakeRelationship]));
        var romcom = groups.Single(g => g.Keys.SequenceEqual([Romance, Comedy]));
        Equal(4, fake.Members.Count);
        Equal(9, romcom.Members.Count);
        All(fake.Members, m => Contains(m, romcom.Members));
    }
    [Fact] public void A_pair_that_narrows_nothing_loses_to_the_facet_it_is_made_of() { var groups = TasteGroupMining.Mine(RomanceLibrary()); DoesNotContain(groups, g => g.Keys.Count == 2); }
    [Fact] public void A_group_cannot_be_most_of_the_library() {
        var works = Enumerable.Range(0, 10).Select(_ => Work((Monsters, 0.02), (Skills, 0.02))).ToList();
        works.AddRange(Enumerable.Range(0, 3).Select(_ => Work((Romance, 0.3), (FakeRelationship, 0.004))));
        var groups = TasteGroupMining.Mine(works);
        DoesNotContain(groups, g => g.Keys.Contains(Monsters) || g.Keys.Contains(Skills));
    }
    [Fact] public void A_facet_on_two_books_is_a_coincidence_rather_than_a_taste() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 2; i++) { works.Add(Work((Monsters, 0.001))); }
        for (var i = 0; i < 4; i++) { works.Add(Work((Romance, 0.3), (FakeRelationship, 0.004))); }
        for (var i = 0; i < 4; i++) { works.Add(Work((Romance, 0.3), (Comedy, 0.3))); }
        var groups = TasteGroupMining.Mine(works);
        Contains(groups, g => g.Keys.SequenceEqual([FakeRelationship]));
        DoesNotContain(groups, g => g.Keys.Contains(Monsters));
    }
    [Fact] public void Too_few_series_is_no_answer_rather_than_a_bad_one() { var works = Enumerable.Range(0, 5).Select(_ => Work((Romance, 0.3), (FakeRelationship, 0.004))).ToList(); Empty(TasteGroupMining.Mine(works)); }
    [Fact] public void Does_not_name_the_same_set_of_books_twice() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 5; i++) { works.Add(Work((Monsters, 0.01), (Skills, 0.01))); }
        for (var i = 0; i < 6; i++) { works.Add(Work((Romance, 0.3), (FakeRelationship, 0.004))); }
        works.AddRange(Filler(3));
        var groups = TasteGroupMining.Mine(works);
        Single(groups, g => g.Keys.Contains(Monsters) || g.Keys.Contains(Skills));
    }
    [Fact] public void One_facet_cannot_name_the_whole_page() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        var partners = new[] { Romance, Comedy, FakeRelationship, Monsters, Skills };
        foreach (var partner in partners) {
            for (var i = 0; i < 3; i++) { works.Add(Work((Classmates, 0.02), (partner, 0.02))); works.Add(Work((partner, 0.02))); }
        }
        var groups = TasteGroupMining.Mine(works);
        Equal(2, groups.Count(g => g.Keys.Contains(Classmates)));
        All(partners, p => Contains(groups, g => g.Keys.SequenceEqual([p])));
    }
    [Fact] public void Extreme_rarity_stops_buying_rank() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 4; i++) { works.Add(Work((Monsters, 0.0002))); }
        for (var i = 0; i < 8; i++) { works.Add(Work((FakeRelationship, 0.02))); }
        works.AddRange(Filler(8));
        var groups = TasteGroupMining.Mine(works);
        Equal([FakeRelationship], groups[0].Keys);
        Contains(groups, g => g.Keys.SequenceEqual([Monsters]));
    }
    [Fact] public void A_pair_of_two_facets_that_already_have_their_own_groups_is_not_a_third() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var i = 0; i < 3; i++) { works.Add(Work((Romance, 0.02), (Comedy, 0.02))); }
        for (var i = 0; i < 3; i++) { works.Add(Work((Romance, 0.02))); }
        for (var i = 0; i < 3; i++) { works.Add(Work((Comedy, 0.02))); }
        works.AddRange(Filler(6));
        var groups = TasteGroupMining.Mine(works);
        Contains(groups, g => g.Keys.SequenceEqual([Romance]));
        Contains(groups, g => g.Keys.SequenceEqual([Comedy]));
        DoesNotContain(groups, g => g.Keys.Count > 1);
    }
    [Fact] public void Honours_the_group_cap() {
        var works = new List<IReadOnlyList<TasteGroupMining.Facet>>();
        for (var facet = 100; facet < 120; facet++) {
            for (var i = 0; i < 3; i++) { works.Add(Work((facet, 0.005))); }
        }
        Equal(4, TasteGroupMining.Mine(works, maxGroups: 4).Count);
        Equal(TasteGroupMining.MaxGroups, TasteGroupMining.Mine(works).Count);
    }
}
