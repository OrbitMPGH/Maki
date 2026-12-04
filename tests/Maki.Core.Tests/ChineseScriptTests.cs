using Maki.Core.Scrobbling;
using Maki.Core.Text;

namespace Maki.Core.Tests;

public class ChineseScriptTests
{
    [Theory]
    [InlineData("名偵探柯南", "名侦探柯南")]
    [InlineData("鬼滅之刃", "鬼灭之刃")]
    [InlineData("進擊的巨人", "进击的巨人")]
    [InlineData("名侦探柯南", "名侦探柯南")]
    [InlineData("One Piece", "One Piece")]
    public void Writes_traditional_as_simplified(string text, string simplified)
    {
        Assert.Equal(simplified, ChineseScript.ToSimplified(text));
    }

    [Fact]
    public void Writes_simplified_as_traditional()
    {
        Assert.Equal("名偵探柯南", ChineseScript.ToTraditional("名侦探柯南"));
    }

    [Fact]
    public void Variants_keep_the_text_first_and_add_only_other_forms()
    {
        Assert.Equal(["名偵探柯南", "名侦探柯南"], ChineseScript.Variants("名偵探柯南"));
        Assert.Equal(["名侦探柯南", "名偵探柯南"], ChineseScript.Variants("名侦探柯南"));
        Assert.Equal(["Berserk"], ChineseScript.Variants("Berserk"));
    }

    [Fact]
    public void Text_without_han_comes_back_as_the_same_string()
    {
        const string text = "Hajime no Ippo";

        Assert.Same(text, ChineseScript.ToSimplified(text));
    }

    [Fact]
    public void Traditional_and_simplified_titles_match_as_one()
    {
        Assert.Equal(1, ScrobbleMatching.TitleSimilarity("名偵探柯南", "名侦探柯南"));
        Assert.Equal(ScrobbleMatching.NormalizeTitle("名偵探柯南"), ScrobbleMatching.NormalizeTitle("名侦探柯南"));
    }
}
