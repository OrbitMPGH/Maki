using Maki.Core.Parsing;

namespace Maki.Core.Tests;

/// <summary>File names other library managers were reported to misread, and the ordinary names beside them.</summary>
public class ReleaseNameParserReportedNamesTests
{
    private static readonly NameParsingProfile Korean = new(["ko"]);

    [Theory]
    // The number first
    [InlineData("Series Volume 24 Episode 223.cbz", 223, 24)]
    [InlineData("001 Title.cbz", 1, null)]
    [InlineData("001 - Series Name.cbz", 1, null)]
    [InlineData("289 - The Light At The End (1968).cbr", 289, null)]
    [InlineData("167 - La battaglia finale - 1° Parte.zip", 167, null)]
    [InlineData("Soulmate - 01. Time Travel!.cbz", 1, null)]
    // The series' title holds a marker of its own
    [InlineData("ReZERO -Starting Life in Another World-, Chapter 4 The Sanctuary and the Witch of Greed Ch.10.cbz", 10, null)]
    [InlineData("ReZERO -Starting Life in Another World-, Chapter 4 The Sanctuary and the Witch of Greed Vol.2 Ch.10.cbz", 10, 2)]
    [InlineData("ReZERO -Starting Life in Another World-, Chapter 4 The Sanctuary and the Witch of Greed Vol.1.cbz", null, 1)]
    [InlineData("ReZERO Chapter 4 The Sanctuary and the Witch of Greed Chapter 10.cbz", 10, null)]
    [InlineData("Berserk Chapter 12 - The Black Swordsman Returns Vol. 2.cbz", 12, 2)]
    [InlineData("Berserk Chapter 12 - The Long Road to Chapter 40.cbz", 12, null)]
    [InlineData("Umineko When They Cry Episode 1 - Legend of the Golden Witch v01.cbz", null, 1)]
    [InlineData("Umineko When They Cry Episode 1 - Legend of the Golden Witch v02.cbz", null, 2)]
    [InlineData("Umineko When They Cry Episode 1 - Legend of the Golden Witch c012.cbz", 12, null)]
    [InlineData("Title Episode 1 - Arc v02.cbz", null, 2)]
    [InlineData("Berserk Episode 12 - The Black Swordsman v2.cbz", 12, 2)]
    [InlineData("Solo Leveling Episode 110 Finale v2.cbz", 110, 2)]
    [InlineData("Tower of God Episode 5 The End v2.cbz", 5, 2)]
    [InlineData("Title Episode 1 Arc v02.cbz", null, 2)]
    [InlineData("Series Episode 12 v02.cbz", 12, 2)]
    [InlineData("Series Episode 12 Vol. 2.cbz", 12, 2)]
    [InlineData("Series Episode 12 - The Long Night.cbz", 12, null)]
    [InlineData("My #1 Fan v05.cbz", null, 5)]
    [InlineData("My #1 Fan - v05.cbz", null, 5)]
    [InlineData("My #1 Fan 012.cbz", 12, null)]
    [InlineData("My #1 Fan 012a.cbz", 12.1, null)]
    [InlineData("Batman #7 Part 2.cbz", 7, null)]
    [InlineData("Batman #012 Part 02.cbz", 12, null)]
    [InlineData("Batgirls #7 v2.cbz", 7, 2)]
    [InlineData("DC vs Vampires World War V 001 (2024).cbr", 1, null)]
    // Letters behind the number
    [InlineData("Series Ch.10a.cbz", 10.1, null)]
    [InlineData("Series Ch.10b.cbz", 10.2, null)]
    [InlineData("Series Ch.397bis.cbz", 397.2, null)]
    [InlineData("Series Ch.10A.cbz", 10.1, null)]
    [InlineData("My Series (c010a).cbz", 10.1, null)]
    [InlineData("Series Episode ½.cbz", 0.5, null)]
    // A decimal volume is none of the whole ones, whatever stands behind it
    [InlineData("Naruto (v04.5).cbz", null, null)]
    [InlineData("Naruto v04.5-Digital.cbz", null, null)]
    [InlineData("Batman Omnibus #1.cbz", null, 1)]
    [InlineData("Series 12a.cbz", 12.1, null)]
    // A second scan
    [InlineData("Series Ch. 12 v2.cbz", 12, null)]
    [InlineData("Series 012 v2.cbz", 12, null)]
    [InlineData("Series Ch. 12-15 v2.cbz", 12, null)]
    [InlineData("Mob Psycho 100 v2.cbz", null, 2)]
    [InlineData("Series c012 v02.cbz", 12, 2)]
    [InlineData("Series Episode 12 v2.cbz", 12, null)]
    [InlineData("Series Episode-223.cbz", 223, null)]
    // Brackets that say something else
    [InlineData("(C90) [Author] Title.cbz", null, null)]
    [InlineData("[C97] Title.cbz", null, null)]
    [InlineData("Title (c1fi7).cbz", null, null)]
    [InlineData("Title (between chapter 083 and ch084) SP11.cbz", null, null)]
    [InlineData("My Series (c097).cbz", 97, null)]
    // Western numbering
    [InlineData("Batgirls - #007 - One Way Or Another, Part 1 of 2.cbz", 7, null)]
    [InlineData("Series v02 - Issue 001 - Chapter 9 Redemption.cbz", 9, 2)]
    [InlineData("Series #5 (2023) Vol. 2.cbz", 5, 2)]
    [InlineData("Series Volume #1.cbz", null, 1)]
    [InlineData("Series Omnibus 1.cbz", null, 1)]
    [InlineData("Batman One-Shot #1.cbz", null, null)]
    [InlineData("Batman Annual 2.cbz", null, null)]
    [InlineData("Pokémon Special 12.cbz", 12, null)]
    // Half volumes are not the volume before them
    [InlineData("Naruto v04.5.cbz", null, null)]
    [InlineData("Naruto Vol. 4.5 (Digital).cbz", null, null)]
    [InlineData("vol_2.10.zip", null, null)]
    [InlineData("Series.Name.v01.2024.Digital-GRP.cbz", null, 1)]
    // The hash Mihon writes
    [InlineData("Group_Title 16_abc1ef.cbz", 16, null)]
    [InlineData("Title 16_012345.cbz", 16, null)]
    [InlineData("Vol.1_c48a1b.cbz", null, 1)]
    [InlineData("Group_Chapter 16_abcdef.cbz", 16, null)]
    [InlineData("My_Series_c00012.cbz", 12, null)]
    [InlineData("Liar-Game-chapter-008.cbz", 8, null)]
    [InlineData("Series Ch. ½.cbz", 0.5, null)]
    [InlineData("Series #1½.cbz", 1.5, null)]
    [InlineData("Ranma ½ 003.cbz", 3, null)]
    // Titles that start with a number
    [InlineData("7 Seeds.cbz", null, null)]
    [InlineData("100 Bullets.cbz", null, null)]
    [InlineData("2001 - A Space Odyssey.cbz", null, null)]
    public void Reported_name(string name, object? number, int? volume)
    {
        var parsed = ReleaseNameParser.ParseFileName(name, NameParsingProfile.Default);
        Assert.Equal((number is null ? (decimal?)null : Convert.ToDecimal(number), volume), (parsed.Number, parsed.Volume));
    }

