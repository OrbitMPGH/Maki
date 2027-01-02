using Maki.Core.Komga;

namespace Maki.Core.Tests;

public class KomgaNumberingTests
{
    // Volume 1 has twelve chapters and a 12.5, of which only two are on disk.
    [Fact]
    public void Numbers_that_start_over_in_each_volume_go_on_from_the_volume_before()
    {
        var numbers = KomgaNumbering.Continued(
            [(1m, 1), (2m, 1), (0m, 2), (1m, 2), (2m, 2), (1m, null), (null, null)],
            new Dictionary<int, decimal> { [1] = 12.5m, [2] = 10m });

        Assert.Equal([1m, 2m, null, 13m, 14m, 23m, null], numbers);
        Assert.Equal([1, 2, 3, 13, 14, 23, 24], KomgaNumbering.NumberSorts(numbers));
        Assert.Equal([0m, 1m], KomgaNumbering.Continued([(0m, null), (1m, 1)], new Dictionary<int, decimal> { [1] = 12m }));
    }

    [Fact]
    public void A_number_mihon_kept_as_a_32_bit_float_still_reaches_its_own_chapter()
    {
        var books = new List<(double, bool)> { (5, true), (5.1, false), (5.2, false), (5.3, false) };

        Assert.Equal([5.1, 5.2], KomgaNumbering.NewlyRead(books, 5.2f));
    }

    [Fact]
    public void Progress_zero_reads_nothing()
    {
        Assert.Empty(KomgaNumbering.NewlyRead([(0, false), (1, false)], 0));
    }

    [Fact]
    public void Numbered_chapters_keep_their_own_number()
    {
        Assert.Equal([1, 2, 2.5, 3], KomgaNumbering.NumberSorts([1m, 2m, 2.5m, 3m]));
    }

    [Fact]
    public void Unnumbered_chapters_follow_the_last_number()
    {
        // One-shots sort last in reading order, so they continue the sequence instead of jumping to 0.
        Assert.Equal([1, 2, 3, 4], KomgaNumbering.NumberSorts([1m, 2m, null, null]));
        Assert.Equal([1, 2], KomgaNumbering.NumberSorts([null, null]));
    }

    [Fact]
    public void An_unnumbered_volume_between_two_chapters_shares_a_number_with_neither()
    {
        Assert.Equal([80, 80.5, 81], KomgaNumbering.NumberSorts([80m, null, 81m]));
        Assert.Equal([80, 80.5, 80.75, 81], KomgaNumbering.NumberSorts([80m, null, null, 81m]));
        Assert.Equal([80, 81, 85], KomgaNumbering.NumberSorts([80m, null, 85m]));
    }

    [Fact]
    public void A_chapter_placed_after_a_higher_number_never_steps_back()
    {
        // ChapterOrder puts a volume's chapter 0 at the start of its volume, after the previous volume's chapters.
        Assert.Equal([80, 80, 81], KomgaNumbering.NumberSorts([80m, 0m, 81m]));
    }

    [Fact]
    public void Continuous_read_stops_at_the_first_gap()
    {
        Assert.Equal(2, KomgaNumbering.LastContinuousRead([(1, true), (2, true), (3, false), (4, true)]));
        Assert.Equal(0, KomgaNumbering.LastContinuousRead([(1, false), (2, true)]));
    }

    [Fact]
    public void A_chapter_read_in_one_language_is_read()
    {
        Assert.Equal(2, KomgaNumbering.LastContinuousRead([(1, true), (2, false), (2, true), (3, false)]));
    }

    [Fact]
    public void Newly_read_takes_only_unread_groups_up_to_the_mark()
    {
        var books = new List<(double, bool)> { (1, true), (2, false), (2, false), (3, false), (4, false) };

        Assert.Equal([2, 3], KomgaNumbering.NewlyRead(books, 3));
        Assert.Empty(KomgaNumbering.NewlyRead(books, 1));
    }
}
