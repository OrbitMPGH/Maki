namespace Maki.Api.Tests;
public class ConfigFileProviderTests : IDisposable {
    private readonly TempDir _configDir = new();
    public void Dispose() => _configDir.Dispose();
    [Fact] public void A_key_in_another_case_is_honoured_and_not_erased() {
        var paths = new AppPaths(_configDir);
        File.WriteAllText(paths.ConfigFile, "{ \"port\": 9123, \"loglevel\": \"Debug\" }");
        var provider = new ConfigFileProvider(paths);
        Equal(9123, provider.Config.Port);
        Equal("Debug", provider.Config.LogLevel);
        Contains("9123", File.ReadAllText(paths.ConfigFile));
        False(File.Exists(paths.ConfigFile + ".tmp"));
    }
    [Fact] public void A_malformed_config_file_is_reported_by_name() {
        var paths = new AppPaths(_configDir);
        File.WriteAllText(paths.ConfigFile, "{ \"Port\": 8990, }");
        var ex = Throws<InvalidOperationException>(() => new ConfigFileProvider(paths));
        Contains(paths.ConfigFile, ex.Message);
    }
}