    [Theory]
    [InlineData("주술회전 1.5권.cbz", null)]
    [InlineData("주술회전 5권.cbz", 5)]
    public void Korean_half_volume(string name, int? volume) =>
        Assert.Equal(volume, ReleaseNameParser.ParseFileName(name, Korean).Volume);

    [Theory]
    [InlineData("Ch. 12a", 12.1)]
    [InlineData("12b", 12.2)]
    [InlineData("Ch.397bis", 397.2)]
    [InlineData("Ch. 1½", 1.5)]
    [InlineData("Ch. ½", 0.5)]
    [InlineData("Ch. 12 A new day", 12)]
    [InlineData("Chapter 12 - a new day", 12)]
    public void Source_label(string label, double number) =>
        Assert.Equal((decimal)number, ChapterNumberParser.Parse(label).NumberWithPart);

    [Theory]
    [InlineData("Rent-A-(Really Shy!)-Girlfriend v01 (2022) (Digital) (danke-Empire)", "Rent-A-(Really Shy!)-Girlfriend", "danke-Empire")]
    [InlineData("Karakai Jouzu no (Moto) Takagi-san v01-22 (Digital)", "Karakai Jouzu no (Moto) Takagi-san", null)]
    [InlineData("[Oshi no Ko] v01 (2023) (Digital) (1r0n)", "Oshi no Ko", "1r0n")]
    [InlineData("[Oshi No Ko] - v01", "Oshi No Ko", null)]
    [InlineData("Citrus+ v01-06 (Digital)", "Citrus+", null)]
    [InlineData("Naruto v01-06 + 049-057 (Digital)", "Naruto", null)]
    [InlineData("Naruto (Viz) v01-06 (Digital)", "Naruto", "Viz")]
    [InlineData("[Oshi no Ko] 001", "Oshi no Ko", null)]
    [InlineData("[Oshi no Ko] 01-16 (Digital)", "Oshi no Ko", null)]
    [InlineData("[Group] 86 v01", "86", "Group")]
    [InlineData("からかい上手の(元)高木さん v01", "からかい上手の(元)高木さん", null)]
    [InlineData("Naruto (Digital) (Viz) Colored v01", "Naruto Colored", "Viz")]
    [InlineData("[Group] Naruto (Color) The Movie v01", "Naruto The Movie", "Group")]
    public void Title_in_brackets(string release, string title, string? group)
    {
        var parsed = ReleaseTitleParser.Parse(release, NameParsingProfile.Default);
        Assert.Equal((title, group), (Assert.Single(parsed.TitleCandidates), parsed.Group));
    }

    [Theory]
    [InlineData("[Oshi no Ko] (2020)", "[Oshi no Ko]")]
    [InlineData("[Oshi no Ko] v01-16 (2020-2024) (Digital) (1r0n)", "[Oshi no Ko]")]
    [InlineData("[Oshi no Ko]", "[Oshi no Ko]")]
    [InlineData("[Oshi no Ko] 01-16", "[Oshi no Ko]")]
    [InlineData("[Group] 86", "86")]
    [InlineData("Rent-A-(Really Shy!)-Girlfriend (Digital)", "Rent-A-(Really Shy!)-Girlfriend")]
    [InlineData("Naruto (1999) (Digital)", "Naruto")]
    public void Folder_title_in_brackets(string folder, string title) =>
        Assert.Equal(title, ReleaseNameParser.CleanFolderTitle(folder));

    [Fact]
    public void A_release_of_a_half_volume_does_not_span_the_whole_one()
    {
        var parsed = ReleaseTitleParser.Parse("Naruto v04.5 (Digital)", NameParsingProfile.Default);
        Assert.Equal(new NumberRange(4.5m, 4.5m), parsed.Span.Volumes);
        Assert.Equal("Naruto", Assert.Single(parsed.TitleCandidates));
    }
}
