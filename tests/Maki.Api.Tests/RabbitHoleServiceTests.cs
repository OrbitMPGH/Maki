using Maki.Api.Controllers;
using Maki.Api.Services;
using Maki.Metadata.Embedding;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.RecoGraph;

namespace Maki.Api.Tests;

public class RabbitHoleServiceTests
{
    private static HopTag Tag(string name, byte cls, string category = "Themes", bool spoiler = false, int count = 100) =>
        new(name, cls, spoiler, category, count);

    private static HopFacts Facts(string title, string? native = null) => new(title, native, [], [], []);

    [Fact]
    public void The_chip_is_the_shared_story_tag_both_weight_highest_and_rarity_breaks_a_tie()
    {
        var stop = new[]
        {
            Tag("Art School", TagMath.Core, "Settings", count: 90),
            Tag("Coming of Age", TagMath.Defining, count: 4000),
            Tag("Painting", TagMath.Defining, "Activities", count: 300),
        };
        var pick = new[]
        {
            Tag("Coming of Age", TagMath.Core, count: 4000),
            Tag("Art School", TagMath.Defining, "Settings", count: 90),
            Tag("Painting", TagMath.Recurrent, "Activities", count: 300),
        };

        Assert.Equal("Art School", RabbitHoleService.SharedChip(stop, pick));
    }

    [Fact]
    public void Weight_beats_rarity_for_the_chip()
    {
        // "Smoking" is rarer, but both series mark "Coming of Age" Core and "Smoking" only Defining.
        var stop = new[]
        {
            Tag("Smoking", TagMath.Defining, count: 40),
            Tag("Coming of Age", TagMath.Core, count: 4000),
        };
        var pick = new[]
        {
            Tag("Smoking", TagMath.Defining, count: 40),
            Tag("Coming of Age", TagMath.Core, count: 4000),
        };

        Assert.Equal("Coming of Age", RabbitHoleService.SharedChip(stop, pick));
    }

    [Fact]
    public void A_tag_either_series_marks_as_a_spoiler_never_becomes_the_chip()
    {
        var stop = new[] { Tag("College", TagMath.Core, spoiler: true), Tag("Tragedy", TagMath.Core, count: 50) };
        var pick = new[] { Tag("College", TagMath.Core), Tag("Tragedy", TagMath.Core, spoiler: true, count: 50) };

        Assert.Null(RabbitHoleService.SharedChip(stop, pick));
    }

    [Fact]
    public void Character_traits_and_minor_tags_give_no_chip()
    {
        var stop = new[]
        {
            Tag("Dense Male Lead", TagMath.Core, "Character Traits"),
            Tag("Color Blind", TagMath.Incidental),
        };
        var pick = new[]
        {
            Tag("Dense Male Lead", TagMath.Core, "Character Traits"),
            Tag("Color Blind", TagMath.Core),
        };

        Assert.Null(RabbitHoleService.SharedChip(stop, pick));
    }

    [Fact]
    public void Mixed_takes_its_slots_in_pattern_order_and_names_each_source()
    {
        var lanes = new Dictionary<string, IReadOnlyList<long>>
        {
            [RabbitHoleLens.Feel] = [10, 11, 12],
            [RabbitHoleLens.Votes] = [20, 21],
            [RabbitHoleLens.Finished] = [30],
            [RabbitHoleLens.Deeper] = [40],
            [RabbitHoleLens.Author] = [50],
        };

        var mixed = RabbitHoleService.Mix(lanes, _ => null);

        Assert.Equal(
            [
                (RabbitHoleLens.Votes, 20L), (RabbitHoleLens.Feel, 10L), (RabbitHoleLens.Finished, 30L),
                (RabbitHoleLens.Feel, 11L), (RabbitHoleLens.Deeper, 40L), (RabbitHoleLens.Votes, 21L),
                (RabbitHoleLens.Author, 50L),
            ],
            mixed);
    }

    [Fact]
    public void Mixed_fills_an_empty_lane_from_the_next_and_never_repeats_a_title_or_franchise()
    {
        var lanes = new Dictionary<string, IReadOnlyList<long>>
        {
            [RabbitHoleLens.Feel] = [1, 2, 3, 4, 5, 6, 7, 8],
            [RabbitHoleLens.Votes] = [1, 9],
        };
        // 2 and 3 are one franchise.
        var mixed = RabbitHoleService.Mix(lanes, id => id is 2 or 3 ? 77 : null);

        Assert.Equal(7, mixed.Count);
        Assert.Equal(mixed.Count, mixed.Select(m => m.Id).Distinct().Count());
        Assert.DoesNotContain(mixed, m => m.Id == 3);
        Assert.Equal((RabbitHoleLens.Votes, 1L), mixed[0]);
        Assert.Equal((RabbitHoleLens.Feel, 2L), mixed[1]);
        Assert.Equal((RabbitHoleLens.Feel, 4L), mixed[2]);
    }

