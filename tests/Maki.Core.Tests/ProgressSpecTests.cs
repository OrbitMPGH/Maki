namespace Maki.Core.Tests;
public class ProgressSpecTests {
    [Fact] public void UnsetReadsAsOnStreaksShownNotShared() {
        foreach (var json in new[] { null, "", "   " }) { var spec = ProgressSpec.Parse(json); True(spec.Enabled); True(spec.ShowStreaks); False(spec.ShowOnLeaderboard); }
    }
    [Fact] public void SharingIsNeverInferred() {
        False(ProgressSpec.Parse("{}").ShowOnLeaderboard);
        False(ProgressSpec.Default.ShowOnLeaderboard);
    }
    [Fact] public void BadJsonFallsBackRatherThanThrowing() {
        var spec = ProgressSpec.Parse("{ not json at all");
        Equal(ProgressSpec.Default, spec);
    }
    [Fact] public void RoundTripsThroughItsOwnOptions() { var spec = new ProgressSpec(Enabled: false, ShowStreaks: false, ShowOnLeaderboard: true); Equal(spec, ProgressSpec.Parse(ProgressSpec.Serialize(spec))); }
    [Fact] public void ReadsCaseInsensitively() {
        var spec = ProgressSpec.Parse("""{"Enabled":false,"SHOWSTREAKS":false}""");
        False(spec.Enabled);
        False(spec.ShowStreaks);
    }
    [Fact] public void UnknownPropertiesAreIgnored() {
        var spec = ProgressSpec.Parse("""{"enabled":false,"somethingNewer":42}""");
        False(spec.Enabled);
        True(spec.ShowStreaks);
    }
}
