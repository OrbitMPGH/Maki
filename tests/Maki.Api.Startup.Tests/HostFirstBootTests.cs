namespace Maki.Api.Startup.Tests;
[Collection(ConfigDirCollection.Name)]
public sealed class HostFirstBootTests {
    private sealed class IsolatedConfigDir : IDisposable {
        private readonly string? _previous;
        public string Path { get; }
        public IsolatedConfigDir(bool seedDatabase) {
            CookieSession.EnsureWebRoot();
            Path = Combine(GetTempPath(), "maki-hoststartup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            if (seedDatabase) { TestMigrations.WriteHeadDatabaseFile(Combine(Path, "maki.db")); }
            _previous = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", Path);
        }
        public void Dispose() {
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previous);
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
    [Fact] public async Task The_access_log_gets_a_line_per_request_and_the_main_log_none() {
        using var dir = new IsolatedConfigDir(seedDatabase: true);
        File.WriteAllText(Combine(dir.Path, "config.json"), "{ \"AccessLog\": true }");
        using (var factory = ConfigDirCollection.CreateQuietFactory())
        using (var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false })) { Equal(Unauthorized, (await client.GetAsync("/api/v1/health")).StatusCode); Equal(NotFound, (await client.GetAsync("/api/v1/opds/not-a-token/series")).StatusCode); }
        var logs = Combine(dir.Path, "logs");
        var access = string.Join('\n', Directory.GetFiles(logs, "access-*.log").Select(ReadAllShared));
        Contains("\"GET /api/v1/health HTTP/1.1\" 401 ", access);
        Contains("\"GET /api/v1/opds/redacted/series HTTP/1.1\" 404 ", access);
        DoesNotContain("not-a-token", access);
        DoesNotContain(Directory.GetFiles(logs, "maki-*.log").Select(ReadAllShared), main => main.Contains("not-a-token"));
    }
    [Fact] public void Host_FirstBootOnAnEmptyConfigDir_LogsNoErrorsOrWarnings_AndTakesNoBackup() {
        using var dir = new IsolatedConfigDir(seedDatabase: false);
        using (var factory = new WebApplicationFactory<Program>()) { _ = factory.Services; }
        var backupDir = Combine(dir.Path, "backups");
        Empty(Directory.Exists(backupDir) ? Directory.GetFiles(backupDir, "*-auto.zip") : []);
        False(File.Exists(Combine(dir.Path, Maki.Api.Services.Upscaling.UpscaleEngineState.FileName)));
        DoesNotContain(Directory.GetFiles(Combine(dir.Path, "logs"), "*.log").SelectMany(ReadLinesShared), line => line.Contains("upscale engine", OrdinalIgnoreCase) || line.Contains("OpenVINO", Ordinal));
        var noisy = Directory.GetFiles(Combine(dir.Path, "logs"), "*.log").SelectMany(ReadLinesShared).Where(line => line.Contains("[ERR]") || line.Contains("[WRN]")).ToList();
        Empty(noisy);
    }
    private static string ReadAllShared(string path) { using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); using var reader = new StreamReader(stream); return reader.ReadToEnd(); }
    private static IEnumerable<string> ReadLinesShared(string path) => ReadAllShared(path).Split('\n');
}
