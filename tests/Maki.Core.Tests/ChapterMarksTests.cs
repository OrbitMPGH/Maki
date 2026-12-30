using Maki.Core.Images;
using Maki.Core.Reading;

namespace Maki.Core.Tests;

public class ChapterMarksTests
{
    [Theory]
    [InlineData("179|11:6,12:26")]
    [InlineData("40|0:0,10.5:12,11:13")]
    [InlineData("5|3:4")]
    public void Reads_back_what_it_writes(string stored) =>
        Assert.Equal(stored, ChapterMarks.Parse(stored)?.ToString());

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("179")]
    [InlineData("179|")]
    [InlineData("|11:6")]
    [InlineData("179|11")]
    [InlineData("179|11:-1")]
    [InlineData("179|11:179")]
    [InlineData("179|11:6,11:8")]
    [InlineData("179|11:6,12:6")]
    public void Unreadable_values_are_no_marks(string? stored) => Assert.Null(ChapterMarks.Parse(stored));

    [Fact]
    public void Starts_are_kept_in_page_order()
    {
        var marks = ChapterMarks.Create(50, [(12m, 26), (11m, 6), (10.5m, 40)])!;

        Assert.Equal("50|11:6,12:26,10.5:40", marks.ToString());
    }

    [Fact]
    public void The_pages_before_the_first_start_go_with_the_first_chapter()
    {
        var marks = ChapterMarks.Parse("179|11:6,12:26,13:42")!;

        Assert.Equal([(11m, 0), (12m, 26), (13m, 42)], marks.Boundaries);
    }

    [Fact]
    public void The_page_version_changes_with_the_marks_and_is_empty_without_them()
    {
        Assert.Equal(string.Empty, ChapterMarks.TagOf(null));
        Assert.Equal(ChapterMarks.TagOf("179|11:6"), ChapterMarks.TagOf("179|11:6"));
        Assert.NotEqual(ChapterMarks.TagOf("179|11:6"), ChapterMarks.TagOf("179|11:7"));
    }

    [Fact]
    public void Renumbering_swaps_chapters_and_drops_marks_that_would_name_one_twice()
    {
        var marks = ChapterMarks.Parse("179|11:6,12:26")!;

        Assert.Equal("179|12:6,11:26", marks.Renumbered(new Dictionary<decimal, decimal> { [11] = 12, [12] = 11 })?.ToString());
        Assert.Null(marks.Renumbered(new Dictionary<decimal, decimal> { [11] = 12 }));
    }

    [Fact]
    public void A_page_split_carries_the_marks_and_its_undo_restores_them()
    {
        // Page 1 becomes three pieces, so page 2 of the old file is page 4 of the new one.
        var map = new PageSplitMap([new KeyValuePair<int, int>(1, 3)]);
        var marks = ChapterMarks.Parse("6|11:1,12:2,13:5")!;

        var split = marks.Carried(map, undo: false)!;

        Assert.Equal("8|11:1,12:4,13:7", split.ToString());
        Assert.Equal(marks.ToString(), split.Carried(map, undo: true)?.ToString());
    }

    [Fact]
    public void Undoing_a_split_gives_chapters_on_pieces_of_one_page_a_page_each()
    {
        var map = new PageSplitMap([new KeyValuePair<int, int>(1, 3)]);

        Assert.Equal("6|11:1,12:2,13:3", ChapterMarks.Parse("8|11:1,12:2,13:3")!.Carried(map, undo: true)?.ToString());
        // No page is left for the last one, which then opens the whole file.
        Assert.Equal("2|11:1", ChapterMarks.Parse("4|11:1,12:3")!.Carried(map, undo: true)?.ToString());
    }

    [Fact]
    public void A_long_chapter_number_is_stored_whole() =>
        Assert.Equal(12.12345m, ChapterMarks.Parse(ChapterMarks.Create(9, [(12.12345m, 4)])!.ToString())!.Starts[0].Chapter);
}
