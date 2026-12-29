using Maki.Core.Configuration;

namespace Maki.Core.Tests;

public class ChapterViewSpecTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void Nothing_usable_reads_as_the_list_everyone_has(string? json) =>
        Assert.Equal(new ChapterViewSpec(false, false, "list"), ChapterViewSpec.Parse(json));

    [Fact]
    public void Round_trips_through_serialize()
    {
        var stored = new ChapterViewSpec(FoldFinished: true, HideUnwanted: true, ShowAs: ChapterViewSpec.Shelf);

        Assert.Equal(stored, ChapterViewSpec.Parse(ChapterViewSpec.Serialize(stored)));
    }

    [Theory]
    [InlineData("""{"foldFinished":true,"showAs":"spiral"}""")]
    [InlineData("""{"foldFinished":true,"showAs":null}""")]
    public void An_unknown_way_to_show_it_is_the_list_and_keeps_the_rest(string json) =>
        Assert.Equal(new ChapterViewSpec(FoldFinished: true), ChapterViewSpec.Parse(json));

    [Fact]
    public void The_setting_belongs_to_a_person() =>
        Assert.True(UserSettingKeys.IsPerUser(SettingKeys.UiChapterView));
}
