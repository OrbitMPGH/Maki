namespace Maki.Core.Tests;
public class SearchDefaultsTests {
    [Fact] public void Empty_spec_reads_as_no_default() {
        True(SearchDefaultsSpec.Empty.IsEmpty);
        True(SearchDefaultsSpec.Parse(null).IsEmpty);
        True(SearchDefaultsSpec.Parse("  ").IsEmpty);
        True(SearchDefaultsSpec.Parse("{ not json").IsEmpty);
    }
    [Fact] public void Any_single_constraint_makes_it_non_empty() {
        False(new SearchDefaultsSpec(YearMin: 2000).IsEmpty);
        False(new SearchDefaultsSpec(Genres: ["Action"]).IsEmpty);
        False(new SearchDefaultsSpec(Tags: ["Childhood Friends"]).IsEmpty);
        False(new SearchDefaultsSpec(MinRating: 70).IsEmpty);
        False(new SearchDefaultsSpec(MaxChapters: 300).IsEmpty);
    }
    [Fact] public void Normalize_clamps_the_rating_and_drops_junk() { var spec = new SearchDefaultsSpec(Genres: ["Action", "  ", ""], MinRating: 180).Normalize(); Equal(["Action"], spec.Genres!); Equal(100, spec.MinRating); }
    [Fact] public void Empty_lists_normalize_to_null_so_they_do_not_count_as_a_default() { var spec = new SearchDefaultsSpec(Genres: [], Tags: [" "], Types: []).Normalize(); Null(spec.Genres); Null(spec.Tags); Null(spec.Types); True(spec.IsEmpty); }
    [Fact] public void Round_trips_through_the_stored_blob() {
        var spec = new SearchDefaultsSpec(YearMin: 1990, YearMax: 2010, Types: ["manga"], Statuses: ["completed"], Genres: ["Romance"], Tags: ["Childhood Friends"], MinChapters: 10, MaxChapters: 300, MinRating: 75);
        var json = SearchDefaultsSpec.Serialize(spec);
        var parsed = SearchDefaultsSpec.Parse(json);
        Equal(json, SearchDefaultsSpec.Serialize(parsed));
        Equal(["Childhood Friends"], parsed.Tags!);
        Equal(75, parsed.MinRating);
    }
    [Fact] public void Reads_a_pascal_cased_blob() {
        var spec = SearchDefaultsSpec.Parse("""{"Genres":["Horror"],"MinRating":80}""");
        Equal(["Horror"], spec.Genres!);
        Equal(80, spec.MinRating);
    }
    [Fact] public void Ignores_the_recommender_only_fields_of_the_other_spec() {
        var spec = SearchDefaultsSpec.Parse("""{"genres":["Horror"],"obscurity":0.5,"diversity":1,"seeds":[{"id":7}]}""");
        Equal(["Horror"], spec.Genres!);
        False(spec.IsEmpty);
        Equal("""{"yearMin":null,"yearMax":null,"types":null,"statuses":null,"genres":["Horror"],"tags":null,"minChapters":null,"maxChapters":null,"minRating":null,"contentRatings":null,"rules":null,"credits":null}""", SearchDefaultsSpec.Serialize(spec));
    }
    [Fact] public void Credits_normalize_their_role_and_drop_duplicates() {
        var spec = new SearchDefaultsSpec(Credits: [new("Junji Ito", "author"), new(" junji ito ", "Author"), new("Shueisha", "publisher"), new("  ", "author"), new("Someone", "nonsense"),]).Normalize();
        False(spec.IsEmpty);
        Equal([new("Junji Ito", "author"), new("Shueisha", "studio"), new CatalogueCredit("Someone")], spec.Credits!);
    }
}
