namespace Maki.Metadata.Tests;
public class CatalogueQueryTests {
    [Fact] public void Plain_text_carries_no_credits() { var parsed = CatalogueQuery.Parse("girls camping near mount fuji"); False(parsed.HasCredits); Equal("girls camping near mount fuji", parsed.FreeText); }
    [Theory] [InlineData("Kaguya-sama: Love is War")]
    public void A_subtitle_is_not_a_keyword(string title) { var parsed = CatalogueQuery.Parse(title); False(parsed.HasCredits); Equal(title, parsed.FreeText); }
    [Fact] public void A_quoted_value_is_exactly_what_is_inside_the_quotes() { var parsed = CatalogueQuery.Parse("author:\"Junji Ito\" uzumaki"); var term = Single(parsed.Credits); Equal(CreditRole.Author, term.Roles); Equal("Junji Ito", term.Name); Equal("uzumaki", parsed.FreeText); }
    [Fact] public void An_unquoted_value_runs_to_the_next_keyword() {
        var parsed = CatalogueQuery.Parse("author:junji ito studio:shueisha");
        Equal(2, parsed.Credits.Count);
        Equal("junji ito", parsed.Credits[0].Name);
        Equal(CreditRole.Author, parsed.Credits[0].Roles);
        Equal("shueisha", parsed.Credits[1].Name);
        Equal(CreditRole.Publisher, parsed.Credits[1].Roles);
        Equal(string.Empty, parsed.FreeText);
    }
    [Theory] [InlineData("author:x", CreditRole.Author)]
    [InlineData("ARTIST:x", CreditRole.Artist)]
    [InlineData("studio:x", CreditRole.Publisher)]
    [InlineData("publisher:x", CreditRole.Publisher)]
    [InlineData("by:x", CreditRole.Creator)]
    public void Every_keyword_maps_to_its_role(string query, CreditRole expected) => Equal(expected, Single(CatalogueQuery.Parse(query).Credits).Roles);
    [Fact] public void A_keyword_only_counts_at_the_start_of_a_word() { var parsed = CatalogueQuery.Parse("coauthor:someone"); False(parsed.HasCredits); Equal("coauthor:someone", parsed.FreeText); }
    [Fact] public void Repeated_keywords_are_all_kept() { var parsed = CatalogueQuery.Parse("author:\"A\" author:\"B\""); Equal(2, parsed.Credits.Count); All(parsed.Credits, c => Equal(CreditRole.Author, c.Roles)); }
    [Fact] public void An_empty_value_is_dropped() { var parsed = CatalogueQuery.Parse("author: berserk"); Equal("berserk", Single(parsed.Credits).Name); }
    [Fact] public void A_trailing_keyword_with_nothing_after_it_is_dropped() { var parsed = CatalogueQuery.Parse("berserk author:"); False(parsed.HasCredits); Equal("berserk", parsed.FreeText); }
    [Fact] public void An_unbalanced_quote_takes_the_rest_of_the_box() { var parsed = CatalogueQuery.Parse("author:\"Junji It"); Equal("Junji It", Single(parsed.Credits).Name); }
}
