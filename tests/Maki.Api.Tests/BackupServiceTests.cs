using System.IO.Compression;
using System.Text.Json;
using Maki.Api;
using Maki.Api.Configuration;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

/// <summary>
/// Exercises <see cref="BackupService"/> against a real temp config dir and a file-backed SQLite
/// DB: name validation, create/list roundtrip, per-kind retention pruning, and the restore
/// staging guards (missing db entry, downgrade rejection, happy-path staging).
/// </summary>
public class BackupServiceTests : IDisposable
{
    private readonly string _configDir;
    private readonly AppPaths _paths;
    private readonly MakiDbContext _db;
    private readonly FakeAppSettings _settings = new();

    public BackupServiceTests()
    {
        _configDir = Path.Combine(Path.GetTempPath(), "maki-backup-tests", Guid.NewGuid().ToString("N"));

        _paths = new AppPaths(_configDir);
        File.WriteAllBytes(_paths.DatabasePath, TestDb.TemplateBytes);
        _db = new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False")
            .UseMemoryCache(TestDb.TestQueryCache)
            .Options);
    }

    private BackupService Build() =>
        new(_paths, _db, _settings, new TestLocalizer(), NullLogger<BackupService>.Instance);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            Directory.Delete(_configDir, recursive: true);
        }
        catch
        {
            // best-effort temp cleanup
        }
    }

    [Theory]
    [InlineData("../escape.zip")]
    [InlineData("notazip.txt")]
    [InlineData("")]
    public void PathFor_rejects_bad_names(string name)
    {
        Assert.Throws<ArgumentException>(() => Build().PathFor(name));
    }

    [Fact]
    public void PathFor_rejects_a_missing_backup()
    {
        Assert.Throws<FileNotFoundException>(() => Build().PathFor("maki-20260101-000000-manual.zip"));
    }

    [Fact]
    public void List_is_empty_before_any_backup()
    {
        Assert.Empty(Build().List());
    }

    [Fact]
    public async Task A_finished_backup_leaves_the_page_cache_and_still_opens()
    {
        var dropped = new List<string>();
        var service = new BackupService(_paths, _db, _settings, new TestLocalizer(), NullLogger<BackupService>.Instance)
        {
            DropCache = dropped.Add
        };

        var info = await service.CreateAsync("manual", CancellationToken.None);

        var zipPath = Path.Combine(_paths.BackupDir, info.Name);
        Assert.Equal([zipPath], dropped);
        using var zip = ZipFile.OpenRead(zipPath);
        Assert.NotNull(zip.GetEntry("maki.db"));
        Assert.NotNull(zip.GetEntry("manifest.json"));
    }

    [Fact]
    public async Task Create_then_list_roundtrips_with_manifest()
    {
        var info = await Build().CreateAsync("manual", CancellationToken.None);

        Assert.EndsWith("-manual.zip", info.Name);
        Assert.True(info.SizeBytes > 0);
        Assert.Equal(VersionInfo.Version, info.Manifest.AppVersion);
        Assert.Equal("manual", info.Manifest.Kind);

        var listed = Assert.Single(Build().List());
        Assert.Equal(info.Name, listed.Name);
    }

    [Fact]
    public async Task Create_twice_in_the_same_second_both_succeed()
    {
        var service = Build();
        var first = await service.CreateAsync("manual", CancellationToken.None);
        var second = await service.CreateAsync("manual", CancellationToken.None);

        Assert.NotEqual(first.Name, second.Name);
        Assert.True(File.Exists(Path.Combine(_paths.BackupDir, first.Name)));
        Assert.True(File.Exists(Path.Combine(_paths.BackupDir, second.Name)));
    }

    [Fact]
    public async Task Create_that_fails_while_writing_reports_failure_and_removes_the_partial_zip()
    {
        await File.WriteAllTextAsync(_paths.ConfigFile, "{}");
        await using var lockHandle = new FileStream(_paths.ConfigFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var ex = await Assert.ThrowsAsync<BackupCreateException>(
            () => Build().CreateAsync("manual", CancellationToken.None));

        Assert.Equal("error.system.backupFailed", ex.Key);
        Assert.Empty(Directory.GetFiles(_paths.BackupDir, "*.zip"));
    }

    [Fact]
    public async Task Prune_keeps_the_newest_per_kind()
    {
        _settings.Set(SettingKeys.BackupRetention, "2");
        foreach (var stamp in new[] { "20260101-000000", "20260102-000000", "20260103-000000", "20260104-000000" })
        {
            await File.WriteAllTextAsync(Path.Combine(_paths.BackupDir, $"maki-{stamp}-auto.zip"), "x");
        }
        await File.WriteAllTextAsync(Path.Combine(_paths.BackupDir, "maki-20260101-000000-manual.zip"), "x");

        await Build().PruneAsync(CancellationToken.None);

        var remaining = Directory.GetFiles(_paths.BackupDir, "*.zip").Select(Path.GetFileName).ToList();
        Assert.Equal(3, remaining.Count);
        Assert.Contains("maki-20260104-000000-auto.zip", remaining);
        Assert.Contains("maki-20260103-000000-auto.zip", remaining);
        Assert.Contains("maki-20260101-000000-manual.zip", remaining);
        Assert.DoesNotContain("maki-20260101-000000-auto.zip", remaining);
    }

    [Fact]
    public async Task Restore_rejects_a_zip_without_the_database()
    {
        var zip = BuildBackupZip(includeDb: false, manifest: new BackupManifest("1.0.0", DateTime.UtcNow, null, "manual"));

        var ex = await Assert.ThrowsAsync<BackupRestoreException>(
            () => Build().StagePendingRestoreFromUploadAsync(new MemoryStream(zip), CancellationToken.None));
        Assert.Equal("error.system.backupMissingDb", ex.Key);
    }

    [Fact]
    public async Task Restore_rejects_a_backup_from_a_newer_schema()
    {
        var manifest = new BackupManifest("9.9.9", DateTime.UtcNow, "99999999999999_FromTheFuture", "manual");
        var zip = BuildBackupZip(includeDb: true, manifest: manifest);

        var ex = await Assert.ThrowsAsync<BackupRestoreException>(
            () => Build().StagePendingRestoreFromUploadAsync(new MemoryStream(zip), CancellationToken.None));
        Assert.Equal("error.system.backupTooNew", ex.Key);
    }

    [Fact]
    public async Task Restore_stages_a_valid_backup()
    {
        var manifest = new BackupManifest("1.0.0", DateTime.UtcNow, null, "manual");
        var zip = BuildBackupZip(includeDb: true, includeConfig: true, manifest: manifest,
            dbBytes: BackupRestoreTests.ValidDatabase(_configDir, _db.Database.GetMigrations().Last()));

        await Build().StagePendingRestoreFromUploadAsync(new MemoryStream(zip), CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_paths.RestorePendingDir, "maki.db")));
        Assert.True(File.Exists(Path.Combine(_paths.RestorePendingDir, "config.json")));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(_paths.RestorePendingDir) &
                (UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute));
        }
    }

    [Fact]
    public void A_mac_stub_beside_a_backup_is_not_a_backup()
    {
        var service = Build();
        Directory.CreateDirectory(_paths.BackupDir);
        File.WriteAllText(Path.Combine(_paths.BackupDir, "._maki-20260101-000000-manual.zip"), "Finder");

        Assert.Empty(service.List());
        Assert.Equal(DateTime.MinValue, BackupService.NewestBackupUtc(_paths));
    }

    private static byte[] BuildBackupZip(
        bool includeDb, BackupManifest manifest, bool includeConfig = false, byte[]? dbBytes = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (includeDb)
            {
                if (dbBytes is null)
                {
                    WriteEntry(zip, "maki.db", "SQLite format 3\0");
                }
                else
                {
                    using var entry = zip.CreateEntry("maki.db").Open();
                    entry.Write(dbBytes);
                }
            }

            if (includeConfig)
            {
                WriteEntry(zip, "config.json", "{}");
            }

            WriteEntry(zip, "manifest.json", JsonSerializer.Serialize(manifest));
        }

        return ms.ToArray();
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
        writer.Write(content);
    }

    [Fact]
    public void List_falls_back_when_manifest_exceeds_size_cap()
    {
        Directory.CreateDirectory(_paths.BackupDir);
        var zipPath = Path.Combine(_paths.BackupDir, "maki-20260101-000000-manual.zip");
        var oversized = new string(' ', 1024 * 1024 + 100);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "manifest.json", $"{{\"AppVersion\":\"9.9.9\",\"Kind\":\"manual\",\"Extra\":\"{oversized}\"}}");
        }

        var listed = Assert.Single(Build().List());
        Assert.Equal("unknown", listed.Manifest.AppVersion);
        Assert.Equal("manual", listed.Manifest.Kind);
    }
}
