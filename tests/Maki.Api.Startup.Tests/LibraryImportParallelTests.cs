using Maki.Core.Metadata;
namespace Maki.Api.Startup.Tests;
[Collection(ConfigDirCollection.Name)]
public class LibraryImportParallelTests : IDisposable {
    private readonly string _configDir;
    private readonly string _root;
    private readonly string? _previousConfigDir;
    public LibraryImportParallelTests() {
        EnsureWebRoot();
        _configDir = Combine(GetTempPath(), "maki-importparallel-" + Guid.NewGuid().ToString("N"));
        _root = Combine(_configDir, "library");
        Directory.CreateDirectory(_root);
        TestMigrations.WriteHeadDatabaseFile(Combine(_configDir, "maki.db"));
        _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _configDir);
    }
    public void Dispose() {
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
        try { Directory.Delete(_configDir, recursive: true); }
        catch (IOException) {
        }
        GC.SuppressFinalize(this);
    }
    [Fact] public async Task Import_runs_folders_in_parallel_as_the_caller_and_keeps_one_series_per_id() {
        var provider = new SlowProvider();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s => { s.RemoveAll<IMetadataProvider>(); s.AddSingleton<IMetadataProvider>(provider); s.RemoveAll<ISource>(); }));
        using var client = factory.CreateClient();
        var rootId = await SeedCallerAsync(factory, client);
        string[] folders = ["Alpha (Digital)", "Beta", "Gamma", "Epsilon", "Delta"];
        foreach (var folder in folders) { Directory.CreateDirectory(Combine(_root, folder)); }
        var response = await client.PostAsJsonAsync("/api/v1/libraryimport/import", new { rootFolderId = rootId, items = new[] { new { folderName = "Alpha (Digital)", metadataProviderId = "1" }, new { folderName = "Beta", metadataProviderId = "2" }, new { folderName = "Gamma", metadataProviderId = "3" }, new { folderName = "Epsilon", metadataProviderId = "4" },
                new { folderName = "Delta", metadataProviderId = "1" },
            },
            updateComicInfo = false,
        });
        response.EnsureSuccessStatusCode();
        var results = await response.Content.ReadFromJsonAsync<List<ImportResult>>();
        NotNull(results);
        Equal(folders, results.Select(r => r.FolderName));
        All(results, r => True(r.Success, r.Error));
        True(provider.MaxInFlight > 1, $"imports never overlapped (max in flight {provider.MaxInFlight})");
        using (var scope = factory.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>(); var series = await db.Series.IgnoreQueryFilters().ToListAsync(); Equal(4, series.Count); Single(series, s => s.MangaBakaId == 1); }
    }
    [Fact] public async Task Parallel_imports_of_two_works_with_one_title_get_two_folders() {
        var provider = new SlowProvider(_ => "Monster");
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(s => { s.RemoveAll<IMetadataProvider>(); s.AddSingleton<IMetadataProvider>(provider); s.RemoveAll<ISource>(); }));
        using var client = factory.CreateClient();
        var rootId = await SeedCallerAsync(factory, client);
        await factory.Services.GetRequiredService<SettingsService>().SetAsync(SettingKeys.LibraryFolderNamingMode, Maki.Core.Naming.FolderNamingMode.KeepOriginalNewStandard);
        Directory.CreateDirectory(Combine(_root, "Monster 1"));
        Directory.CreateDirectory(Combine(_root, "Monster 2"));
        var response = await client.PostAsJsonAsync("/api/v1/libraryimport/import", new { rootFolderId = rootId, items = new[] { new { folderName = "Monster 1", metadataProviderId = "1" }, new { folderName = "Monster 2", metadataProviderId = "2" }, }, updateComicInfo = false, });
        response.EnsureSuccessStatusCode();
        var results = await response.Content.ReadFromJsonAsync<List<ImportResult>>();
        NotNull(results);
        All(results, r => True(r.Success, r.Error));
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var names = await db.Series.IgnoreQueryFilters().Select(s => s.FolderName).ToListAsync();
        Equal(2, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
    private async Task<int> SeedCallerAsync(WebApplicationFactory<Program> factory, HttpClient client) {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        var root = new RootFolder { Path = _root };
        db.RootFolders.Add(root);
        var user = new MakiUser { UserName = "importer", NormalizedUserName = "IMPORTER", Permissions = MakiPermission.ImportLibrary, AllRootFolders = false, };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.UserRootFolders.Add(new UserRootFolder { UserId = user.Id, RootFolderId = root.Id });
        const string secret = "import-parallel-test-key";
        db.UserApiKeys.Add(new UserApiKey { UserId = user.Id, Name = "import test", KeyHash = ApiKeyCrypto.Hash(secret), Prefix = "import", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow, });
        await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Add("X-Api-Key", secret);
        return root.Id;
    }
    private static void EnsureWebRoot() {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent) {
            var api = Combine(dir.FullName, "src", "Maki.Api");
            if (File.Exists(Combine(api, "Maki.Api.csproj"))) { Directory.CreateDirectory(Combine(api, "wwwroot")); return; }
        }
    }
    private sealed class SlowProvider(Func<string, string>? title = null) : IMetadataProvider {
        private int _inFlight;
        private int _maxInFlight;
        private readonly TaskCompletionSource _overlapped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int MaxInFlight => Volatile.Read(ref _maxInFlight);
        public string Name => "fake";
        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(string query, string maxContentRating, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);
        public async Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default) {
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref _maxInFlight)) && Interlocked.CompareExchange(ref _maxInFlight, now, seen) != seen) {
            }
            if (now >= 2) { _overlapped.TrySetResult(); }
            try {
                await WhenAny(_overlapped.Task, Task.Delay(150, ct));
                ct.ThrowIfCancellationRequested();
                return new SeriesMetadata {
                    ProviderId = providerId,
                    Title = title?.Invoke(providerId) ?? $"Series {providerId}",
                    MangaBakaId = int.Parse(providerId),
                };
            } finally { Interlocked.Decrement(ref _inFlight); }
        }
    }
}
