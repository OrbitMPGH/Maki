using Maki.Api.Auth;
using Maki.Api.Tests;
using Maki.Core.Configuration;

namespace Maki.Api.Host.Tests;

/// <summary>
/// The break-glass variable is process-wide, and a host that boots while it is set logs a startup
/// warning, so this runs in the collection that host boots run in rather than alongside them.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public class OidcBreakGlassTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("TRUE")]
    [InlineData(" true ")]
    public async Task TheBreakGlassVariableRestoresPasswordLoginForEveryone(string value)
    {
        using var fixture = new TestDb();
        fixture.SetConfig(
            (SettingKeys.AuthOidcEnabled, "true"),
            (SettingKeys.AuthOidcAuthority, "https://auth.example.com"),
            (SettingKeys.AuthOidcClientId, "maki"),
            (SettingKeys.AuthOidcOnly, "true"));

        var options = await OidcTests.LoadAsync(fixture);
        Assert.True(options.OidcOnly);

        Environment.SetEnvironmentVariable(OidcRuntimeOptions.BreakGlassVariable, value);
        try
        {
            // Read per call rather than captured at load, so setting the variable and restarting is
            // the whole recovery procedure for a provider that has stopped answering.
            Assert.False(options.OidcOnly);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OidcRuntimeOptions.BreakGlassVariable, null);
        }
    }
}
