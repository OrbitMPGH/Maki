using Maki.Api.Configuration;

namespace Maki.Api.Tests;

public class AppPathsHomeTests
{
    [Theory]
    [InlineData("~/.config/Maki", true)]
    [InlineData("~", true)]
    [InlineData("/config", false)]
    [InlineData("~backup/Maki", false)]
    public void A_leading_tilde_is_the_home_folder(string configured, bool expands)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(expands ? home + configured[1..] : configured, AppPaths.ExpandHome(configured));
    }

    [Fact]
    public void A_user_without_a_home_folder_is_told_and_the_root_as_home_adds_no_second_slash()
    {
        Assert.Throws<InvalidOperationException>(() => AppPaths.ExpandHome("~/.config/Maki", ""));
        Assert.Equal("/.config/Maki", AppPaths.ExpandHome("~/.config/Maki", "/"));
        Assert.Equal("/config", AppPaths.ExpandHome("/config", ""));
    }
}
