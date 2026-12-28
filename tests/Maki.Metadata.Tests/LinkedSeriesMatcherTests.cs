using Maki.Core.Entities;
using Maki.Metadata.Catalogue;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public sealed class LinkedSeriesMatcherTests : IDisposable
{
    private readonly DumpDbBuilder _dump = new();

    public void Dispose() => _dump.Dispose();

    private Task<LinkedSeriesMatch> MatchAsync(string title, string[] names, string rating = ContentRating.Pornographic)
    {
        _dump.BuildSearchIndex();
        var options = new MangaBakaDumpOptions(_dump.Path, Path.GetDirectoryName(_dump.Path)!);
        return new LinkedSeriesMatcher(
            new MangaBakaLocalStore(options, NullLogger<MangaBakaLocalStore>.Instance),
            new CatalogueIndexCache(options, NullLogger<CatalogueIndexCache>.Instance)).MatchAsync(title, names, rating);
    }

    [Fact]
    public async Task A_title_the_catalogue_lacks_is_found_by_its_credits()
    {
        // The case behind this: a scanlator's own English title, on no catalogue entry.
        _dump.AddSeries(1, "Establishing an Isekai Harem With a Single Magic Wand", contentRating: "erotica",
                authorsJson: """["Kame Ranppa Hi"]""", artistsJson: """["Typhoon no Me"]""",
                titlesJson: """[{"language":"en","title":"I work at the Magic Girls' Academy's shop"}]""")
            .AddSeries(2, "Another Work", contentRating: "erotica", popularity: 1, authorsJson: """["Typhoon no Me"]""")
            .AddSeries(3, "I Work at a Magical Store", popularity: 1, authorsJson: """["Someone Else"]""");

        var match = await MatchAsync(
            "I Work at a Magical Girls' Academy Store, but I'm the \"Harem Teacher\" Summoned from Another World",
            ["Typhoon no Me", "Kame Ranppa Hi"]);

        Assert.False(match.Certain);
        Assert.Equal(1, match.Ids[0]);
        Assert.Contains(2, match.Ids);
        Assert.Equal(["Kame Ranppa Hi", "Typhoon no Me"], match.Credits.Select(c => c.Name).Order());
    }

    [Fact]
    public async Task An_exact_title_with_a_shared_credit_is_the_only_answer()
    {
        _dump.AddSeries(1, "Silver Road", authorsJson: """["Aki Mori"]""")
            .AddSeries(2, "Silver Road", popularity: 1, authorsJson: """["Ren Sato"]""")
            .AddSeries(3, "Golden Road", authorsJson: """["Aki Mori"]""");

        var match = await MatchAsync("Silver Road", ["Aki Mori"]);

        Assert.True(match.Certain);
        Assert.Equal([1L], match.Ids);
    }

    [Fact]
    public async Task An_exact_title_by_somebody_else_is_only_a_suggestion()
    {
        _dump.AddSeries(1, "Silver Road", authorsJson: """["Ren Sato"]""")
            .AddSeries(2, "The Road", authorsJson: """["Aki Mori"]""");

        var match = await MatchAsync("Silver Road", ["Aki Mori"]);

        Assert.False(match.Certain);
        Assert.Equal([1L, 2L], match.Ids);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task A_title_kept_only_in_the_list_counts_as_exact_when_no_credit_is_known(string primary)
    {
        _dump.AddSeries(1, "Gin no Michi", titlesJson: $$"""[{"language":"en","title":"Silver Road","is_primary":{{primary}}}]""");

        var match = await MatchAsync("Silver Road!", ["Nobody The Catalogue Knows"]);

        Assert.True(match.Certain);
        Assert.Equal([1L], match.Ids);
        Assert.Empty(match.Credits);
    }

    [Theory]
    [InlineData("Mori Aki (森亜希)")]
    [InlineData("A. Mori (Aki Mori)")]
    public async Task A_name_with_a_second_spelling_in_brackets_is_known_by_either(string name)
    {
        _dump.AddSeries(1, "Golden Road", authorsJson: """["Aki Mori"]""");

        Assert.Equal([1L], (await MatchAsync("Unlisted Name", [name])).Ids);
    }

    [Fact]
    public async Task Credits_count_only_works_the_rating_allows()
    {
        _dump.AddSeries(1, "One", contentRating: "erotica", authorsJson: """["Aki Mori","Ren Sato"]""")
            .AddSeries(2, "Two", contentRating: "erotica", authorsJson: """["Aki Mori"]""")
            .AddSeries(3, "Three", authorsJson: """["Aki Mori"]""");

        var match = await MatchAsync("Unlisted Name", ["Aki Mori", "Ren Sato"], ContentRating.Safe);

        var credit = Assert.Single(match.Credits);
        Assert.Equal(("Aki Mori", 1), (credit.Name, credit.WorkCount));
    }

    [Theory]
    [InlineData("Aki Mori", true)]
    [InlineData("Ren Sato", false)]
    public async Task A_title_above_the_rating_is_reported_unless_somebody_else_made_it(string credited, bool above)
    {
        _dump.AddSeries(1, "Silver Road", contentRating: "erotica", authorsJson: """["Aki Mori"]""")
            .AddSeries(2, "Other", authorsJson: """["Ren Sato"]""");

        var match = await MatchAsync("Silver Road", [credited], ContentRating.Safe);

        Assert.Equal(above, match.AboveRating);
        Assert.DoesNotContain(1, match.Ids);
    }

    [Fact]
    public async Task Series_above_the_rating_and_novels_are_left_out()
    {
        _dump.AddSeries(1, "One", contentRating: "erotica", authorsJson: """["Aki Mori"]""")
            .AddSeries(2, "Two", type: "novel", authorsJson: """["Aki Mori"]""")
            .AddSeries(3, "Three", authorsJson: """["Aki Mori"]""");

        var match = await MatchAsync("Unlisted Name", ["Aki Mori"], ContentRating.Safe);

        Assert.Equal([3L], match.Ids);
    }
}
