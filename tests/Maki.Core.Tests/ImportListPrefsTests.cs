using Maki.Core.Configuration;

namespace Maki.Core.Tests;

public class ImportListPrefsTests
{
    [Fact]
    public void Parse_ignores_null_tracker_values()
    {
        var parsed = ImportListPrefs.Parse("""{"mal":null,"anilist":{"enabled":true}}""");

        Assert.False(parsed.ContainsKey("mal"));
        Assert.True(parsed["anilist"].Enabled);
    }
}