    [Fact]
    public void Editions_and_franchise_members_of_a_stop_or_an_earlier_pick_are_dropped()
    {
        var facts = new Dictionary<long, HopFacts>
        {
            [1] = Facts("Nude Model and Other Stories", "ヌードモデル"),
            [2] = Facts("Nude Model"),
            [3] = Facts("Witch Hat Atelier Kitchen"),
            [4] = Facts("Arte"),
            [5] = Facts("Blank Canvas", "かくかくしかじか"),
            [6] = Facts("Kakukaku Shikajika (Shinsoban)", "かくかくしかじか"),
            [7] = Facts("Witchcraft Works"),
            [8] = Facts("Arte Short Stories"),
        };
        var stops = new[] { Facts("Witch Hat Atelier") };

        // 4 and 8 are one franchise: the second member is dropped.
        var kept = RabbitHoleService.Distinct(
            [1, 2, 3, 4, 5, 6, 7, 8], facts, stops, id => id is 4 or 8 ? 9 : null).ToList();

        Assert.Equal([1L, 4L, 5L, 7L], kept);
    }

    [Fact]
    public void A_pick_dropped_as_an_edition_does_not_block_a_later_member_of_its_franchise()
    {
        var facts = new Dictionary<long, HopFacts>
        {
            [1] = Facts("Witch Hat Atelier Kitchen"),
            [2] = Facts("Witch Hat Atelier Gaiden"),
        };
        var stops = new[] { Facts("Witch Hat Atelier") };

        // 1 is a title extension of the stop; its franchise must not then block 3.
        var kept = RabbitHoleService.Distinct([1, 3], facts, stops, id => id is 1 or 3 ? 5 : null).ToList();

        Assert.Equal([3L], kept);
    }

    [Fact]
    public void Mixed_never_repeats_an_edition_from_another_lane()
    {
        var lanes = new Dictionary<string, IReadOnlyList<long>>
        {
            [RabbitHoleLens.Votes] = [1, 4],
            [RabbitHoleLens.Feel] = [2, 3],
        };
        var facts = new Dictionary<long, HopFacts>
        {
            [1] = Facts("Blank Canvas", "かくかくしかじか"),
            [2] = Facts("Kakukaku Shikajika", "かくかくしかじか"),
            [3] = Facts("Blue Giant Supreme"),
            [4] = Facts("Blue Giant"),
        };

        var mixed = RabbitHoleService.Mix(lanes, _ => null, facts);

        Assert.Equal([(RabbitHoleLens.Votes, 1L), (RabbitHoleLens.Feel, 3L)], mixed);
    }

    [Fact]
    public void A_one_word_title_extends_nothing()
    {
        Assert.False(RabbitHoleService.ExtendsTitle("monster", "monster musume"));
        Assert.False(RabbitHoleService.ExtendsTitle("blue lock", "blue"));
    }

    [Fact]
    public void A_title_extends_another_only_by_whole_words()
    {
        Assert.True(RabbitHoleService.ExtendsTitle("nude model", "nude model and other stories"));
        Assert.False(RabbitHoleService.ExtendsTitle("witch", "witchcraft works"));
        Assert.True(RabbitHoleService.ExtendsTitle("monster", "monster"));
        Assert.Equal("blue period", RabbitHoleService.NormalizeTitle("  Blue  Period! "));
    }

    [Fact]
    public void Also_finished_is_damped_by_the_page_share_of_each_partner()
    {
        // 1 is the strongest pair but sits on the most pages, 2 is weaker and on almost none.
        var ranked = RabbitHoleService.RankFinished(
            [(1, 0.10), (2, 0.06), (3, 0.005)],
            id => id switch { 1 => 0.30, 2 => 0.005, _ => 0 },
            0.30);

        Assert.Equal([2L, 1L, 3L], ranked);
    }

    [Fact]
    public void Without_a_page_share_table_also_finished_is_plain_strength()
    {
        Assert.Equal([1L, 2L], RabbitHoleService.RankFinished([(2, 0.06), (1, 0.10)], _ => 0.5, 0));
    }

    [Fact]
    public void Reader_picks_need_the_vote_floor_and_pay_for_being_paired_with_everything()
    {
        var ranked = RabbitHoleService.RankVotes(
            [(1, 30, 5000), (2, 20, 5), (3, 1.5, 1)],
            RecoGraphTuning.Default);

        Assert.Equal([2L, 1L], ranked);
    }

    [Fact]
    public void A_series_count_that_is_not_a_number_reads_as_unknown()
    {
        var tags = MangaBakaLocalStore.ParseHopTags(
            """[{"name":"Art School","weight":"core","series_count":"many"},{"name":"Music","series_count":12}]""");

        Assert.Equal([int.MaxValue, 12], tags.Select(t => t.SeriesCount));
    }

    [Fact]
    public void Visited_ids_are_parsed_leniently_and_capped_to_the_latest()
    {
        Assert.Equal([3L, 5L], RecommendationRabbitHoleController.ParseIds("3, x, 5,,3,-1"));
        Assert.Empty(RecommendationRabbitHoleController.ParseIds(null));
        var many = string.Join(',', Enumerable.Range(1, 150));
        var parsed = RecommendationRabbitHoleController.ParseIds(many);
        Assert.Equal(100, parsed.Count);
        Assert.Equal(150, parsed[^1]);
    }
}
