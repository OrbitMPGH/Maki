using Maki.Core.Recommendations;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>What a typed request is read as before anything is searched.</summary>
public class SearchRequestTests
{
    private const int Year = 2026;

    [Theory]
    [InlineData("something like berserk but shorter", "berserk but shorter")]
    [InlineData("manga similar to vinland saga", "vinland saga")]
    [InlineData("if i liked monster what should i read", "monster")]
    [InlineData("webtoons like tower of god", "tower of god")]
    [InlineData("i just finished vagabond, what next", "vagabond")]
    public void Parse_ReadsTheTitlesToResemble(string query, string expected) =>
        Assert.Equal(expected, SearchRequest.Parse(query, Year).LikeText);

    [Theory]
    [InlineData("a boy who looks like a girl")]
    [InlineData("a hero who acts like a villain")]
    [InlineData("they just like each other")]
    [InlineData("love my cat-like classmate")]
    public void Parse_LeavesAComparisonInsideAStoryAlone(string query) =>
        Assert.Null(SearchRequest.Parse(query, Year).LikeText);

    [Theory]
    [InlineData("other manga by the author of monster", "monster")]
    [InlineData("vinland saga author other works", "vinland saga")]
    public void Parse_ReadsWhoseWorksAreAsked(string query, string expected) =>
        Assert.Equal(expected, SearchRequest.Parse(query, Year).WorksOf);

    [Fact]
    public void ReadFacts_TakesTheFactsOutOfTheText()
    {
        var facts = SearchRequest.ReadFacts("completed romance manhwa from the 2010s with over 100 chapters", Year);

        Assert.Equal("romance", facts.Text);
        Assert.Equal(["manhwa"], facts.Types!);
        Assert.Equal(["completed"], facts.Statuses!);
        Assert.Equal((2010, 2019), (facts.YearMin, facts.YearMax));
        Assert.Equal(100, facts.MinChapters);
        Assert.False(facts.Vague);
    }

    [Theory]
    [InlineData("horror from the 90s", 1990, 1999)]
    [InlineData("horror before 2005", null, 2004)]
    [InlineData("horror after 2015", 2015, null)]
    [InlineData("horror from 2012", 2012, 2012)]
    [InlineData("early 2000s horror", 2000, 2004)]
    public void ReadFacts_ReadsYears(string query, int? from, int? to)
    {
        var facts = SearchRequest.ReadFacts(query, Year);

        Assert.Equal((from, to), (facts.YearMin, facts.YearMax));
    }

    [Theory]
    [InlineData("a short haired girl")]
    [InlineData("an old man and his dog")]
    [InlineData("a new school")]
    [InlineData("he finds his long lost brother")]
    [InlineData("the web novel only he finished")]
    public void ReadFacts_LeavesPeopleAndPlacesAlone(string query) =>
        Assert.False(SearchRequest.ReadFacts(query, Year).HasFacts);

    [Theory]
    [InlineData("best friends", false)]
    [InlineData("feel good", false)]
    [InlineData("best romance", true)]
    public void ReadFacts_ReadsBestOnlyAsAWishForGoodSeries(string query, bool best) =>
        Assert.Equal(best, SearchRequest.ReadFacts(query, Year).Best);

    [Fact]
    public void Narrow_KeepsTheReadersOwnFilters()
    {
        var narrowed = SearchRequest.ReadFacts("completed manhwa after 2015", Year)
            .Narrow(new RecommendationFilters(Types: ["manga"], YearMin: 2020));

        Assert.Equal(["manga"], narrowed.Types!);
        Assert.Equal(2020, narrowed.YearMin);
        Assert.Equal(["completed"], narrowed.Statuses!);
    }

    [Theory]
    [InlineData("Attack on Titan", "aot")]
    [InlineData("Fullmetal Alchemist: Brotherhood", "fab")]
    [InlineData("Houseki no Kuni", "hnk")]
    [InlineData("Houseki no Kuni", "hk")]
    public void Initials_CountWithAndWithoutSmallWords(string title, string expected) =>
        Assert.Contains(expected, DescriptiveSearcher.Initials(title));

    [Theory]
    [InlineData("romance with samurais", "Romance", "Samurai")]
    [InlineData("something with yuri and samurai please", "Yuri", "Samurai")]
    public void Themes_ReadNamesAndSkipRequestWording(string text, params string[] names)
    {
        var reading = Vocabulary().Read(text);

        Assert.Empty(reading.Unread);
        Assert.Equal(names, reading.Rules.Select(r => r.Terms[0].Name));
    }

    [Fact]
    public void Themes_ReadReadersWordsForATheme()
    {
        var reading = Vocabulary().Read("gl");

        Assert.Equal("Yuri", Assert.Single(Assert.Single(reading.Rules).Terms).Name);
        Assert.Empty(reading.Written);
    }

    [Fact]
    public void Themes_JoinedByOrAreOneRule()
    {
        var rule = Assert.Single(Vocabulary().Read("yuri or romance").Rules);

        Assert.Equal(CatalogueRules.Any, rule.Mode);
        Assert.Equal(["Yuri", "Romance"], rule.Terms.Select(t => t.Name));
    }

    [Fact]
    public void Themes_KeepWordsTheyDoNotKnow() =>
        Assert.Equal(["lighthouse"], Vocabulary().Read("romance in a lighthouse").Unread);

    private static ThemeVocabulary Vocabulary() => new(
        [Tag("Samurai"), Tag("Yuri")], ["Romance"]);

    private static TagInfo Tag(string name) => new(name, 10, false);
}
