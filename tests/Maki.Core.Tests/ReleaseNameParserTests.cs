using Maki.Core.Parsing;

namespace Maki.Core.Tests;

// Test corpus taken from a real library share — these exact names must keep parsing.
public class ReleaseNameParserTests
{
    [Theory]
    [InlineData("Dandadan (Digital) (1r0n)", "Dandadan")]
    [InlineData("Backstabbed in a Backwater Dungeon [J-Novel Club] [CleanBookGuy]", "Backstabbed in a Backwater Dungeon")]
    [InlineData("Insomniacs After School (2023-2026) (Digital) (1r0n + kaOak)", "Insomniacs After School")]
    [InlineData("A Prince of a Friend", "A Prince of a Friend")]
    public void Cleans_folder_titles(string folder, string expected)
    {
        Assert.Equal(expected, ReleaseNameParser.CleanFolderTitle(folder));
    }

    [Theory]
    [InlineData("A Prince of a Friend Chapter 0000.cbz", 0, null, null)]
    [InlineData("Dandadan 148 (2024) (Digital) (1r0n).cbz", 148, null, null)]
    [InlineData("I Want to End This Love Game 049.1 (2024) (Digital) (1r0n).cbz", 49.1, null, null)]
    public void Parses_chapter_files(string file, double number, int? volume, int? volumeEnd)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsChapter);
        Assert.Equal((decimal)number, parsed.Number);
        Assert.Equal(volume, parsed.Volume);
        Assert.Equal(volumeEnd, parsed.VolumeEnd);
    }

    [Theory]
    [InlineData("At Home with a Girl in Her Cute Pajamas v01 (Digital-Compilation) (Oak).cbz", 1, null)]
    [InlineData("Insomniacs After School v01 (2023) (Digital) (1r0n).cbz", 1, null)]
    [InlineData("DARLING in the FRANXX v01-02 (2022) (Digital) (1r0n) (f).cbz", 1, 2)]
    public void Parses_volume_files(string file, int volume, int? volumeEnd)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsVolume);
        Assert.Equal(volume, parsed.Volume);
        Assert.Equal(volumeEnd, parsed.VolumeEnd);
    }

    [Theory]
    [InlineData("Title Vol. 3 - 10 Years After.cbz", 3, null)]
    [InlineData("Title v05 - 2nd Season.cbz", 5, null)]
    [InlineData("Title v05-02.cbz", 5, null)]
    [InlineData("Title v01 - v03 (Digital).cbz", 1, 3)]
    [InlineData("Berserk Vol. 1 - 3.cbz", 1, 3)]
    [InlineData("Berserk Vol. 1 - 41 (Digital).cbz", 1, 41)]
    [InlineData("Berserk Vol. 1 - 41 Complete.cbz", 1, 41)]
    [InlineData("One Piece Vol. 1 - 100 END (Digital).cbz", 1, 100)]
    [InlineData("Berserk Vol. 1 - 41, Extras.cbz", 1, 41)]
    [InlineData("Berserk Vol. 1  - 3.cbz", 1, 3)]
    [InlineData("Berserk Vol. 12 - 2020 (Digital).cbz", 12, null)]
    [InlineData("Berserk Vol. 1 - 900 (Digital).cbz", 1, null)]
    public void A_volume_range_needs_a_bare_hyphen_or_a_marked_end(string file, int volume, int? volumeEnd)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.Equal(volume, parsed.Volume);
        Assert.Equal(volumeEnd, parsed.VolumeEnd);
    }

    [Theory]
    [InlineData("Berserk Vol.3 Ch.24.cbz", 24, 3)]
    [InlineData("One Punch Man Ch.10.5.cbz", 10.5, null)]
    public void Parses_maki_own_names(string file, double number, int? volume)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.Equal((decimal)number, parsed.Number);
        Assert.Equal(volume, parsed.Volume);
    }

    [Fact]
    public void Year_tags_do_not_read_as_chapter_numbers()
    {
        var parsed = ReleaseNameParser.ParseFileName("Look Back (2024) (Digital) (Oak).cbz");
        Assert.False(parsed.IsChapter);
    }

    // Underscore-separated sets are the norm in older scanlation releases and none of them parsed:
    // _ is a word character, so the  the patterns used to start with found no boundary.
    [Theory]
    [InlineData("Narutaru_vol.0.rar", 0)]
    [InlineData("My_Series_v01.cbz", 1)]
    [InlineData("My_Series_Volume_3.cbz", 3)]
    public void Underscores_separate_a_volume_marker(string file, int volume)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsVolume);
        Assert.Equal(volume, parsed.Volume);
    }

    [Fact]
    public void Underscores_separate_a_chapter_marker()
    {
        Assert.Equal(7m, ReleaseNameParser.ParseFileName("My_Series_ch07.cbz").Number);
        Assert.Equal(148m, ReleaseNameParser.ParseFileName("My_Series_148.cbz").Number);
    }

    // "vol.1" with nothing after it: GetFileNameWithoutExtension took the ".1" for an extension.
    [Theory]
    [InlineData("My Series vol.1", 1)]
    [InlineData("My Series vol.1.cbz", 1)]
    public void A_trailing_number_is_not_mistaken_for_an_extension(string file, int volume)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsVolume);
        Assert.Equal(volume, parsed.Volume);
    }

    // The tag strip used to take the only marker the name had with it.
    [Theory]
    [InlineData("My Series (v01).cbz", 1)]
    [InlineData("My Series [Vol. 2].cbz", 2)]
    public void A_marker_inside_brackets_is_still_read(string file, int volume)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsVolume);
        Assert.Equal(volume, parsed.Volume);
    }

    // The bracket retry only runs when the stripped name said nothing: "(v2)" is a second scan of
    // a chapter file, not its volume, and re-reading it as one would misfile every chapter it names.
    [Fact]
    public void A_name_that_already_parses_ignores_its_bracketed_tags()
    {
        var parsed = ReleaseNameParser.ParseFileName("Dandadan 148 (2024) (Digital) (1r0n) (v2).cbz");
        Assert.Equal(148m, parsed.Number);
        Assert.Null(parsed.Volume);
    }

    [Theory]
    [InlineData("Look Back.cbz")]
    [InlineData("My Series (2022) (Digital) (Group).cbz")]
    [InlineData("Some Random Extras.cbz")]
    public void A_name_with_no_number_at_all_stays_unrecognized(string file)
    {
        Assert.False(ReleaseNameParser.ParseFileName(file).IsRecognized);
    }

    // "c049" without the h is the scanlation convention, and VolumeChapterScanner already read it
    // off the page names inside an archive. An archive whose own name said c001 parsed as nothing.
    [Theory]
    [InlineData("Bokura no Hentai c001.cbz", 1)]
    [InlineData("My Series - c049 (v05).cbz", 49)]
    [InlineData("My_Series_c07.5.cbz", 7.5)]
    public void A_bare_c_is_a_chapter_marker(string file, double number)
    {
        Assert.Equal((decimal)number, ReleaseNameParser.ParseFileName(file).Number);
    }

    [Fact]
    public void A_word_ending_in_the_marker_letters_is_not_a_marker()
    {
        Assert.False(ReleaseNameParser.ParseFileName("Revolution 9 Arc.cbz").IsVolume);
        Assert.False(ReleaseNameParser.ParseFileName("March 5 Diaries.cbz").IsChapter);
        Assert.False(ReleaseNameParser.ParseFileName("Arc049 Notes.cbz").IsChapter);
        Assert.False(ReleaseNameParser.ParseFileName("Comic 5 Extras.cbz").IsChapter);
    }

    [Fact]
    public void Tags_are_the_bracketed_groups_in_order_leading_group_included()
    {
        var parsed = ReleaseNameParser.ParseFileName(
            "[1r0n] I Want to End This Love Game v01 (2023) (Digital) (1r0n).cbz");

        Assert.Equal(["1r0n", "2023", "Digital", "1r0n"], parsed.Tags);
    }

    [Fact]
    public void Tags_come_from_every_bracket_group_regardless_of_which_one_carries_the_number()
    {
        var parsed = ReleaseNameParser.ParseFileName("Dandadan 148 (2024) (Digital) (1r0n).cbz");

        Assert.Equal(["2024", "Digital", "1r0n"], parsed.Tags);
        Assert.Equal(148m, parsed.Number);
    }

    // A name made of nothing but bracket groups: every one of them is a tag, and none is a number
    // or volume marker, so the file stays unrecognized.
    [Fact]
    public void A_bracket_only_name_reads_every_group_as_a_tag_and_stays_unrecognized()
    {
        var parsed = ReleaseNameParser.ParseFileName("(2024) (Digital) (Group).cbz");

        Assert.Equal(["2024", "Digital", "Group"], parsed.Tags);
        Assert.False(parsed.IsRecognized);
    }

    [Theory]
    [InlineData("My Series c049.1-057 (Digital) (1r0n).cbz", 49.1)]
    [InlineData("My Series ch 1-100.cbz", 1)]
    [InlineData("My Series c001-c010.cbz", 1)]
    public void A_chapter_range_parses_the_starting_chapter(string file, double number)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsChapter);
        Assert.Equal((decimal)number, parsed.Number);
    }

    [Theory]
    [InlineData("Dandadan - c001-005x1 (v01) (cmp) (web) [Viz].zip", 1, 1, 5)]
    [InlineData("Dandadan - c024-032 (v04) (cmp) (web) [Viz].zip", 4, 24, 32)]
    [InlineData("My Series v02 c006-014.cbz", 2, 6, 14)]
    [InlineData("My Series Vol.2 Ch.6-14.5.cbz", 2, 6, 14.5)]
    public void A_volume_named_by_its_chapters_is_a_volume(string file, int volume, double first, double last)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsVolume);
        Assert.Equal(volume, parsed.Volume);
        Assert.Equal(((decimal)first, (decimal)last), parsed.Chapters);
    }

    [Theory]
    [InlineData("My Series c001-005 (v2).cbz", true)]
    [InlineData("My Series c049-049.5 (v07).cbz", false)]
    [InlineData("My Series c005-2024 (v07).cbz", false)]
    [InlineData("My Series v01 c004.cbz", false)]
    public void Other_names_stay_chapter_files(string file, bool range)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.True(parsed.IsChapter);
        Assert.Equal(range, parsed.Chapters is not null);
    }

    [Fact]
    public void A_range_holds_what_its_pages_mark_and_otherwise_the_chapters_it_names()
    {
        decimal?[] known = [1, 1.5m, 2, 3, 4, null];
        var volume = ReleaseNameParser.ParseFileName("My Series c001-003 (v01).cbz");
        var chapters = ReleaseNameParser.ParseFileName("My Series c001-003.cbz");

        Assert.Equal([1, 1.5m, 2, 3], volume.Contents([], known));
        Assert.Equal([1, 2, 4], volume.Contents([1, 2, 4], known));
        Assert.Equal([1, 2], chapters.Contents([1, 2, 4], known));
        Assert.Equal([1, 1.5m, 2, 3], chapters.Contents([], known));
        Assert.Equal([1, 2, 3], chapters.NamedChapters);
    }

    // Maki's own names put " - " before the chapter title, and a title can start with a number.
    [Theory]
    [InlineData("My Series Ch.10 - 15 Years Later.cbz", 10)]
    [InlineData("My Series c010-005.cbz", 10)]
    [InlineData("Dandadan 148 (2024) (Digital) (1r0n).cbz", 148)]
    public void A_single_chapter_parses_its_number(string file, double number)
    {
        var parsed = ReleaseNameParser.ParseFileName(file);
        Assert.Equal((decimal)number, parsed.Number);
    }

    [Fact]
    public void A_name_with_no_brackets_has_no_tags()
    {
        var parsed = ReleaseNameParser.ParseFileName("A Prince of a Friend Chapter 0000.cbz");

        Assert.Empty(parsed.Tags);
    }

    [Theory]
    [InlineData("My_Series_Ch.001-Special")]
    [InlineData("My.Series.Vol.3-Extras")]
    [InlineData("My.Series.v01-bonus")]
    [InlineData("Series.Name.v01-Digital-HD")]
    public void A_title_word_after_a_hyphen_is_not_a_group(string name)
    {
        Assert.Empty(ReleaseNameParser.ExtractTags(name));
    }

    [Theory]
    [InlineData("Series.Name.T29.Author.FR.[CBZ]-GROUP", "GROUP")]
    [InlineData("Series.Name.T29.Author.FR-GROUP", "GROUP")]
    [InlineData("One.Piece.v01-v10.Digital-GRP", "GRP")]
    [InlineData("Series_Name_c001-LuCaZ", "LuCaZ")]
    [InlineData("Series.Name.v01.FR.[CBZ]-GROUP [2024]", "GROUP")]
    [InlineData("Series.Name.v01.digital-HR", "HR")]
    [InlineData("Series.Name.v01.2024.Digital-Danke-Empire", "Danke-Empire")]
    [InlineData("Series.Name.v01-02-Danke-Empire", "Danke-Empire")]
    [InlineData("Series.Name.v01-A-Team", "A-Team")]
    [InlineData("Series.Name.v01-Part-2-GROUP", "GROUP")]
    [InlineData("Series.Name.c010-Special-v2-GROUP", "GROUP")]
    [InlineData("Series.Name.v01-GROUP-Digital", "GROUP")]
    public void A_scene_name_ends_in_its_group(string name, string group)
    {
        Assert.Equal(group, ReleaseNameParser.ExtractTags(name)[^1]);
    }

    [Theory]
    [InlineData("Title c012.cbz", "Ch.12", "12", null)]
    [InlineData("Title c001-005.cbz", "Ch.1-5", "1,3,5", null)]
    [InlineData("Title c006-010 (v02).cbz", "Vol.2 Ch.6-10", "6,8,10", null)]
    [InlineData("Title v02.cbz", "Vol.2", null, 2)]
    [InlineData("Title v01-03.cbz", "Vol.1-3", null, 3)]
    [InlineData("Title.cbz", null, null, null)]
    public void A_name_says_which_chapters_it_covers(string name, string? label, string? numbers, int? volume)
    {
        var parsed = ReleaseNameParser.ParseFileName(name);

        Assert.Equal(label, parsed.Label);
        Assert.Equal(numbers?.Split(',').Select(decimal.Parse) ?? [],
            Enumerable.Range(1, 15).Select(n => (decimal)n).Where(n => parsed.Names(n, 2))
                .Where(n => numbers?.Split(',').Contains($"{n}") == true));
        Assert.False(parsed.Names(11, 4));
        Assert.Equal(volume is not null, parsed.Names(11, volume));
    }

    [Fact]
    public void A_lone_surrogate_does_not_throw()
    {
        var parsed = ReleaseNameParser.ParseFileName("Title \uD800 v01.cbz");
        Assert.Equal(1, parsed.Volume);
    }

    [Fact]
    public void Non_ascii_digits_are_unrecognized_rather_than_throwing()
    {
        Assert.False(ReleaseNameParser.ParseFileName("Title c\u0661\u0662.cbz").IsRecognized);
    }

    [Fact]
    public void Fullwidth_digits_fold_to_ascii()
    {
        Assert.Equal(101m, ReleaseNameParser.ParseFileName("Title \uFF11\uFF10\uFF11.cbz").Number);
        Assert.Equal(1, ReleaseNameParser.ParseFileName("Title v\uFF11.zip").Volume);
    }

    [Fact]
    public void An_overflowing_volume_falls_through_instead_of_throwing()
    {
        var parsed = ReleaseNameParser.ParseFileName("Title v99999999999.cbz");
        Assert.Null(parsed.Volume);
    }

    [Fact]
    public void An_overflowing_volume_beside_a_chapter_is_dropped()
    {
        var parsed = ReleaseNameParser.ParseFileName("Title v99999999999 c12.cbz");
        Assert.Equal(12m, parsed.Number);
        Assert.Null(parsed.Volume);
    }
}
