using Maki.Sources.Common;

namespace Maki.Sources.Tests;

public class ChapterSubtitleTests
{
    [Theory]
    [InlineData("Chapter 31.1: Twitter Extras", "Twitter Extras")]
    [InlineData("Chapter 129.5 - Hiatus Notice", "Hiatus Notice")]
    [InlineData("Vol. 2 Ch. 5 -  Two\n  Lines", "Two Lines")]
    [InlineData("Chapter 5: 100 Days", "100 Days")]
    [InlineData("Chapter 30", null)]
    [InlineData("Chapter 12-13", null)]
    [InlineData("Chapter 12 - 13", null)]
    [InlineData("Chapter 12 - Chapter 12", null)]
    [InlineData("Side Story 21 - The End", null)]
    public void Reads_the_title_after_the_number(string label, string? expected) =>
        Assert.Equal(expected, ChapterSubtitle.Of(label));
}
