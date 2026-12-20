using Maki.Api;
namespace Maki.Api.Tests;
public class BackupServiceTests : IDisposable {
    private readonly TempDir _configDir = new();
    private readonly AppPaths _paths;
    private readonly MakiDbContext _db;
    private readonly FakeAppSettings _settings = new();
    public BackupServiceTests() {
        _paths = new AppPaths(_configDir);
        File.WriteAllBytes(_paths.DatabasePath, TestDb.TemplateBytes);
        _db = new MakiDbContext(new DbContextOptionsBuilder<MakiDbContext>().UseSqlite($"Data Source={_paths.DatabasePath};Pooling=False").UseMemoryCache(TestDb.TestQueryCache).Options);
    }
    private BackupService Build() => new(_paths, _db, _settings, Loc, NullLogger<BackupService>.Instance);
    public void Dispose() {
        _db.Dispose();
        _configDir.Dispose();}
    [Theory] [InlineData("../escape.zip")]
    [InlineData("notazip.txt")]
    [InlineData("")]
    public void PathFor_rejects_bad_names(string name) { Throws<ArgumentException>(() => Build().PathFor(name)); }
    [Fact] public void PathFor_rejects_a_missing_backup() { Throws<FileNotFoundException>(() => Build().PathFor("maki-20260101-000000-manual.zip")); }
    [Fact] public void List_is_empty_before_any_backup() { Empty(Build().List()); }
    [Fact] public async Task A_finished_backup_leaves_the_page_cache_and_still_opens() {
        var dropped = new List<string>();
        var service = new BackupService(_paths, _db, _settings, Loc, NullLogger<BackupService>.Instance) { DropCache = dropped.Add };
        var info = await service.CreateAsync("manual", default);
        var zipPath = Combine(_paths.BackupDir, info.Name);
        Equal([zipPath], dropped);
        using var zip = ZipFile.OpenRead(zipPath);
        NotNull(zip.GetEntry("maki.db"));
        NotNull(zip.GetEntry("manifest.json"));
    }
    [Fact] public async Task Create_then_list_roundtrips_with_manifest() {
        var info = await Build().CreateAsync("manual", default);
        EndsWith("-manual.zip", info.Name);
        True(info.SizeBytes > 0);
        Equal(VersionInfo.Version, info.Manifest.AppVersion);
        Equal("manual", info.Manifest.Kind);
        var listed = Single(Build().List());
        Equal(info.Name, listed.Name);
    }
    [Fact] public async Task Create_twice_in_the_same_second_both_succeed() {
        var service = Build();
        var first = await service.CreateAsync("manual", default);
        var second = await service.CreateAsync("manual", default);
        NotEqual(first.Name, second.Name);
        True(File.Exists(Combine(_paths.BackupDir, first.Name)));
        True(File.Exists(Combine(_paths.BackupDir, second.Name)));
    }
    [Fact] public async Task Create_that_fails_while_writing_reports_failure_and_removes_the_partial_zip() {
        await File.WriteAllTextAsync(_paths.ConfigFile, "{}");
        await using var lockHandle = new FileStream(_paths.ConfigFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var ex = await ThrowsAsync<BackupCreateException>(() => Build().CreateAsync("manual", default));
        Equal("error.system.backupFailed", ex.Key);
        Empty(Directory.GetFiles(_paths.BackupDir, "*.zip"));
    }
    [Fact] public async Task Prune_keeps_the_newest_per_kind() {
        _settings.Set(SettingKeys.BackupRetention, "2");
        foreach (var stamp in new[] { "20260101-000000", "20260102-000000", "20260103-000000", "20260104-000000" }) {
            await File.WriteAllTextAsync(Combine(_paths.BackupDir, $"maki-{stamp}-auto.zip"), "x");
        }
        await File.WriteAllTextAsync(Combine(_paths.BackupDir, "maki-20260101-000000-manual.zip"), "x");
        await Build().PruneAsync(default);
        var remaining = Directory.GetFiles(_paths.BackupDir, "*.zip").Select(Path.GetFileName).ToList();
        Equal(3, remaining.Count);
        Contains("maki-20260104-000000-auto.zip", remaining);
        Contains("maki-20260103-000000-auto.zip", remaining);
        Contains("maki-20260101-000000-manual.zip", remaining);
        DoesNotContain("maki-20260101-000000-auto.zip", remaining);
    }
    [Fact] public async Task Restore_rejects_a_zip_without_the_database() {
        var zip = BuildBackupZip(includeDb: false, manifest: new BackupManifest("1.0.0", DateTime.UtcNow, null, "manual"));
        var ex = await ThrowsAsync<BackupRestoreException>(() => Build().StagePendingRestoreFromUploadAsync(new MemoryStream(zip), default));
        Equal("error.system.backupMissingDb", ex.Key);
    }
    [Fact] public async Task Restore_rejects_a_backup_from_a_newer_schema() {
        var manifest = new BackupManifest("9.9.9", DateTime.UtcNow, "99999999999999_FromTheFuture", "manual");
        var zip = BuildBackupZip(includeDb: true, manifest: manifest);
        var ex = await ThrowsAsync<BackupRestoreException>(() => Build().StagePendingRestoreFromUploadAsync(new MemoryStream(zip), default));
        Equal("error.system.backupTooNew", ex.Key);
    }
    [Fact] public async Task Restore_stages_a_valid_backup() {
        var manifest = new BackupManifest("1.0.0", DateTime.UtcNow, null, "manual");
        var zip = BuildBackupZip(includeDb: true, includeConfig: true, manifest: manifest, dbBytes: BackupRestoreTests.ValidDatabase(_configDir, _db.Database.GetMigrations().Last()));
        await Build().StagePendingRestoreFromUploadAsync(new MemoryStream(zip), default);
        True(File.Exists(Combine(_paths.RestorePendingDir, "maki.db")));
        True(File.Exists(Combine(_paths.RestorePendingDir, "config.json")));
    }
    private static byte[] BuildBackupZip(bool includeDb, BackupManifest manifest, bool includeConfig = false, byte[]? dbBytes = null) {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true)) {
            if (includeDb) {
                if (dbBytes is null) { WriteEntry(zip, "maki.db", "SQLite format 3\0"); }
                else { using var entry = zip.CreateEntry("maki.db").Open(); entry.Write(dbBytes); }
            }
            if (includeConfig) {
                WriteEntry(zip, "config.json", "{}");
            }
            WriteEntry(zip, "manifest.json", JsonSerializer.Serialize(manifest));
        }
        return ms.ToArray();
    }
    private static void WriteEntry(ZipArchive zip, string name, string content) { using var writer = new StreamWriter(zip.CreateEntry(name).Open()); writer.Write(content); }
    [Fact] public void List_falls_back_when_manifest_exceeds_size_cap() {
        Directory.CreateDirectory(_paths.BackupDir);
        var zipPath = Combine(_paths.BackupDir, "maki-20260101-000000-manual.zip");
        var oversized = new string(' ', 1024 * 1024 + 100);
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create)) {
            WriteEntry(zip, "manifest.json", $"{{\"AppVersion\":\"9.9.9\",\"Kind\":\"manual\",\"Extra\":\"{oversized}\"}}");
        }
        var listed = Single(Build().List());
        Equal("unknown", listed.Manifest.AppVersion);
        Equal("manual", listed.Manifest.Kind);
    }
}
