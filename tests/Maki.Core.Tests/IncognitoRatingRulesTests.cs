namespace Maki.Core.Tests;
public class IncognitoRatingRulesTests {
    [Fact] public void Unset_falls_back_to_the_shipped_default() { var rules = IncognitoRatingRules.Parse(null); Equal(IncognitoMode.Full, IncognitoRatingRules.Resolve(rules, "pornographic")); Equal(IncognitoMode.Off, IncognitoRatingRules.Resolve(rules, "erotica")); Equal(IncognitoMode.Off, IncognitoRatingRules.Resolve(rules, "safe")); }
    [Fact] public void Empty_object_means_every_rating_off_and_is_not_the_default() {
        var rules = IncognitoRatingRules.Parse("{}");
        Equal(IncognitoMode.Off, IncognitoRatingRules.Resolve(rules, "pornographic"));
    }
    [Fact] public void Round_trips_through_serialization() {
        var stored = IncognitoRatingRules.Serialize(new Dictionary<string, IncognitoMode> { ["erotica"] = IncognitoMode.ScrobbleOnly, ["pornographic"] = IncognitoMode.Full, });
        var rules = IncognitoRatingRules.Parse(stored);
        Equal(IncognitoMode.ScrobbleOnly, IncognitoRatingRules.Resolve(rules, "erotica"));
        Equal(IncognitoMode.Full, IncognitoRatingRules.Resolve(rules, "pornographic"));
        Equal(IncognitoMode.Off, IncognitoRatingRules.Resolve(rules, "suggestive"));
    }
    [Fact] public void Unreadable_blob_falls_back_rather_than_throwing_the_add_away() { Equal(IncognitoMode.Full, IncognitoRatingRules.Resolve(IncognitoRatingRules.Parse("not json"), "pornographic")); }
    [Fact] public void Unknown_mode_names_are_dropped_leaving_that_rating_off() {
        var rules = IncognitoRatingRules.Parse("""{"pornographic":"Sometimes"}""");
        Equal(IncognitoMode.Off, IncognitoRatingRules.Resolve(rules, "pornographic"));
    }
    [Fact] public void A_series_with_no_content_rating_yet_matches_nothing() { Equal(IncognitoMode.Off, IncognitoRatingRules.Resolve(IncognitoRatingRules.Parse(null), null)); }
}
