namespace Maki.Core.Tests;
public class DiscoverLayoutTests {
    [Fact] public void Default_has_every_section_enabled_in_shipping_order() { var spec = DiscoverLayoutSpec.Default; Equal(DiscoverSections.All, spec.Sections!.Select(s => s.Key)); All(spec.Sections!, s => True(s.Enabled)); }
    [Fact] public void New_rails_are_placed_before_trending_in_the_given_order() {
        var merged = new DiscoverLayoutSpec().Merge([1, 2]);
        var keys = merged.Sections!.Select(s => s.Key).ToList();
        var trendingAt = keys.IndexOf(DiscoverSections.Trending);
        Equal([LayoutRails.Key(1), LayoutRails.Key(2)], keys.Where(k => LayoutRails.TryParse(k, out _)));
        True(keys.IndexOf(LayoutRails.Key(1)) < trendingAt);
        True(keys.IndexOf(LayoutRails.Key(2)) < trendingAt);
    }
    [Fact] public void A_new_rail_goes_after_the_last_existing_rail_even_when_rails_were_moved_elsewhere() {
        var stored = new DiscoverLayoutSpec([new PageSection(LayoutRails.Key(1)), new PageSection(DiscoverSections.Hero), new PageSection(DiscoverSections.Taste), new PageSection(DiscoverSections.RecentActivity), new PageSection(DiscoverSections.SideInterests), new PageSection(DiscoverSections.Cohort), new PageSection(DiscoverSections.Trending), new PageSection(DiscoverSections.Catalogue),
            new PageSection(DiscoverSections.Genres),
        ]);
        var merged = stored.Merge([1, 2]);
        var keys = merged.Sections!.Select(s => s.Key).ToList();
        Equal([LayoutRails.Key(1), LayoutRails.Key(2)], keys.Take(2));
    }
    [Fact] public void With_no_rails_placed_a_new_rail_goes_right_before_trending_wherever_it_was_moved() {
        var stored = new DiscoverLayoutSpec([new PageSection(DiscoverSections.Trending), new PageSection(DiscoverSections.Hero), new PageSection(DiscoverSections.Taste), new PageSection(DiscoverSections.RecentActivity), new PageSection(DiscoverSections.SideInterests), new PageSection(DiscoverSections.Cohort), new PageSection(DiscoverSections.Catalogue), new PageSection(DiscoverSections.Genres),
        ]);
        var merged = stored.Merge([5]);
        var keys = merged.Sections!.Select(s => s.Key).ToList();
        Equal(LayoutRails.Key(5), keys[0]);
        Equal(DiscoverSections.Trending, keys[1]);
    }
    [Fact] public void Merge_drops_a_stale_rail_and_an_unknown_section_key() {
        var stored = new DiscoverLayoutSpec([new PageSection(LayoutRails.Key(5)), new PageSection("a-section-from-the-future"), new PageSection(DiscoverSections.Hero),]);
        var merged = stored.Merge([9]);
        var keys = merged.Sections!.Select(s => s.Key).ToList();
        DoesNotContain(LayoutRails.Key(5), keys);
        DoesNotContain("a-section-from-the-future", keys);
        Contains(LayoutRails.Key(9), keys);
    }
    [Fact] public void Round_trips_through_parse_and_serialize() {
        var spec = new DiscoverLayoutSpec([new PageSection(DiscoverSections.Genres), new PageSection(DiscoverSections.Weekly, Enabled: false), new PageSection(LayoutRails.Key(3)),]);
        var json = DiscoverLayoutSpec.Serialize(spec, [3]);
        var parsed = DiscoverLayoutSpec.Parse(json, [3]);
        Equal(DiscoverSections.Genres, parsed.Sections![0].Key);
        False(parsed.Sections!.Single(s => s.Key == DiscoverSections.Weekly).Enabled);
        Contains(parsed.Sections!, s => s.Key == LayoutRails.Key(3));
    }
    [Fact] public void Parse_falls_back_to_default_for_blank_and_broken_json() {
        Equal(DiscoverSections.All.Length, DiscoverLayoutSpec.Parse(null, []).Sections!.Count);
        Equal(DiscoverSections.All.Length, DiscoverLayoutSpec.Parse("  ", []).Sections!.Count);
        Equal(DiscoverSections.All.Length, DiscoverLayoutSpec.Parse("{ not json", []).Sections!.Count);
    }
    [Fact] public void Weekly_takes_start_here_slot_in_the_previous_default_keeping_switches_and_rails() {
        string[] before = ["hero", "weekly", "recent", "following", "sideinterests", "cohort", "trending", "catalogue", "genres"];
        var stored = before.Select(key => new PageSection(key, Enabled: key != "cohort")).ToList();
        stored.Insert(6, new PageSection(LayoutRails.Key(3)));
        var keys = DiscoverLayoutSpec.Parse(JsonSerializer.Serialize(new DiscoverLayoutSpec(stored), PageLayouts.Json), [3]).Sections!;
        Equal(["weekly", "recent"], keys.Take(2).Select(s => s.Key));
        DoesNotContain(keys, s => s.Key == "hero");
        False(keys.Single(s => s.Key == "cohort").Enabled);
        Equal(LayoutRails.Key(3), keys[5].Key);
    }
    [Fact] public void Weekly_moves_from_the_end_of_an_arranged_layout_into_start_here_slot() {
        string[] arranged = ["recent", "hero", "following", "sideinterests", "cohort", "trending", "catalogue", "genres", "weekly"];
        var stored = arranged.Select(key => new PageSection(key, Enabled: key != "weekly")).ToList();
        var merged = new DiscoverLayoutSpec(stored).Merge([]).Sections!;
        Equal(["recent", "weekly", "following", "sideinterests", "cohort", "trending", "catalogue", "genres"], merged.Select(s => s.Key));
        False(merged.Single(s => s.Key == "weekly").Enabled);
    }
    [Fact] public void Weekly_takes_start_here_slot_switched_on_when_the_layout_never_had_it() {
        string[] released = ["recent", "hero", "following", "sideinterests", "cohort", "trending", "catalogue", "genres"];
        var stored = released.Select(key => new PageSection(key, Enabled: key != "hero")).ToList();
        var merged = new DiscoverLayoutSpec(stored).Merge([]).Sections!;
        Equal("weekly", merged[1].Key);
        True(merged[1].Enabled);
        Equal(DiscoverSections.All.Length, merged.Count);
    }
    [Fact] public void A_layout_without_start_here_keeps_weekly_where_the_reader_put_it() {
        string[] arranged = ["recent", "following", "weekly", "sideinterests", "cohort", "trending", "catalogue", "genres"];
        var keys = new DiscoverLayoutSpec(arranged.Select(key => new PageSection(key)).ToList()).Merge([]).Sections!.Select(s => s.Key);
        Equal(arranged, keys);
    }
}
