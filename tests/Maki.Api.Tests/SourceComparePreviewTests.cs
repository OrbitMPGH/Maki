namespace Maki.Api.Tests;
public class SourceComparePreviewTests {
    private static SourceChapter Chapter(decimal number) => new("fake", "s", number.ToString(), number.ToString(), number, null, null, "en", null);
    private static IReadOnlyList<SourceChapter> Listing(params decimal[] numbers) => [.. numbers.Select(Chapter)];
    [Fact] public void Picks_chapter_one_when_every_source_has_it() { var (_, target) = SourceComparePreviewService.PlanChapter([Listing(1, 2, 3), Listing(1, 2, 3, 4)], null); Assert.Equal(1m, target); }
    [Fact] public void A_source_with_a_short_catalogue_does_not_drag_everyone_to_chapter_one() { var (_, target) = SourceComparePreviewService.PlanChapter([Listing(1, 2, 3, 1488, 1489), Listing(1488, 1489)], null); Assert.Equal(1488m, target); }
    [Fact] public void A_requested_chapter_wins_over_the_automatic_pick() { var (_, target) = SourceComparePreviewService.PlanChapter([Listing(1, 2, 3), Listing(1, 2, 3)], 3m); Assert.Equal(3m, target); }
    [Fact] public void Picker_offers_the_union_so_chapter_one_stays_selectable() { var (picker, target) = SourceComparePreviewService.PlanChapter([Listing(1, 2, 1488), Listing(1488)], null); Assert.Equal(1488m, target); Assert.Equal([1m, 2m, 1488m], picker); }
    [Fact] public void A_source_that_listed_nothing_does_not_veto_the_others() { var (_, target) = SourceComparePreviewService.PlanChapter([Listing(1, 2, 3), Listing(), Listing(1, 2)], null); Assert.Equal(1m, target); }
    [Fact] public void Chapter_picker_is_capped_to_the_ends_of_a_long_catalogue() {
        var long1 = Listing([.. Enumerable.Range(1, 400).Select(n => (decimal)n)]); var long2 = Listing([.. Enumerable.Range(1, 400).Select(n => (decimal)n)]);
        var (common, target) = SourceComparePreviewService.PlanChapter([long1, long2], null); Assert.Equal(1m, target); Assert.Equal(30, common.Count); Assert.Equal(1m, common.First()); Assert.Equal(400m, common.Last());
    }
    [Fact] public void Unnumbered_chapters_are_ignored_when_matching() { IReadOnlyList<SourceChapter> withSpecial = [new("fake", "s", "x", null, null, null, "Special", "en", null), Chapter(5)]; var (_, target) = SourceComparePreviewService.PlanChapter([withSpecial, Listing(5, 6)], null); Assert.Equal(5m, target); }
    [Fact] public void A_listing_with_only_unnumbered_chapters_plans_no_target_instead_of_throwing() { IReadOnlyList<SourceChapter> oneShot = [new("fake", "s", "x", null, null, null, "One-shot", "en", null)]; var (picker, target) = SourceComparePreviewService.PlanChapter([oneShot], null); Assert.Empty(picker); Assert.Null(target); }
}
