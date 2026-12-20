namespace Maki.Core.Tests;
public class ProgressSpecTests {
    [Fact] public void UnsetReadsAsOnStreaksShownNotShared() {
        foreach (var json in new[] { null, "", "   " }) { var spec = ProgressSpec.Parse(json); Assert.True(spec.Enabled); Assert.True(spec.ShowStreaks); Assert.False(spec.ShowOnLeaderboard); }
    }
    [Fact] public void SharingIsNeverInferred() {
        Assert.False(ProgressSpec.Parse("{}").ShowOnLeaderboard);
        Assert.False(ProgressSpec.Default.ShowOnLeaderboard);
    }
    [Fact] public void BadJsonFallsBackRatherThanThrowing() {
        var spec = ProgressSpec.Parse("{ not json at all");
        Assert.Equal(ProgressSpec.Default, spec);
    }
    [Fact] public void RoundTripsThroughItsOwnOptions() { var spec = new ProgressSpec(Enabled: false, ShowStreaks: false, ShowOnLeaderboard: true); Assert.Equal(spec, ProgressSpec.Parse(ProgressSpec.Serialize(spec))); }
    [Fact] public void ReadsCaseInsensitively() {
        var spec = ProgressSpec.Parse("""{"Enabled":false,"SHOWSTREAKS":false}""");
        Assert.False(spec.Enabled); Assert.False(spec.ShowStreaks);
    }
    [Fact] public void UnknownPropertiesAreIgnored() {
        var spec = ProgressSpec.Parse("""{"enabled":false,"somethingNewer":42}""");
        Assert.False(spec.Enabled); Assert.True(spec.ShowStreaks);
    }
}
