namespace Maki.Core.Tests;
public class RecommendationDefaultsTests {
    [Fact] public void Empty_spec_reads_as_no_default() {
        True(RecommendationDefaultsSpec.Empty.IsEmpty);
        True(RecommendationDefaultsSpec.Parse(null).IsEmpty);
        True(RecommendationDefaultsSpec.Parse("  ").IsEmpty);
        True(RecommendationDefaultsSpec.Parse("{ not json").IsEmpty);
    }
    [Fact] public void Any_single_constraint_makes_it_non_empty() {
        False(new RecommendationDefaultsSpec(YearMin: 2000).IsEmpty);
        False(new RecommendationDefaultsSpec(Genres: ["Action"]).IsEmpty);
        False(new RecommendationDefaultsSpec(MinRating: 70).IsEmpty);
        False(new RecommendationDefaultsSpec(Obscurity: 0.5).IsEmpty);
        False(new RecommendationDefaultsSpec(Seeds: [new RecommendationSeed(1, "Berserk")]).IsEmpty);
    }
    [Fact] public void Normalize_clamps_the_dials_and_drops_junk() {
        var spec = new RecommendationDefaultsSpec(Seeds: [new RecommendationSeed(12345, "Berserk"), new RecommendationSeed(0, "no id")], Genres: ["Action", "  ", ""], MinRating: 180, Obscurity: 5).Normalize();
        Equal([12345], spec.Seeds!.Select(s => s.Id));
        Equal(["Action"], spec.Genres!);
        Equal(100, spec.MinRating);
        Equal(1, spec.Obscurity);
    }
    [Fact] public void Empty_lists_normalize_to_null_so_they_do_not_count_as_a_default() { var spec = new RecommendationDefaultsSpec(Seeds: [], Genres: [], Tags: [" "]).Normalize(); Null(spec.Seeds); Null(spec.Genres); Null(spec.Tags); True(spec.IsEmpty); }
    [Fact] public void Round_trips_through_the_stored_blob() {
        var spec = new RecommendationDefaultsSpec(Seeds: [new RecommendationSeed(7, "Vagabond")], YearMin: 1990, YearMax: 2010, Types: ["manga"], Statuses: ["completed"], Genres: ["Action"], Tags: ["revenge"], MinChapters: 10, MaxChapters: 300, MinRating: 75, Obscurity: -0.5);
        var json = RecommendationDefaultsSpec.Serialize(spec);
        var parsed = RecommendationDefaultsSpec.Parse(json);
        Equal(json, RecommendationDefaultsSpec.Serialize(parsed));
        Equal(["Vagabond"], parsed.Seeds!.Select(s => s.Title));
        Equal(-0.5, parsed.Obscurity);
    }
    [Fact] public void Reads_a_pascal_cased_blob() {
        var spec = RecommendationDefaultsSpec.Parse("""{"Genres":["Horror"],"MinRating":80,"Obscurity":0.25}""");
        Equal(["Horror"], spec.Genres!);
        Equal(80, spec.MinRating);
        Equal(0.25, spec.Obscurity);
    }
    [Fact] public void Parse_ignores_null_seeds() {
        var spec = RecommendationDefaultsSpec.Parse("""{"seeds":[null,{"id":123,"title":"Berserk"}]}""");
        Equal([123], spec.Seeds!.Select(s => s.Id));
        True(RecommendationDefaultsSpec.Parse("""{"seeds":[null]}""").IsEmpty);
    }
}
