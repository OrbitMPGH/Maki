namespace Maki.Core.Tests;
public class SearchQueryTests {
    [Fact] public void SubtitleAfterColonFallsBackToMainTitle() { var candidates = SearchQuery.Candidates("Ima Koi: Now I’m In Love").ToList(); Equal(["Ima Koi: Now I'm In Love", "Ima Koi"], candidates); }
    [Fact] public void SpacedDashIsASubtitleSeparator() { var candidates = SearchQuery.Candidates("Frieren - Beyond Journey's End").ToList(); Equal(["Frieren - Beyond Journey's End", "Frieren"], candidates); }
    [Fact] public void HyphenInsideWordIsNotASeparator() { Equal(["Re-Monster"], SearchQuery.Candidates("Re-Monster").ToList()); }
    [Fact] public void EarliestSeparatorWins() { var candidates = SearchQuery.Candidates("Ima Koi: Now - Extra").ToList(); Equal(["Ima Koi: Now - Extra", "Ima Koi"], candidates); }
    [Fact] public void SingleCharMainTitleIsSkipped() { Equal(["K: Something"], SearchQuery.Candidates("K: Something").ToList()); }
    [Fact] public void WhitespaceIsCollapsed() { Equal(["Spy x Family"], SearchQuery.Candidates("  Spy  x   Family ").ToList()); }
    [Fact] public void FallbacksPreferEnglishThenRomanizedThenOtherLatinThenTheRest() {
        Equal(["Main", "Attack on Titan", "Shingeki no Kyojin", "L'Attaque des Titans", "進撃の巨人伝", "巨人伝"], SearchQuery.WithFallbacks("Main", "進撃の巨人伝", [new LocalizedTitle("Shingeki no Kyojin", "ja-Latn"), new LocalizedTitle("L'Attaque des Titans", "fr"), new LocalizedTitle("Attack on Titan", "en"), new LocalizedTitle("巨人伝", "ja")], maxExtra: 10));
    }
    [Fact] public void FallbacksAreCappedAtTheExtraLimit() {
        var alts = Enumerable.Range(1, 8).Select(i => new LocalizedTitle($"Alt {i}", "en")).ToList();
        Equal(["Main", "Alt 1", "Alt 2", "Alt 3", "Original"], SearchQuery.WithFallbacks("Main", "Original", alts));
    }
    [Fact] public void The_original_title_always_gets_a_query_even_when_alternate_titles_crowd_it_out() {
        Equal(["The Witch and the Mercenary", "Witch and Mercenary", "Majo to Youhei", "La bruja y el mercenario", "魔女と傭兵"], SearchQuery.WithFallbacks("The Witch and the Mercenary", "魔女と傭兵", [new LocalizedTitle("마녀와 용병", "ko"), new LocalizedTitle("La bruja y el mercenario", "es-la"), new LocalizedTitle("La sorcière et le mercenaire", "fr"), new LocalizedTitle("Majo to Youhei", "ja-latn"), new LocalizedTitle("Majo to Yōhei", "ja"), new LocalizedTitle("Witch and Mercenary", "en")]));
    }
    [Fact] public void An_original_title_already_among_the_queries_is_not_repeated() { var queries = SearchQuery.WithFallbacks("Main", "進撃の巨人", [new LocalizedTitle("進撃の巨人", "ja")]); Equal(["Main", "進撃の巨人"], queries); }
    [Fact] public void FallbacksDropDuplicatesAndTinyTitles() { var queries = SearchQuery.WithFallbacks("Dandadan", "dandadan", [new LocalizedTitle("DANDADAN", "en"), new LocalizedTitle("DD", "en"), new LocalizedTitle("  ", "en"), new LocalizedTitle("Dan Da Dan", "en")]); Equal(["Dandadan", "Dan Da Dan"], queries); }
    [Fact] public void FallbacksKeepTheSubtitleSplitOfTheMainTitleFirst() { var queries = SearchQuery.WithFallbacks("Ima Koi: Now I’m In Love", null, [new LocalizedTitle("Now I'm in Love", "en")]); Equal(["Ima Koi: Now I'm In Love", "Ima Koi", "Now I'm in Love"], queries); }
}
