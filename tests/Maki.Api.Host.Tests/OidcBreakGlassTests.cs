namespace Maki.Api.Host.Tests;
[Collection(ConfigDirCollection.Name)]
public class OidcBreakGlassTests {
    [Fact] public async Task TheBreakGlassVariableRestoresPasswordLoginForEveryone() {
        using var fixture = new TestDb();
        fixture.SetConfig((SettingKeys.AuthOidcEnabled, "true"), (SettingKeys.AuthOidcAuthority, "https://auth.example.com"), (SettingKeys.AuthOidcClientId, "maki"), (SettingKeys.AuthOidcOnly, "true"));
        var options = await OidcTests.LoadAsync(fixture);
        True(options.OidcOnly);
        Environment.SetEnvironmentVariable(OidcRuntimeOptions.BreakGlassVariable, "1");
        try { False(options.OidcOnly); }
        finally { Environment.SetEnvironmentVariable(OidcRuntimeOptions.BreakGlassVariable, null); }
    }
}
