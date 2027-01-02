using System.Globalization;
using Maki.Core.Parsing;

namespace Maki.Core.Tests;

public class ChapterNumberParserTests
{
    [Theory]
    [InlineData("10", 10, null, false)]
    [InlineData("10.5", 10.5, null, false)]
    [InlineData("Ch. 10", 10, null, false)]
    [InlineData("Ch.10.5", 10.5, null, false)]
    [InlineData("Chapter 100", 100, null, false)]
    [InlineData("chapter 42.5", 42.5, null, false)]
    [InlineData("#12", 12, null, false)]
    [InlineData("100 - The Ending", 100, null, false)]
    [InlineData("5.5: Extras", 5.5, null, false)]
    [InlineData("Episode 124", 124, null, false)]
    [InlineData("Ep. 7.5", 7.5, null, false)]
    [InlineData("Ch10", 10, null, false)]
    [InlineData("Ch.6,1", 6.1, null, false)]
    [InlineData("6,5", 6.5, null, false)]
    [InlineData("6,5 - Extras", 6.5, null, false)]
    [InlineData("Ch.9,10", 9, null, false)]
    [InlineData("Ch. 1,2", 1.2, null, false)]
    [InlineData("0,1", 0.1, null, false)]
    [InlineData("6,05", 6.05, null, false)]
    [InlineData("Ch.6,10", 6.1, null, false)]
    [InlineData("第12話", 12, null, false)]
    [InlineData("第1話: 第1話", 1, null, false)]
    [InlineData("第 13", 13, null, false)]
    [InlineData("第2.1話", 2.1, null, false)]
    [InlineData("【第14話】ピュアでいられない大谷くん", 14, null, false)]
    [InlineData("ｅｐ．１\u3000こちとらマドンナ", 1, null, false)]
    [InlineData("EP・15 めくるめくって", 15, null, false)]
    [InlineData("第5回", 5, null, false)]
    [InlineData("12話 タイトル", 12, null, false)]
    [InlineData("Chapter ③", 3, null, false)]
    [InlineData("第⑤話", 5, null, false)]
    public void Parses_chapter_numbers(string input, double expected, int? volume, bool oneShot)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Equal((decimal)expected, result.Number);
        Assert.Equal(volume, result.Volume);
        Assert.Equal(oneShot, result.IsOneShot);
    }

    [Theory]
    [InlineData("1巻", 1)]
    [InlineData("第3巻", 3)]
    public void Reads_japanese_volume_labels_as_volumes(string input, int volume)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Null(result.Number);
        Assert.Equal(volume, result.Volume);
        Assert.False(result.IsOneShot);
    }

    [Fact]
    public void A_label_that_only_mentions_a_volume_stays_a_special()
    {
        var result = ChapterNumberParser.Parse("2巻発売記念 特別編");
        Assert.Null(result.Volume);
        Assert.True(result.IsOneShot);
    }

    [Theory]
    [InlineData("ｅｐｉｓｏｄｅ４\u3000制御不能な恋心（２）", 4, 2, 4.2)]
    [InlineData("第13話 一重まぶたの光ちゃん(4)(2)", 13, 2, 13.2)]
    [InlineData("【episode22(2)】キラキラのち、チカチカ", 22, 2, 22.2)]
    [InlineData("第2話①", 2, 1, 2.1)]
    [InlineData("第9話 -1", 9, 1, 9.1)]
    [InlineData("第5話 前編", 5, 1, 5.1)]
    [InlineData("第69話➁　ド派手な初陣", 69, 2, 69.2)]
    [InlineData("第2.5話(1)", 2.5, 1, 2.51)]
    public void Reads_the_part_of_a_split_chapter(string input, double number, int part, double withPart)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Equal((decimal)number, result.Number);
        Assert.Equal(part, result.Part);
        Assert.Equal((decimal)withPart, result.NumberWithPart);
    }

    [Theory]
    [InlineData("第12話")]
    [InlineData("Ch. 10")]
    [InlineData("第14話 ピュアでいられない大谷くん")]
    [InlineData("第3話 2024-05")]
    [InlineData("第5話 Lv(10)")]
    [InlineData("第5話（12）")]
    [InlineData("Ch. 5 - 3 Little Pigs")]
    [InlineData("Ch. 10-11")]
    public void A_whole_chapter_has_no_part(string input)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Null(result.Part);
        Assert.NotNull(result.Number);
        Assert.Equal(result.Number, result.NumberWithPart);
    }

    [Theory]
    [InlineData("第一章　最初の村", 1)]
    [InlineData("第６章", 6)]
    [InlineData("第十話", 10)]
    [InlineData("第二十九章　フィッシュフライ④", 29.4)]
    [InlineData("第二十八章　ミリア⑨", 28.9)]
    [InlineData("第二十八章　ミリア⑩", 28.91)]
    [InlineData("第二十八章　ミリア⑬", 28.94)]
    [InlineData("第二十八章　ミリア⑱", 28.99)]
    [InlineData("第二十八章　ミリア⑲", 28.991)]
    [InlineData("第二十八章　ミリア⑳", 28.992)]
    [InlineData("第百二十三章 前編", 123.1)]
    public void Reads_a_section_label(string input, double withPart)
    {
        Assert.Equal((decimal)withPart, ChapterNumberParser.ParseSection(input).NumberWithPart);
    }

    [Theory]
    [InlineData("第二三章")]
    [InlineData("最終章")]
    [InlineData("特別編 第二章の思い出")]
    [InlineData(null)]
    public void A_label_without_one_section_number_is_not_read_as_a_section(string? input)
    {
        Assert.Null(ChapterNumberParser.ParseSection(input).NumberWithPart);
    }

    [Fact]
    public void A_section_label_stays_unnumbered_for_the_sources_that_do_not_ask()
    {
        Assert.Null(ChapterNumberParser.Parse("第二十九章　フィッシュフライ④").Number);
    }

    [Fact]
    public void A_numbered_part_under_a_part_word_is_the_hundredths()
    {
        var result = ChapterNumberParser.Parse("第60話 後編②　エリオール大森林の永久凍土");
        Assert.Equal(3, result.Part);
        Assert.Equal(2, result.SubPart);
        Assert.Equal(60.32m, result.NumberWithPart);
    }

    [Theory]
    [InlineData("Vol.3 Ch.24", 24, 3)]
    [InlineData("Vol. 3 Chapter 24.5", 24.5, 3)]
    [InlineData("Volume 2 Ch. 8", 8, 2)]
    [InlineData("第3巻 第24話", 24, 3)]
    public void Parses_embedded_volumes(string input, double number, int volume)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Equal((decimal)number, result.Number);
        Assert.Equal(volume, result.Volume);
    }

    [Fact]
    public void Parses_uppercase_keywords_under_turkish_culture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var result = ChapterNumberParser.Parse("EPISODE 12");
            Assert.Equal(12m, result.Number);
            Assert.False(result.IsOneShot);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("Oneshot")]
    [InlineData("One-shot")]
    [InlineData("one shot")]
    public void Detects_oneshots(string input)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.True(result.IsOneShot);
        Assert.Null(result.Number);
    }

    [Fact]
    public void Separate_volume_string_is_used()
    {
        var result = ChapterNumberParser.Parse("24", "3");
        Assert.Equal(24m, result.Number);
        Assert.Equal(3, result.Volume);
    }

    [Fact]
    public void Null_chapter_with_volume_is_not_oneshot()
    {
        var result = ChapterNumberParser.Parse(null, "2");
        Assert.Null(result.Number);
        Assert.Equal(2, result.Volume);
        Assert.False(result.IsOneShot);
    }

    [Fact]
    public void Null_chapter_without_volume_is_oneshot()
    {
        var result = ChapterNumberParser.Parse(null);
        Assert.True(result.IsOneShot);
    }

    [Theory]
    [InlineData("Chapters")]
    [InlineData("Episodes 5")]
    [InlineData("1,000")]
    public void Keywords_with_more_letters_and_thousands_separators_are_not_chapter_numbers(string label)
    {
        var result = ChapterNumberParser.Parse(label);
        Assert.Null(result.Number);
    }

    [Theory]
    [InlineData("Vol. 3 Extras", 3)]
    public void Unparseable_text_with_a_volume_is_a_volume_row_not_a_oneshot(string label, int volume)
    {
        var result = ChapterNumberParser.Parse(label);
        Assert.Null(result.Number);
        Assert.Equal(volume, result.Volume);
        Assert.False(result.IsOneShot);
    }

    [Fact]
    public void Unparseable_text_falls_back_to_oneshot()
    {
        var result = ChapterNumberParser.Parse("Special Extra Bonus");
        Assert.True(result.IsOneShot);
        Assert.Null(result.Number);
    }

    [Fact]
    public void Overflowing_embedded_volume_is_treated_as_no_volume()
    {
        var result = ChapterNumberParser.Parse("Vol.99999999999999999999 Ch.24");
        Assert.Equal(24m, result.Number);
        Assert.Null(result.Volume);
    }

    [Fact]
    public void Overflowing_separate_volume_string_is_treated_as_no_volume()
    {
        var result = ChapterNumberParser.Parse("24", "99999999999999999999");
        Assert.Equal(24m, result.Number);
        Assert.Null(result.Volume);
    }

    [Theory]
    [InlineData("https://www.topmanhua.fan/manhua/anjo/chapter-225", "225")]
    [InlineData("https://toonily.com/serie/secret-class/chapter-242/", "242")]
    [InlineData("https://toonily.com/serie/secret-class/chapter-12-5/", "12.5")]
    [InlineData("https://www.topmanhua.fan/manhua/dandadan/chapter-111.1", "111.1")]
    [InlineData("7991/one-piece-chapter-1187", "1187")]
    [InlineData("chapter-652", "652")]
    [InlineData("https://mangakatana.com/manga/slug.123/c1050.5", "1050.5")]
    [InlineData("7992/one-piece-oneshot", null)]
    [InlineData("https://mangadex.org/chapter/0b1f5e0e-3c0e-4a7d-9d4e-000000000000", null)]
    [InlineData("chapter-99999999999999999999999999999999", null)]
    [InlineData(null, null)]
    public void Slug_number_is_read_from_the_end_of_a_chapter_url(string? url, string? expected) =>
        Assert.Equal(expected is null ? null : decimal.Parse(expected, CultureInfo.InvariantCulture),
            ChapterNumberParser.FromSlug(url));

    [Fact]
    public void A_title_only_label_takes_its_number_from_the_slug()
    {
        var result = ChapterNumberParser.Parse("Anna-chan Can't Study").OrSlugNumber("/manhua/anjo/chapter-224");
        Assert.Equal(224m, result.Number);
        Assert.False(result.IsOneShot);
    }

    [Fact]
    public void A_numbered_label_wins_over_the_slug()
    {
        var result = ChapterNumberParser.Parse("Chapter 10").OrSlugNumber("/chapter-11");
        Assert.Equal(10m, result.Number);
    }

    // \d matches any Unicode digit but decimal.Parse only takes ASCII, so these used to throw.
    [Theory]
    [InlineData("\u0661\u0662")]
    [InlineData("Ch. \u0661\u0662")]
    [InlineData("\u0661\u0662 - Title")]
    public void Non_ascii_digits_read_as_unnumbered_rather_than_throwing(string label)
    {
        var result = ChapterNumberParser.Parse(label);
        Assert.Null(result.Number);
        Assert.True(result.IsOneShot);
    }

    [Theory]
    [InlineData("\uFF11\uFF12", 12)]
    [InlineData("Ch. \uFF11\uFF12", 12)]
    [InlineData("\uFF23\uFF48. \uFF11\uFF10.\uFF15", 10.5)]
    public void Fullwidth_digits_read_as_their_ascii_number(string label, double expected)
    {
        var result = ChapterNumberParser.Parse(label);
        Assert.Equal((decimal)expected, result.Number);
        Assert.False(result.IsOneShot);
    }

    [Fact]
    public void A_fullwidth_volume_string_is_read()
    {
        Assert.Equal(3, ChapterNumberParser.Parse("12", "\uFF13").Volume);
    }

    [Theory]
    [InlineData("１【電子限定特典付き】", 1)]
    [InlineData("スタジオカバナ９【電子限定特典付き】", 9)]
    [InlineData("(1)【電子限定特典付】", 1)]
    [InlineData("(Volume) 隣のステラ（１）", 1)]
    public void Reads_ebook_volume_editions_as_volumes(string input, int volume)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Null(result.Number);
        Assert.Equal(volume, result.Volume);
        Assert.False(result.IsOneShot);
    }

    [Theory]
    [InlineData("隣のステラ（２）")]
    [InlineData("（４）")]
    [InlineData("twinkle episode ナイト")]
    [InlineData("12【期間限定無料】")]
    public void A_title_with_a_bracketed_number_and_no_marker_is_not_a_volume(string input)
    {
        var result = ChapterNumberParser.Parse(input);
        Assert.Null(result.Volume);
        Assert.True(result.IsOneShot);
    }

    [Fact]
    public void A_chapter_with_a_bonus_note_stays_a_chapter()
    {
        var result = ChapterNumberParser.Parse("第3話【電子限定特典付き】");
        Assert.Equal(3m, result.Number);
        Assert.Null(result.Volume);
    }
}
