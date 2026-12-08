using Maki.Core.Entities;
using Maki.Core.Naming;
using Maki.Core.Quality;

namespace Maki.Core.Tests;

public class NamingFormatterTests
{
    private static NamingContext Context(Series? series = null, Chapter? chapter = null) =>
        new(series ?? new Series { Title = "Berserk", Year = 1989, Type = SeriesTypes.Manga },
            chapter ?? new Chapter { Number = 24m, Volume = 3, Language = "en" });

    [Fact]
    public void Defaults_render_the_sample()
    {
        var sample = NamingDefaults.SampleContext();
        Assert.Equal("The Series Title's! (2010)",
            NamingFormatter.Format(NamingDefaults.SeriesFolderFormat, sample));
        Assert.Equal("The Series Title's! Vol.3 Ch.24",
            NamingFormatter.Format(NamingDefaults.ChapterFormat, sample));
    }

    [Fact]
    public void Every_token_resolves_against_the_sample()
    {
        var sample = NamingDefaults.SampleContext();
        foreach (var token in NamingTokens.All)
        {
            var example = NamingFormatter.ExampleFor(token, sample);

            // The sample chapter is numbered, so the one-shot suffix is meant to come out blank.
            if (token.Display == "{Chapter OneShotSuffix}")
            {
                Assert.Equal(string.Empty, example);
                continue;
            }

            Assert.False(string.IsNullOrWhiteSpace(example), $"{token.Display} rendered empty");
            Assert.Equal(example.Trim(), example);
        }
    }

    [Fact]
    public void Chapter_tokens_are_empty_without_a_chapter()
    {
        var context = new NamingContext(new Series { Title = "Berserk" });
        Assert.Equal("Berserk", NamingFormatter.Format("{Series Title} {Chapter VolChap}", context));
    }

    [Fact]
    public void Missing_year_leaves_no_empty_brackets()
    {
        var context = Context(new Series { Title = "Berserk" });
        Assert.Equal("Berserk", NamingFormatter.Format("{Series TitleYear}", context));
    }

