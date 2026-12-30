using Maki.Api.Tests;
using Maki.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Startup.Tests;

[Collection(ConfigDirCollection.Name)]
public sealed class HostFirstBootTests
{
    private sealed class IsolatedConfigDir : IDisposable
    {
        private readonly string? _previous;
        public string Path { get; }

        public IsolatedConfigDir(bool seedDatabase)
        {
            CookieSession.EnsureWebRoot();
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "maki-hoststartup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
            if (seedDatabase)
            {
                TestMigrations.WriteHeadDatabaseFile(System.IO.Path.Combine(Path, "maki.db"));
            }

            _previous = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", Path);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previous);
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task The_access_log_gets_a_line_per_request_and_the_main_log_none()
    {
        using var dir = new IsolatedConfigDir(seedDatabase: true);
        File.WriteAllText(Path.Combine(dir.Path, "config.json"), "{ \"AccessLog\": true }");

        using (var factory = ConfigDirCollection.CreateQuietFactory())
        using (var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        {
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/health")).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/opds/not-a-token/series")).StatusCode);
        }

        var logs = Path.Combine(dir.Path, "logs");
        var access = string.Join('\n', Directory.GetFiles(logs, "access-*.log").Select(ReadAllShared));
        Assert.Contains("\"GET /api/v1/health HTTP/1.1\" 401 ", access);
        Assert.Contains("\"GET /api/v1/opds/redacted/series HTTP/1.1\" 404 ", access);
        Assert.DoesNotContain("not-a-token", access);
        Assert.DoesNotContain(Directory.GetFiles(logs, "maki-*.log").Select(ReadAllShared), main => main.Contains("not-a-token"));
    }

    /// <summary>
    /// First boot against an empty config dir. The pre-migration backup used to run here too and
    /// query AppConfig before any migration had created it, and replaying every migration printed
    /// a wall of EF authoring warnings.
    /// </summary>
    [Fact]
    public void Host_FirstBootOnAnEmptyConfigDir_LogsNoErrorsOrWarnings_AndTakesNoBackup()
    {
        using var dir = new IsolatedConfigDir(seedDatabase: false);
        using (var factory = new WebApplicationFactory<Program>())
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var check = StartupMigrations.Check(db.Database, abandonedLock: false);
            Assert.True(check.UsedFastPath);
            Assert.False(check.FreshDatabase);
            Assert.Empty(check.Pending);
            Assert.Empty(check.NewerThanBuild);
        }

        var backupDir = Path.Combine(dir.Path, "backups");
        Assert.Empty(Directory.Exists(backupDir) ? Directory.GetFiles(backupDir, "*-auto.zip") : []);

        // Nothing about the upscale engines runs at startup: no state file, no probe, no log line.
        Assert.False(File.Exists(Path.Combine(dir.Path, Maki.Api.Services.Upscaling.UpscaleEngineState.FileName)));
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(dir.Path, "logs"), "*.log").SelectMany(ReadLinesShared),
            line => line.Contains("upscale engine", StringComparison.OrdinalIgnoreCase) || line.Contains("OpenVINO", StringComparison.Ordinal));

        var noisy = Directory.GetFiles(Path.Combine(dir.Path, "logs"), "*.log")
            .SelectMany(ReadLinesShared)
            .Where(line => line.Contains("[ERR]") || line.Contains("[WRN]"))
            .ToList();
        Assert.Empty(noisy);
    }

    /// <summary>
    /// Second boot against a warm, migrated database exercises the fast migration check and the
    /// batched repair-marker query end-to-end without warnings, errors, or redundant backups.
    /// </summary>
    [Fact]
    public void Host_WarmRestartOnUpToDateDb_LogsNoErrorsOrWarnings_AndSkipsBackup()
    {
        using var dir = new IsolatedConfigDir(seedDatabase: true);

        // First boot seeds all one-time repair markers.
        using (var first = ConfigDirCollection.CreateQuietFactory())
        {
            _ = first.Services;
        }

        // Second boot starts warm against the up-to-date database.
        using (var warm = ConfigDirCollection.CreateQuietFactory())
        {
            using var scope = warm.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var check = StartupMigrations.Check(db.Database, abandonedLock: false);
            Assert.True(check.UsedFastPath);
            Assert.False(check.FreshDatabase);
            Assert.Empty(check.Pending);
            Assert.Empty(check.NewerThanBuild);
        }

        var backupDir = Path.Combine(dir.Path, "backups");
        Assert.Empty(Directory.Exists(backupDir) ? Directory.GetFiles(backupDir, "*-auto.zip") : []);

        var noisy = Directory.GetFiles(Path.Combine(dir.Path, "logs"), "*.log")
            .SelectMany(ReadLinesShared)
            .Where(line => line.Contains("[ERR]") || line.Contains("[WRN]"))
            .ToList();
        Assert.Empty(noisy);
    }

    private static string ReadAllShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static IEnumerable<string> ReadLinesShared(string path) => ReadAllShared(path).Split('\n');
}
