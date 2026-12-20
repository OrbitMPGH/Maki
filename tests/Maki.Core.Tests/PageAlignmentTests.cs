namespace Maki.Core.Tests;
public class PageAlignmentTests {
    private static ulong? Page(int seed) { var x = (ulong)(seed + 1) * 0x9E3779B97F4A7C15UL; x ^= x >> 30; x *= 0xBF58476D1CE4E5B9UL; x ^= x >> 27; return x; }
    private static ulong? Near(int seed, int bits) {
        var hash = Page(seed)!.Value;
        for (var i = 0; i < bits; i++) { hash ^= 1UL << (i * 3 % 64); }
        return hash;
    }
    private static ulong? Unlike(ulong? other) => other ^ 0xF0F0F0F0F0F0F0F0UL;
    private static IReadOnlyList<ulong?> Pages(params ulong?[] hashes) => hashes;
    private static readonly ulong? Undecodable = null;
    private static List<int[]> Rows(PageAlignmentResult result) => [.. result.Slots.Select(row => row.Select(i => i ?? -1).ToArray())];
    [Fact] public void Identical_sources_line_up_as_they_are() { var a = Pages(Page(1), Page(2), Page(3), Page(4)); var slots = Rows(PageAlignment.Align([a, a], 3)); Equal(3, slots.Count); Equal([0, 0], slots[0]); Equal([1, 1], slots[1]); Equal([2, 2], slots[2]); }
    [Fact] public void A_leading_credit_page_is_skipped() {
        var plain = Pages(Page(1), Page(2), Page(3), Page(4), Page(5));
        var withCredits = Pages(Page(99), Near(1, 5), Near(2, 6), Near(3, 4), Near(4, 5));
        var slots = Rows(PageAlignment.Align([plain, withCredits], 3));
        Equal([0, 1], slots[0]);
        Equal([1, 2], slots[1]);
        Equal([2, 3], slots[2]);
    }
    [Fact] public void A_source_carrying_a_different_release_is_left_where_it_is() {
        var known = Pages(Page(1), Page(2), Page(3), Page(4), Page(5));
        var unrelated = Pages(Page(50), Page(51), Page(52), Page(53), Page(54));
        var slots = Rows(PageAlignment.Align([known, unrelated], 3));
        Equal([0, 0], slots[0]);
        Equal([1, 1], slots[1]);
        Equal([2, 2], slots[2]);
    }
    [Fact] public void An_unmatched_source_follows_what_the_others_agreed_on() {
        var withExtras = Pages(Page(90), Page(91), Page(1), Page(2), Page(3), Page(4), Page(5));
        var plainA = Pages(Near(1, 5), Near(2, 6), Near(3, 4), Near(4, 5), Near(5, 6));
        var plainB = Pages(Near(1, 6), Near(2, 4), Near(3, 6), Near(4, 4), Near(5, 5));
        var otherRelease = Pages(Page(60), Page(61), Page(62), Page(63), Page(64));
        var slots = Rows(PageAlignment.Align([withExtras, plainA, plainB, otherRelease], 3));
        Equal([2, 0, 0, 0], slots[0]);
        Equal([3, 1, 1, 1], slots[1]);
        Equal([4, 2, 2, 2], slots[2]);
    }
    [Fact] public void Front_matter_neither_release_shares_is_skipped() {
        var withPreface = Pages(Page(80), Page(1), Page(2), Page(3), Page(4));
        var withTitle = Pages(Unlike(Page(80)), Near(1, 6), Near(2, 5), Near(3, 6), Near(4, 5));
        var slots = Rows(PageAlignment.Align([withPreface, withTitle], 3));
        All(slots, row => True(row[0] > 0 && row[1] > 0));
        Equal([1, 1], slots[0]);
        Equal([2, 2], slots[1]);
    }
    [Fact] public void Three_sources_each_get_their_own_offset() {
        var plain = Pages(Page(1), Page(2), Page(3), Page(4), Page(5), Page(6));
        var oneExtra = Pages(Page(90), Near(1, 4), Near(2, 5), Near(3, 4), Near(4, 6), Near(5, 5));
        var twoExtra = Pages(Page(91), Page(92), Near(1, 6), Near(2, 4), Near(3, 5), Near(4, 4));
        var slots = Rows(PageAlignment.Align([plain, oneExtra, twoExtra], 3));
        Equal([0, 1, 2], slots[0]);
        Equal([1, 2, 3], slots[1]);
        Equal([2, 3, 4], slots[2]);
    }
    [Fact] public void Slots_stop_where_the_shortest_shifted_source_runs_out() { var plain = Pages(Page(1), Page(2), Page(3), Page(4)); var withCredit = Pages(Page(99), Near(1, 5), Near(2, 4), Near(3, 6)); var slots = Rows(PageAlignment.Align([plain, withCredit], 4)); Equal(3, slots.Count); All(slots, row => True(row[1] < 4)); }
    [Fact] public void A_panel_with_no_pages_is_all_gap_and_suppresses_nothing() { var result = PageAlignment.Align([Pages(Page(1), Page(2)), Pages()], 3); Equal(2, result.Slots.Count); All(result.Slots, row => Null(row[1])); Equal([0, 1], result.Slots.Select(row => row[0]!.Value)); False(result.Aligned[1]); }
    [Fact] public void Sources_too_short_to_judge_are_left_alone() { var a = Pages(Page(1), Page(2)); var b = Pages(Page(99), Near(1, 5)); var slots = Rows(PageAlignment.Align([a, b], 2)); Equal([0, 0], slots[0]); Equal([1, 1], slots[1]); }
    [Fact] public void A_different_edition_no_longer_shortens_the_comparison() {
        var a = Pages(Page(1), Page(2), Page(3), Page(4), Page(5));
        var b = Pages(Near(1, 5), Near(2, 4), Near(3, 6), Near(4, 5), Near(5, 4));
        var otherEdition = Pages(Page(70), Page(71));
        var result = PageAlignment.Align([a, b, otherEdition], 3);
        Equal(3, result.Slots.Count);
        True(result.Aligned[0]);
        True(result.Aligned[1]);
        False(result.Aligned[2]);
    }
    [Fact] public void A_panel_that_runs_out_gets_a_gap_not_a_dropped_row() {
        var a = Pages(Page(1), Page(2), Page(3), Page(4), Page(5));
        var b = Pages(Near(1, 5), Near(2, 4), Near(3, 6), Near(4, 5), Near(5, 4));
        var otherEdition = Pages(Page(70), Page(71));
        var result = PageAlignment.Align([a, b, otherEdition], 3);
        NotNull(result.Slots[0][2]);
        NotNull(result.Slots[1][2]);
        Null(result.Slots[2][2]);
    }
    [Fact] public void The_reference_is_the_source_the_most_others_agree_with() {
        var otherEdition = Pages(Page(70), Page(71), Page(72), Page(73), Page(74), Page(75), Page(76));
        var a = Pages(Page(1), Page(2), Page(3), Page(4));
        var b = Pages(Near(1, 5), Near(2, 4), Near(3, 6), Near(4, 5));
        var result = PageAlignment.Align([otherEdition, a, b], 3);
        False(result.Aligned[0]);
        True(result.Aligned[1]);
        True(result.Aligned[2]);
        Equal(3, result.Slots.Count);
    }
    [Fact] public void An_undecodable_page_takes_no_part_in_matching() {
        var plain = Pages(Page(1), Page(2), Page(3), Page(4), Page(5));
        var withUnreadable = Pages(Undecodable, Near(1, 5), Near(2, 4), Near(3, 6), Near(4, 5));
        var result = PageAlignment.Align([plain, withUnreadable], 3);
        True(result.Aligned[1]);
        Equal([0, 1], Rows(result)[0]);
        Equal([1, 2], Rows(result)[1]);
    }
    [Fact] public void Real_measured_distances_align_one_pair_and_decline_the_other() { Equal(-2, ShiftOf(28.5, -2, 12.75)); Equal(0, ShiftOf(27.5, -3, 22.0)); }
    private static int ShiftOf(double atZero, int shift, double atShift) {
        const int length = 6;
        var reference = new ulong?[length];
        var other = new ulong?[length];
        for (var i = 0; i < length; i++) { reference[i] = Page(i); }
        for (var i = 0; i < length; i++) { other[i] = Page(500 + i); }
        for (var r = 0; r < length; r++) {
            var index = r + shift;
            if (index >= 0 && index < length) { other[index] = Near(r, (int)Math.Round(atShift)); }
        }
        var slots = Rows(PageAlignment.Align([reference, other], 1));
        NotEmpty(slots);
        True(atZero > atShift || shift == 0);
        return slots[0][1] - slots[0][0];
    }
}
