namespace Maki.Api.Startup.Tests;
[Collection(ConfigDirCollection.Name)]
public sealed class RequireHttpsPlainRequestTests : IDisposable {
    private const string Secret = "require-https-plain-key";
    private readonly string _configDir;
    private readonly string? _previousConfigDir;
    public RequireHttpsPlainRequestTests() {
        CookieSession.EnsureWebRoot();
        _configDir = Combine(GetTempPath(), "maki-requirehttps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_configDir);
        TestMigrations.WriteHeadDatabaseFile(Combine(_configDir, "maki.db"));
        _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _configDir);
    }
    public void Dispose() {
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
        try { Directory.Delete(_configDir, recursive: true); }
        catch (IOException) {
        }
    }
    [Fact] public async Task An_authorized_get_over_plain_http_still_answers_when_https_is_required() {
        var dbOpts = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite($"Data Source={Path.Combine(_configDir, "maki.db")};Pooling=False").UseMemoryCache(TestDb.TestQueryCache).Options;
        using (var db = new MakiDbContext(dbOpts)) {
            db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.AuthRequireHttps, Value = "true" });
            var admin = new MakiUser { UserName = "plain-admin", NormalizedUserName = "PLAIN-ADMIN", Permissions = MakiPermission.Admin, AllRootFolders = true };
            db.Users.Add(admin);
            await db.SaveChangesAsync();
            db.UserApiKeys.Add(new UserApiKey { UserId = admin.Id, Name = "plain", KeyHash = ApiKeyCrypto.Hash(Secret), Prefix = "plain", Scope = UserApiKeyScope.Full, CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        using var factory = ConfigDirCollection.CreateQuietFactory();
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(ApiKeyAuthenticationHandler.HeaderName, Secret);
        var response = await client.GetAsync("/api/v1/system/status");
        Equal(OK, response.StatusCode);
    }
}
