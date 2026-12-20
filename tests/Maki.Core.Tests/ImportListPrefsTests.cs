namespace Maki.Core.Tests;
public class ImportListPrefsTests {
    [Fact] public void Parse_ignores_null_tracker_values() {
        var parsed = ImportListPrefs.Parse("""{"mal":null,"anilist":{"enabled":true}}""");
        False(parsed.ContainsKey("mal"));
        True(parsed["anilist"].Enabled);
    }
}
