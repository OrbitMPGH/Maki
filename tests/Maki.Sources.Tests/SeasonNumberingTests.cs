using Maki.Core.Parsing;
using Maki.Core.Sources;
using Maki.Sources.Common;
using Maki.Sources.WeebCentral;

namespace Maki.Sources.Tests;

/// <summary>Series whose chapter numbers start over with every season.</summary>
public class SeasonNumberingTests
{
    [Theory]
    [InlineData("S2 - Chapter 54", 54, 2)]
    [InlineData("[Season 3] Ep. 1", 1, 3)]
    [InlineData("Season 1 Episode 7", 7, 1)]
    [InlineData("S.2 Vol.4 Ch.3", 3, 4)]
    [InlineData("S2 Vol.4 Ch.3", 3, 4)]
    [InlineData("S.2 - Chapter 3", 3, 2)]
    [InlineData("Chapter 5", 5, null)]
    [InlineData("Boss 2 - Chapter 5", 5, null)]
    public void A_season_in_front_of_the_chapter_is_its_volume(string label, int number, int? volume)
    {
        var parsed = ChapterNumberParser.Parse(label);
        Assert.Equal((number, volume), (parsed.Number, parsed.Volume));
    }

    [Fact]
    public void Every_season_keeps_its_chapters()
    {
        var labels = new[] { (Season: 3, Last: 61), (Season: 2, Last: 63), (Season: 1, Last: 64) }
            .SelectMany(s => Enumerable.Range(1, s.Last).Reverse().Select(n => $"S{s.Season} - Chapter {n}"));
        var listed = SourceChapterList.Normalize(labels.Select((label, i) =>
        {
            var parsed = WeebCentralSource.ParseLabel(label);
            return new SourceChapter("weebcentral", "x", $"{i}", label, parsed.Number, parsed.Volume, null, Language: "en", null, "");
        }));

        Assert.Equal(188, listed.Count);
    }

    [Theory]
    [InlineData("Prologue 1")]
    [InlineData("Side Story 3")]
    [InlineData("S2 - Prologue 1")]
    public void A_numbered_prologue_is_not_a_chapter(string label) => Assert.Null(WeebCentralSource.ParseLabel(label).Number);

    [Fact]
    public void Episodes_before_season_2_are_season_1()
    {
        Assert.Equal([(1m, 1), (2m, 1), (1m, 2)], EpisodeTitles.Numbers(["Episode 1", "Episode 2", "S2 Episode 1"]));
        Assert.Equal([(1m, null), (2m, null)], EpisodeTitles.Numbers(["Episode 1", "Episode 2"]));
        Assert.Equal([(null, null), (1m, 1)], EpisodeTitles.Numbers(["Trailer", "S1 Episode 1"]));
    }
}
