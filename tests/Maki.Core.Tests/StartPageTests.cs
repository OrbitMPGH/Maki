namespace Maki.Core.Tests;
public class StartPageTests {
    [Theory] [InlineData("home")]
    [InlineData("library")]
    [InlineData("discover")]
    public void IsValid_accepts_known_pages(string page) => Assert.True(StartPage.IsValid(page));
    [Theory] [InlineData(null)]
    [InlineData("Home")]
    [InlineData("rewind")]
    public void IsValid_rejects_everything_else(string? page) => Assert.False(StartPage.IsValid(page));
}
