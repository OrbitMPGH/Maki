using Maki.Core.Configuration;
using Maki.Metadata.MangaBaka;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Metadata.Tests;

public class StoryTests : IDisposable
{
    private readonly DumpDbBuilder _db = new();

    public void Dispose() => _db.Dispose();

    private async Task<List<(long Id, string Relation)>> Story(long id, IReadOnlyList<string>? ratings = null) =>
        [.. (await Items(id, ratings)).Select(x => (x.Ids.Min(), x.Relation))];

    private async Task<IReadOnlyList<MangaBakaStoryItem>> Items(long id, IReadOnlyList<string>? ratings = null) =>
        await new MangaBakaLocalStore(
            new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), NullLogger<MangaBakaLocalStore>.Instance).GetStoryAsync(id, ratings);

    private void Add(long id, int? year = null, string? prequels = null, string? sequels = null, string? main = null,
        string? side = null, string? spinOffs = null, string state = "active", string? mergedWith = null, string type = "manga")
    {
        _db.AddSeries(id, $"Work {id}", year: year, sequels: sequels, state: state, mergedWith: mergedWith, type: type);
        foreach (var (column, value) in new[]
                 {
                     ("relationships_prequel", prequels), ("relationships_main_story", main),
                     ("relationships_side_story", side), ("relationships_spin_off", spinOffs),
                 })
        {
            if (value is not null)
            {
                _db.Set(id, (column, value));
            }
        }
    }

    [Fact]
    public async Task The_prequel_of_a_prequel_belongs_to_the_story()
    {
        Add(3, 2012, prequels: "[2]", sequels: "[4]");
        Add(2, 2008, prequels: "[1]", sequels: "[3]");
        Add(1, 2001, sequels: "[2]");
        Add(4, 2020);

        Assert.Equal([(1, "Prequel"), (2, "Prequel"), (3, "Sequel"), (4, "Sequel")], await Story(3));
        Assert.Equal([(1, "Main story"), (2, "Sequel"), (3, "Sequel"), (4, "Sequel")], await Story(1));
    }

    [Fact]
    public async Task A_prequel_drawn_later_still_reads_first_and_leaves_the_series_the_main_story()
    {
        Add(1, 2007, prequels: "[2]");
        Add(2, 2012);

        Assert.Equal([(2, "Prequel"), (1, "Main story")], await Story(1));
    }

    [Fact]
    public async Task Links_are_followed_six_steps_and_no_further()
    {
        for (var id = 1; id <= 9; id++)
        {
            Add(id, 2000 + id, sequels: $"[{id + 1}]");
        }

        Assert.Equal([1L, 2, 3, 4, 5, 6, 7], (await Story(1)).Select(x => x.Id));
    }

    [Fact]
    public async Task A_circle_ends_and_two_that_each_come_first_go_by_year()
    {
        Add(1, 2010, sequels: "[2]");
        Add(2, 2005, sequels: "[1]");
        Assert.Equal([2L, 1], (await Story(1)).Select(x => x.Id));

        Add(11, 2003, sequels: "[12]");
        Add(12, 2001, sequels: "[13]");
        Add(13, 2002, sequels: "[11]");
        Assert.Equal([12L, 13, 11], (await Story(11)).Select(x => x.Id));
    }

    [Fact]
    public async Task Side_stories_come_after_the_chain_by_year_and_only_this_series_own()
    {
        Add(1, 2010, sequels: "[2]", side: "[4]", spinOffs: "[3,5]");
        Add(2, 2015, side: "[6]");
        Add(3, 2020);
        Add(4, 2012);
        Add(5);
        Add(6, 2016);

        Assert.Equal(
            [(1, "Main story"), (2, "Sequel"), (4, "Side story"), (3, "Spin-off"), (5, "Spin-off")], await Story(1));
    }

    [Fact]
    public async Task A_side_story_stands_after_its_main_story_and_that_ones_sequel()
    {
        Add(1, 2010, main: "[2]");
        Add(2, 2012, sequels: "[3]", spinOffs: "[1]");
        Add(3, 2015);

        Assert.Equal([(2, "Main story"), (3, "Main story"), (1, "Spin-off")], await Story(1));
    }

    [Fact]
    public async Task Merged_entries_stand_for_the_one_they_were_merged_into()
    {
        Add(10, state: "merged", mergedWith: "1");
        Add(1, 2010, sequels: "[20,2]");
        Add(20, state: "merged", mergedWith: "2");
        Add(2, 2015, prequels: "[10]");

        var story = await Items(10);

        Assert.Equal(new long[][] { [1, 10], [2, 20] }, story.Select(x => x.Ids.Order().ToArray()));
        Assert.Equal([true, false], story.Select(x => x.Here));
    }

    [Fact]
    public async Task What_may_not_be_offered_keeps_its_place_and_has_no_pick()
    {
        Add(1, 2010, sequels: "[2]");
        Add(2, 2012, sequels: "[3]", type: "novel");
        Add(3, 2014);
        _db.AddSeries(4, "Explicit", year: 2016, contentRating: "pornographic");
        _db.Set(3, ("relationships_sequel", "[4]"));

        var story = await Items(1, ContentRating.Allowed(ContentRating.Erotica));

        Assert.Equal([true, false, true, false], story.Select(x => x.Pick is not null));
    }

    [Fact]
    public async Task Nothing_linked_is_only_the_series_and_no_row_is_nothing()
    {
        Add(1);

        Assert.Single(await Story(1));
        Assert.Empty(await Story(2));
    }
}
