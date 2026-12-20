namespace Maki.Api.Tests;
public class SourceFailureStreaksTests {
    [Fact] public void A_source_counts_as_down_only_after_failing_several_searches_in_a_row() {
        var streaks = new SourceFailureStreaks();
        for (var i = 1; i < SourceFailureStreaks.Threshold; i++) { streaks.Record(["mangadex"], ["suwayomi:comick"]); False(streaks.IsPersistent("suwayomi:comick")); }
        streaks.Record(["mangadex"], ["Suwayomi:Comick"]);
        True(streaks.IsPersistent("suwayomi:comick"));
        False(streaks.IsPersistent("mangadex"));
    }
    [Fact] public void One_answer_resets_the_streak() {
        var streaks = new SourceFailureStreaks();
        for (var i = 0; i < SourceFailureStreaks.Threshold; i++) { streaks.Record([], ["weebcentral"]); }
        streaks.Record(["weebcentral"], []);
        streaks.Record([], ["weebcentral"]);
        False(streaks.IsPersistent("weebcentral"));
    }
    [Fact] public void Persistent_failures_stop_blocking_the_alert_only_when_another_source_answered() {
        var streaks = new SourceFailureStreaks();
        for (var i = 0; i < SourceFailureStreaks.Threshold; i++) { streaks.Record([], ["mangadex", "weebcentral"]); }
        False(streaks.AllowsManualMatchAlert([], ["mangadex", "weebcentral"]));
        True(streaks.AllowsManualMatchAlert(["comick"], ["mangadex", "weebcentral"]));
        False(streaks.AllowsManualMatchAlert(["comick"], ["mangadex", "batoto"]));
        True(streaks.AllowsManualMatchAlert(["comick"], []));
    }
}
