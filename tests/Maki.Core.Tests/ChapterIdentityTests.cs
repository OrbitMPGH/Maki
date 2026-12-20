using Maki.Core.Entities;
using Maki.Core.Sources;

namespace Maki.Core.Tests;

public class ChapterIdentityTests
{
    private static SourceChapter Unnumbered(string label) =>
        new("test", "series-1", label, label, null, null, null, "en", null);

    [Fact]
    public void Untitled_Unnumbered_Chapter_Matches_On_Its_Label()
    {
        var special = new Chapter { Number = null, IsOneShot = true, Title = "Special", Language = "en" };

        Assert.True(ChapterIdentity.Matches(special, Unnumbered("special")));
        Assert.False(ChapterIdentity.Matches(special, Unnumbered("Extra")));
    }

    [Fact]
    public void Labelled_Leaves_Numbered_And_Titled_Chapters_Alone()
    {
        var numbered = Unnumbered("Chapter 3") with { Number = 3m };
        var titled = Unnumbered("Extra") with { Title = "Afterword" };

        Assert.Null(ChapterIdentity.Labelled(numbered).Title);
        Assert.Equal("Afterword", ChapterIdentity.Labelled(titled).Title);
        Assert.Equal("Extra", ChapterIdentity.Labelled(Unnumbered(" Extra ")).Title);
    }

    [Fact]
    public void A_whole_volume_file_matches_the_volume_entry_of_its_volume_only()
    {
        var volume = Unnumbered("Title v02") with { Volume = 2, WholeVolume = true };
        var entry = new Chapter { Number = null, Volume = 2, IsOneShot = false, Language = "en" };

        Assert.True(volume.IsVolumeEntry);
        Assert.Null(ChapterIdentity.Labelled(volume).Title);
        Assert.True(ChapterIdentity.Matches(entry, volume));
        Assert.False(ChapterIdentity.Matches(new Chapter { Volume = 3, Language = "en" }, volume));
        Assert.False(ChapterIdentity.Matches(new Chapter { Volume = 2, IsOneShot = true, Title = "Title v02", Language = "en" }, volume));
    }

    [Theory]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("pt-BR", "pt-br")]
    [InlineData("zh", "zh-Hans")]
    [InlineData("zh-Hans", "zh")]
    [InlineData("EN", "en")]
    public void A_stored_chapter_matches_the_same_language_spelled_differently(string stored, string listed)
    {
        var chapter = new Chapter { Number = 5m, Language = stored };
        var sourceChapter = Unnumbered("5") with { Number = 5m, Language = listed };

        Assert.True(ChapterIdentity.Matches(chapter, sourceChapter));
    }

    [Fact]
    public void A_different_language_still_does_not_match()
    {
        var chapter = new Chapter { Number = 5m, Language = "pt-br" };
        var sourceChapter = Unnumbered("5") with { Number = 5m, Language = "pt" };

        Assert.False(ChapterIdentity.Matches(chapter, sourceChapter));
    }
}