    [Fact]
    public void Missing_volume_drops_the_volume_half()
    {
        var context = Context(chapter: new Chapter { Number = 10.5m });
        Assert.Equal("Berserk Ch.10.5", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Fact]
    public void Empty_token_between_literals_leaves_no_stray_punctuation()
    {
        // OriginalTitle is null here, so the " - " has nothing to join.
        var context = Context();
        Assert.Equal("Berserk", NamingFormatter.Format("{Series Title} - {Series OriginalTitle}", context));
    }

    [Fact]
    public void Empty_token_between_two_values_does_not_double_the_spaces()
    {
        var context = Context(chapter: new Chapter { Number = 24m });
        Assert.Equal("Berserk 24 en",
            NamingFormatter.Format("{Series Title} {Chapter Volume} {Chapter Number} {Chapter Language}",
                Context(chapter: new Chapter { Number = 24m, Language = "en" })));
        Assert.Equal("Berserk Ch.24", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Theory]
    [InlineData("{Series Title}", "The Series Title's!")]
    [InlineData("{Series.Title}", "The.Series.Title's!")]
    [InlineData("{series title}", "the series title's!")]
    [InlineData("{SERIES TITLE}", "THE SERIES TITLE'S!")]
    public void Token_spelling_drives_separator_and_case(string format, string expected)
    {
        Assert.Equal(expected, NamingFormatter.Format(format, NamingDefaults.SampleContext()));
    }

    [Theory]
    [InlineData(24, "{Chapter Number:000}", "024")]
    [InlineData(10.5, "{Chapter Number:000}", "010.5")]
    [InlineData(24, "{Chapter Number}", "24")]
    public void Padding_widens_only_the_integer_part(decimal number, string format, string expected)
    {
        var context = Context(chapter: new Chapter { Number = number });
        Assert.Equal(expected, NamingFormatter.Format(format, context));
    }

    [Fact]
    public void Illegal_characters_are_stripped_from_the_result()
    {
        var context = Context(new Series { Title = "Re:Zero? <Test>" });
        Assert.Equal("ReZero Test Ch.24", NamingFormatter.Format("{Series Title} {Chapter VolChap}",
            Context(new Series { Title = "Re:Zero? <Test>" }, new Chapter { Number = 24m })));
        Assert.Equal("ReZero Test", NamingFormatter.Format("{Series Title}", context));
    }

    [Fact]
    public void CleanTitle_drops_punctuation()
    {
        Assert.Equal("The Series Titles",
            NamingFormatter.Format("{Series CleanTitle}", NamingDefaults.SampleContext()));
    }

    [Fact]
    public void One_shot_suffix_only_fires_for_a_differently_titled_one_shot()
    {
        var series = new Series { Title = "Look Back" };
        Assert.Equal("Look Back", NamingFormatter.Format(NamingDefaults.ChapterFormat,
            new NamingContext(series, new Chapter { IsOneShot = true })));
        Assert.Equal("Look Back", NamingFormatter.Format(NamingDefaults.ChapterFormat,
            new NamingContext(series, new Chapter { IsOneShot = true, Title = "Look Back" })));
        Assert.Equal("Look Back - Bonus", NamingFormatter.Format(NamingDefaults.ChapterFormat,
            new NamingContext(series, new Chapter { IsOneShot = true, Title = "Bonus" })));
    }

    [Fact]
    public void Volume_entry_without_chapter_number_renders_volume_and_is_not_a_oneshot()
    {
        var series = new Series { Title = "Berserk" };
        var vol3 = new Chapter { Volume = 3, Title = "Volume 3" };
        var vol4 = new Chapter { Volume = 4, Title = "Volume 4" };

        Assert.Equal("Berserk Vol.3", NamingFormatter.Format(NamingDefaults.ChapterFormat,
            new NamingContext(series, vol3)));
        Assert.Equal("Berserk Vol.4", NamingFormatter.Format(NamingDefaults.ChapterFormat,
            new NamingContext(series, vol4)));
    }

    [Fact]
    public void Ids_render_and_vanish_when_unmatched()
    {
        Assert.Equal("The Series Title's! [12345]",
            NamingFormatter.Format("{Series Title} [{MangaBakaId}]", NamingDefaults.SampleContext()));
        Assert.Equal("Berserk", NamingFormatter.Format("{Series Title} [{MangaBakaId}]", Context()));
    }

    [Fact]
    public void Valid_formats_pass_validation()
    {
        Assert.Empty(NamingFormatter.Validate(NamingDefaults.SeriesFolderFormat));
        Assert.Empty(NamingFormatter.Validate(NamingDefaults.ChapterFormat));
        Assert.Empty(NamingFormatter.Validate("{Series Title} ({Series Year}) {Chapter Number:000}"));
    }

    [Theory]
    [InlineData("", "error.naming.formatEmpty")]
    [InlineData("{Nonsense Token}", "error.naming.unknownToken")]
    [InlineData("Just a literal", "error.naming.noTokens")]
    [InlineData("{Series Title}/{Chapter Number}", "error.naming.pathSeparators")]
    [InlineData("{Series Title}\\x", "error.naming.pathSeparators")]
    [InlineData("../{Series Title}", "error.naming.doubleDot")]
    [InlineData("{Series {Title}}", "error.naming.braceInsideToken")]
    [InlineData("{Series Title", "error.naming.unmatchedOpenBrace")]
    [InlineData("Series Title}", "error.naming.unmatchedCloseBrace")]
    [InlineData("{Series Title:000}", "error.naming.noPadding")]
    [InlineData("{Chapter Number:abc}", "error.naming.paddingNotZero")]
    [InlineData("{Series Title} <({Chapter Group})", "error.naming.unmatchedOpenAngle")]
    [InlineData("{Series Title} ({Chapter Group})>", "error.naming.unmatchedCloseAngle")]
    [InlineData("{Series Title} <a <{Chapter Group}>>", "error.naming.nestedOptional")]
    [InlineData("{Series Title} <(none)>", "error.naming.optionalWithoutToken")]
    [InlineData("{Series<Title}", "error.naming.angleInsideToken")]
    [InlineData("<{Series Title}> <{Chapter VolChap}>", "error.naming.allTokensOptional")]
    public void Invalid_formats_are_refused(string format, string expectedKey)
    {
        var errors = NamingFormatter.Validate(format);
        Assert.Contains(errors, e => e.Key == expectedKey);
    }

    [Fact]
    public void Optional_block_formats_pass_validation()
    {
        Assert.Empty(NamingFormatter.Validate("{Series Title} <({Chapter Group})>"));
        Assert.Empty(NamingFormatter.Validate(
            "{Series Title} - <Vol. {Chapter Volume:00} ><Ch. {Chapter Number:0000}><OneShot {Chapter OneShotSuffix}>"));
    }

    [Fact]
    public void Optional_block_keeps_its_text_when_every_token_has_a_value()
    {
        var context = Context() with { Group = "Band of the Hawk" };
        Assert.Equal("Berserk (Band of the Hawk)",
            NamingFormatter.Format("{Series Title} <({Chapter Group})>", context));
    }

    [Fact]
    public void Optional_block_drops_whole_when_a_token_is_empty()
    {
        Assert.Equal("Berserk", NamingFormatter.Format("{Series Title} <({Chapter Group})>", Context()));

        // One empty token is enough, even beside one that has a value.
        Assert.Equal("Berserk Ch.24",
            NamingFormatter.Format("{Series Title} <{Chapter Group} - >Ch.{Chapter Number}", Context()));
    }

    [Fact]
    public void Issue_197_example_renders_each_part_only_when_it_has_a_value()
    {
        const string format =
            "{Series Title} - <Vol. {Chapter Volume:00} ><Ch. {Chapter Number:0000}><OneShot{Chapter OneShotSuffix}>";

        Assert.Equal("Berserk - Vol. 03 Ch. 0024", NamingFormatter.Format(format, Context()));
        Assert.Equal("Berserk - Ch. 0024",
            NamingFormatter.Format(format, Context(chapter: new Chapter { Number = 24m })));
        Assert.Equal("Berserk - OneShot - The Prototype",
            NamingFormatter.Format(format, Context(chapter: new Chapter { IsOneShot = true, Title = "The Prototype" })));
    }

    [Fact]
    public void Optional_block_applies_each_token_spelling()
    {
        var context = Context() with { Group = "Band of the Hawk" };
        Assert.Equal("Berserk [band.of.the.hawk]",
            NamingFormatter.Format("{Series Title} <[{chapter.group}]>", context));
    }

    [Fact]
    public void A_value_that_looks_like_a_token_is_not_rendered_again()
    {
        var context = Context(new Series { Title = "Berserk" }) with { Group = "{Series Title}" };
        Assert.Equal("Berserk ({Series Title})",
            NamingFormatter.Format("{Series Title} <({Chapter Group})>", context));
    }

    [Fact]
    public void Unknown_token_is_dropped_rather_than_written_into_a_name()
    {
        // Can't be saved, but a format stored before a token was removed still has to name a file.
        Assert.Equal("Berserk", NamingFormatter.Format("{Series Title} {Gone Away}", Context()));
    }

    /// <summary>
    /// A volume compilation backs several chapters. Naming it after the first alone gives it the
    /// name that chapter's own file wants, which is how a library ends up with two files a case
    /// apart.
    /// </summary>
    [Fact]
    public void Whole_volume_compilation_is_named_after_the_volume()
    {
        var context = new NamingContext(
            new Series { Title = "Berserk" },
            new Chapter { Number = 1m, Volume = 1 },
            new Chapter { Number = 6m, Volume = 1 },
            WholeVolumes: true);

        Assert.Equal("Berserk Vol.1", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Fact]
    public void Compilation_spanning_volumes_names_the_volume_range()
    {
        var context = new NamingContext(
            new Series { Title = "Berserk" },
            new Chapter { Number = 1m, Volume = 1 },
            new Chapter { Number = 12m, Volume = 2 },
            WholeVolumes: true);

        Assert.Equal("Berserk Vol.1-2", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Fact]
    public void Part_of_a_volume_keeps_its_chapter_range()
    {
        // Two files splitting one volume would otherwise both want "Vol.1".
        var context = new NamingContext(
            new Series { Title = "Berserk" },
            new Chapter { Number = 1m, Volume = 1 },
            new Chapter { Number = 3m, Volume = 1 });

        Assert.Equal("Berserk Vol.1 Ch.1-3", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Fact]
    public void Compilation_without_volumes_falls_back_to_the_chapter_range()
    {
        var context = new NamingContext(
            new Series { Title = "Berserk" },
            new Chapter { Number = 1m },
            new Chapter { Number = 6m });

        Assert.Equal("Berserk Ch.1-6", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Fact]
    public void Chapter_number_and_volume_tokens_render_the_span_too()
    {
        var context = new NamingContext(
            new Series { Title = "Berserk" },
            new Chapter { Number = 1m, Volume = 1 },
            new Chapter { Number = 6m, Volume = 2 });

        Assert.Equal("Berserk 001-006 v1-2",
            NamingFormatter.Format("{Series Title} {Chapter Number:000} v{Chapter Volume}", context));
    }

    [Fact]
    public void Group_token_renders_the_scanlation_group()
    {
        var context = Context() with { Group = "Group Name" };

        Assert.Equal("Berserk Vol.3 Ch.24 [Group Name]",
            NamingFormatter.Format("{Series Title} {Chapter VolChap} [{Chapter Group}]", context));
        Assert.Equal("Berserk Vol.3 Ch.24 Group.Name",
            NamingFormatter.Format("{Series Title} {Chapter VolChap} {Chapter.Group}", context));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Group_token_leaves_no_brackets_or_double_spaces_without_a_group(string? group)
    {
        var context = Context() with { Group = group };

        Assert.Equal("Berserk Vol.3 Ch.24",
            NamingFormatter.Format("{Series Title} {Chapter VolChap} [{Chapter Group}]", context));
        Assert.Equal("Berserk Vol.3 Ch.24 Done",
            NamingFormatter.Format("{Series Title} {Chapter VolChap} [{Chapter Group}] Done", context));
        Assert.Equal("Berserk Vol.3 Ch.24",
            NamingFormatter.Format("{Series Title} {Chapter VolChap} - {Chapter Group}", context));
    }

    [Fact]
    public void A_span_of_one_chapter_is_named_like_any_other_chapter()
    {
        var chapter = new Chapter { Number = 24m, Volume = 3 };
        var context = new NamingContext(new Series { Title = "Berserk" }, chapter, chapter);

        Assert.Equal("Berserk Vol.3 Ch.24", NamingFormatter.Format(NamingDefaults.ChapterFormat, context));
    }

    [Fact]
    public void Series_status_author_and_publisher_render_from_the_series()
    {
        var series = new Series
        {
            Title = "Berserk", Status = SeriesStatus.Hiatus,
            AuthorStory = "Miura Kentarou ,  Mori Kouji", Publisher = "Hakusensha, Dark Horse, Panini",
        };
        var context = Context(series);

        Assert.Equal("Berserk [Hiatus] Miura Kentarou, Mori Kouji (Hakusensha)",
            NamingFormatter.Format("{Series Title} [{Series Status}] {Series Author} ({Series Publisher})", context));
    }

    [Fact]
    public void Series_author_falls_back_to_the_artist_and_unknown_values_render_empty()
    {
        var context = Context(new Series { Title = "Berserk", AuthorArt = "Miura Kentarou" });

        Assert.Equal("Berserk Miura Kentarou",
            NamingFormatter.Format("{Series Title} [{Series Status}] {Series Author} ({Series Publisher})", context));
    }

    [Fact]
    public void Chapter_source_release_date_and_tier_render_for_a_chapter()
    {
        var chapter = new Chapter { Number = 24m, Volume = 3, ReleaseDate = new DateTime(2023, 1, 9) };
        var context = Context(chapter: chapter) with { Source = "MangaDex", Tier = QualityTier.Scanlator };

        Assert.Equal("Berserk Vol.3 Ch.24 (2023-01-09) [MangaDex] [Scanlator]",
            NamingFormatter.Format(
                "{Series Title} {Chapter VolChap} ({Chapter ReleaseDate}) [{Chapter Source}] [{Quality Tier}]", context));
    }

    [Fact]
    public void Chapter_source_release_date_and_tier_leave_no_brackets_when_unknown()
    {
        var context = Context() with { Source = " ", Tier = QualityTier.Unknown };

        Assert.Equal("Berserk Vol.3 Ch.24",
            NamingFormatter.Format(
                "{Series Title} {Chapter VolChap} ({Chapter ReleaseDate}) [{Chapter Source}] [{Quality Tier}]", context));
    }

    [Fact]
    public void File_level_tokens_are_empty_in_a_series_folder()
    {
        var context = new NamingContext(new Series { Title = "Berserk" }, Source: "MangaDex", Tier: QualityTier.Official);

        Assert.Equal("Berserk", NamingFormatter.Format("{Series Title} [{Chapter Source}] [{Quality Tier}]", context));
    }

    [Fact]
    public void A_release_date_ignores_the_ambient_culture()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
            var context = Context(chapter: new Chapter { Number = 1m, ReleaseDate = new DateTime(2023, 1, 9) });
            Assert.Equal("2023-01-09", NamingFormatter.Format("{Chapter ReleaseDate}", context));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("Chapter {Chapter Number}", "Chapter 24", "Chapter 24")]
    [InlineData("{SERIES TITLE} Ch.{Chapter Number}", "THE SERIES TITLE'S! Ch.24", "THE SERIES TITLE'S! Ch.24")]
    [InlineData("<Volume {Chapter Volume}, >Chapter {Chapter Number}", "Volume 3, Chapter 24", "Chapter 24")]
    [InlineData("Chapter {Chapter Number}< - {Chapter Title}>", "Chapter 24 - The Chapter Title", "Chapter 24")]
    [InlineData("<{Chapter Title}|Chapter {Chapter Number}>", "The Chapter Title", "Chapter 24")]
    [InlineData("<{Chapter Title}|Vol.{Chapter Volume} Ch.{Chapter Number}|Chapter {Chapter Number}>", "The Chapter Title", "Chapter 24")]
    [InlineData("Ch.{Chapter Number}: {Chapter Title}", "Ch.24: The Chapter Title", "Ch.24")]
    [InlineData("Ch.{Chapter Number} | {Chapter Title}", "Ch.24 | The Chapter Title", "Ch.24")]
    public void Display_format_renders_titled_and_untitled_chapters(string format, string expectedTitled, string expectedUntitled)
    {
        var titled = NamingDefaults.SampleContext();
        var untitled = NamingDefaults.SampleUntitledContext();

        Assert.True(NamingFormatter.TryFormatDisplay(format, titled, out var renderedTitled));
        Assert.Equal(expectedTitled, renderedTitled);

        Assert.True(NamingFormatter.TryFormatDisplay(format, untitled, out var renderedUntitled));
        Assert.Equal(expectedUntitled, renderedUntitled);
    }

    [Fact]
    public void Display_format_preserves_punctuation_and_series_matching_chapter_title()
    {
        var series = new Series { Title = "Re:Zero?" };
        var chapter = new Chapter { Number = 1m, Title = "Re:Zero?" };
        var context = new NamingContext(series, chapter, ForDisplay: true);

        Assert.True(NamingFormatter.TryFormatDisplay("{Series Title}: {Chapter Title}", context, out var result));
        Assert.Equal("Re:Zero?: Re:Zero?", result);
    }

    [Fact]
    public void Display_format_ignores_junk_chapter_title_unless_manually_edited()
    {
        var series = new Series { Title = "ONE-PUNCH MAN" };
        var junk = new Chapter { Number = 1m, Title = "(1r0n)" };
        Assert.Equal("Chapter 1",
            ChapterDisplayTitle.ForKomga("<{Chapter Title}|Chapter {Chapter Number}>", series, junk));
        Assert.Equal("Ch.1", ChapterDisplayTitle.ForKomga(null, series, junk));

        var edited = new Chapter { Number = 1m, Title = "(1r0n)", EditedAt = DateTime.UtcNow };
        Assert.Equal("(1r0n)",
            ChapterDisplayTitle.ForKomga("<{Chapter Title}|Chapter {Chapter Number}>", series, edited));
    }

    [Fact]
    public void Display_format_falls_back_for_oneshots_and_unresolved_identifiers()
    {
        var oneShot = NamingDefaults.SampleOneShotContext();
        Assert.False(NamingFormatter.TryFormatDisplay("Chapter {Chapter Number}", oneShot, out _));
        Assert.Equal("The One-Shot", ChapterDisplayTitle.ForKomga("Chapter {Chapter Number}", oneShot.Series, oneShot.Chapter!));
        Assert.Equal("The One-Shot", ChapterDisplayTitle.ForOpds("Chapter {Chapter Number}", oneShot.Series, oneShot.Chapter!));

        // Volume token is the only chapter identifier and Volume is null -> must not render bare series name.
        var noVol = NamingDefaults.SampleUntitledContext();
        Assert.False(NamingFormatter.TryFormatDisplay("{Series Title} <Vol.{Chapter Volume}>", noVol, out _));
        Assert.Equal("Ch.24", ChapterDisplayTitle.ForKomga("{Series Title} <Vol.{Chapter Volume}>", noVol.Series, noVol.Chapter!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Chapter {Chapter Number}")]
    [InlineData("<{Chapter Title}|Chapter {Chapter Number}>")]
    [InlineData("<Volume {Chapter Volume}, >Chapter {Chapter Number}<: {Chapter Title}>")]
    [InlineData("{Series Title} / Ch.{Chapter Number:000}")]
    public void Valid_display_formats_pass_validation(string format)
    {
        Assert.Empty(NamingFormatter.ValidateDisplay(format));
    }

    [Theory]
    [InlineData("{Series Title}", "error.naming.needsChapterToken")]
    [InlineData("Chapter {Chapter Number} [{Chapter Group}]", "error.naming.tokenNotAllowedInDisplay")]
    [InlineData("Chapter {Chapter Number} [{MalId}]", "error.naming.tokenNotAllowedInDisplay")]
    [InlineData("<{Chapter Title}|>", "error.naming.emptyAlternative")]
    [InlineData("<|{Chapter Number}>", "error.naming.emptyAlternative")]
    [InlineData("Chapter {Chapter Number}\nLine 2", "error.naming.controlCharacters")]
    [InlineData("Just text", "error.naming.noTokens")]
    public void Invalid_display_formats_are_rejected(string format, string expectedError)
    {
        Assert.Contains(NamingFormatter.ValidateDisplay(format), e => e.Key == expectedError);
    }

    [Fact]
    public void Display_format_over_max_length_is_rejected()
    {
        var tooLong = new string('a', NamingFormatter.MaxDisplayFormatLength) + " {Chapter Number}";
        Assert.Contains(NamingFormatter.ValidateDisplay(tooLong), e => e.Key == "error.naming.formatTooLong");
    }

    [Fact]
    public void Display_format_tracks_whether_language_and_series_tokens_actually_rendered()
    {
        var titled = NamingDefaults.SampleContext();
        Assert.True(NamingFormatter.TryFormatDisplay(
            "<{Chapter Title}|Chapter {Chapter Number} [{Chapter Language}]>",
            titled, out var renderedTitled, out var hasLangTitled, out _));
        Assert.Equal("The Chapter Title", renderedTitled);
        Assert.False(hasLangTitled);

        var untitled = NamingDefaults.SampleUntitledContext();
        Assert.True(NamingFormatter.TryFormatDisplay(
            "<{Chapter Title}|Chapter {Chapter Number} [{Chapter Language}]>",
            untitled, out var renderedUntitled, out var hasLangUntitled, out _));
        Assert.Equal("Chapter 24 [en]", renderedUntitled);
        Assert.True(hasLangUntitled);

        var noOriginal = Context(new Series { Title = "Berserk", OriginalTitle = null },
            new Chapter { Number = 1m, Language = "en" });
        Assert.True(NamingFormatter.TryFormatDisplay(
            "<{Series OriginalTitle} - >Chapter {Chapter Number}",
            noOriginal, out var renderedNoOrig, out _, out var hasSeries));
        Assert.Equal("Chapter 1", renderedNoOrig);
        Assert.False(hasSeries);
    }

    [Fact]
    public void Filename_chapter_title_token_keeps_existing_behavior_outside_display_mode()
    {
        var context = Context(chapter: new Chapter { Number = 1m, Title = "(1r0n)" });
        Assert.Equal("Berserk (1r0n)", NamingFormatter.Format("{Series Title} {Chapter Title}", context));
    }
}
