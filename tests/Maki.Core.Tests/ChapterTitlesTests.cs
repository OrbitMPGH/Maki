using Maki.Core.Entities;
using Maki.Core.Reading;

namespace Maki.Core.Tests;

public class ChapterTitlesTests
{
    [Theory]
    [InlineData("(1r0n)", true)]
    [InlineData("[lfp-DCP]", true)]
    [InlineData("(Digital) (1r0n)", true)]
    [InlineData("  (1r0n)  ", true)]
    [InlineData("(Not) Alone", false)]
    [InlineData("The Black Swordsman", false)]
    [InlineData("Episode 1 (Director's Cut)", false)]
    [InlineData("「Prologue」", false)]
    [InlineData("()", false)]
    [InlineData("   ", false)]
    public void Bare_bracket_tag_detection(string title, bool expected)
    {
        Assert.Equal(expected, ChapterTitles.IsBareBracketTag(title));
    }

    [Fact]
    public void Numbered_unedited_chapters_treat_bare_bracket_tags_as_junk()
    {
        var chapter = new Chapter { Number = 1m, Title = "(1r0n)" };

        Assert.True(ChapterTitles.IsJunk(chapter.Number, chapter.IsOneShot, chapter.Title));
        Assert.Null(ChapterTitles.Meaningful(chapter));
    }

    [Fact]
    public void Manually_edited_chapter_keeps_bracketed_title_verbatim()
    {
        var chapter = new Chapter
        {
            Number = 1m,
            Title = "(1r0n)",
            EditedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };

        Assert.False(ChapterTitles.IsJunk(chapter.Number, chapter.IsOneShot, chapter.Title, chapter.EditedAt,
            group: "1r0n", releaseName: "OPM (1r0n)", filePath: "OPM (1r0n).cbz"));
        Assert.Equal("(1r0n)", ChapterTitles.Meaningful(chapter, group: "1r0n"));
    }

    [Fact]
    public void Unnumbered_oneshot_only_filters_corroborated_group_tags()
    {
        var uncorroborated = new Chapter { Number = null, IsOneShot = true, Title = "(Pilot)" };
        Assert.Equal("(Pilot)", ChapterTitles.Meaningful(uncorroborated, filePath: "Series Ch.1.cbz"));

        var corroborated = new Chapter { Number = null, IsOneShot = true, Title = "(1r0n)" };
        Assert.Null(ChapterTitles.Meaningful(corroborated, releaseName: "Series (Digital) (1r0n)"));
        Assert.Null(ChapterTitles.Meaningful(corroborated, group: "1r0n"));
        Assert.Null(ChapterTitles.Meaningful(corroborated, filePath: "Series (1r0n).cbz"));
    }

    [Fact]
    public void CleanSourceTitle_strips_bare_tags_on_numbered_chapters_only()
    {
        Assert.Null(ChapterTitles.CleanSourceTitle(1m, "(1r0n)"));
        Assert.Null(ChapterTitles.CleanSourceTitle(1m, "(Digital) (1r0n)"));
        Assert.Equal("One Punch", ChapterTitles.CleanSourceTitle(1m, "  One Punch  "));
        Assert.Equal("(Special)", ChapterTitles.CleanSourceTitle(null, "(Special)"));
    }

    [Theory]
    [InlineData("(Interlude)")]
    [InlineData("(Side Story)")]
    [InlineData("[Extra]")]
    [InlineData("(Part 2)")]
    [InlineData("[END]")]
    [InlineData("(Final)")]
    [InlineData("(Prologue)")]
    [InlineData("(Omake)")]
    public void Editorial_bracketed_titles_are_preserved_when_uncorroborated(string title)
    {
        var chapter = new Chapter { Number = 5m, Title = title };

        Assert.False(ChapterTitles.IsJunk(chapter.Number, chapter.IsOneShot, chapter.Title));
        Assert.Equal(title, ChapterTitles.Meaningful(chapter));
        Assert.Equal(title, ChapterTitles.CleanSourceTitle(5m, title));
    }

    [Fact]
    public void Corroborated_bracketed_title_is_still_filtered_even_if_it_matches_an_editorial_word()
    {
        var chapter = new Chapter { Number = 5m, Title = "(Extra)" };
        Assert.Null(ChapterTitles.Meaningful(chapter, group: "Extra"));
    }
}
