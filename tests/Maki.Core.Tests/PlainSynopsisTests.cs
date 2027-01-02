using Maki.Core.Text;

namespace Maki.Core.Tests;

public class PlainSynopsisTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("  \n ", null)]
    [InlineData("<br>", null)]
    [InlineData("First.\r\n\r\nSecond.", "First. Second.")]
    [InlineData("**Bold** and *italic* and _this_ and __that__", "Bold and italic and this and that")]
    [InlineData("By [Some One](https://example.com/a_(b)) today", "By Some One today")]
    [InlineData("It scored 5* and 1 * 2 * 3, f*ck", "It scored 5* and 1 * 2 * 3, f*ck")]
    [InlineData(@"\[Not a link\] \*nor bold\*", "[Not a link] *nor bold*")]
    [InlineData("One<br />two &amp; <i>three</i>", "One two & three")]
    [InlineData("If a < b then", "If a < b then")]
    [InlineData("See https://example.com/_a_b_ now", "See https://example.com/_a_b_ now")]
    public void Markdown_and_tags_come_off(string? text, string? expected) =>
        Assert.Equal(expected, PlainSynopsis.Of(text, 400));

    [Fact]
    public void A_long_text_is_cut_after_a_whole_word()
    {
        Assert.Equal("One two…", PlainSynopsis.Of("One two, three four", 12));
        Assert.Equal("One two", PlainSynopsis.Of("One two", 7));
    }

    [Theory]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("怪物が世界を飲み込んだあとの物語でありそして")]
    [InlineData("😀😀😀😀😀😀😀😀😀😀😀😀")]
    public void A_text_without_spaces_is_cut_too(string text)
    {
        var cut = PlainSynopsis.Of(text, 10)!;

        Assert.InRange(cut.Length, 9, 10);
        Assert.EndsWith("…", cut, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(cut[^2]));
    }
}
