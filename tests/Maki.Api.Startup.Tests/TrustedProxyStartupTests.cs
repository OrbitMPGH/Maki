using Microsoft.AspNetCore.Builder; using Microsoft.AspNetCore.Hosting;
namespace Maki.Api.Startup.Tests;
[Collection(ConfigDirCollection.Name)]
public sealed class TrustedProxyStartupTests : IDisposable {
    private const string ForgedAddress = "203.0.113.9";
    private readonly string _configDir;
    private readonly string? _previousConfigDir;
    public TrustedProxyStartupTests() {
        CookieSession.EnsureWebRoot(); _configDir = Path.Combine(Path.GetTempPath(), "maki-trustedproxy-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(_configDir);
        TestMigrations.WriteHeadDatabaseFile(Path.Combine(_configDir, "maki.db")); _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR"); Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _configDir);
    }
    public void Dispose() {
        Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
        try { Directory.Delete(_configDir, recursive: true); }
        catch (IOException) {
        }
    }
    [Theory] [InlineData("10.0.0.0/abc", "127.0.0.1")]
    [InlineData("127.0.0.1", ForgedAddress)]
    public async Task Forwarded_headers_are_honoured_only_from_a_usable_trusted_entry(string entry, string expected) {
        var dbOpts = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite($"Data Source={Path.Combine(_configDir, "maki.db")};Pooling=False").UseMemoryCache(TestDb.TestQueryCache).Options;
        using (var db = new MakiDbContext(dbOpts)) {
            db.AppConfig.Add(new AppConfigEntry { Key = SettingKeys.AuthTrustedProxies, Value = entry });
            await db.SaveChangesAsync();
        }
        using var factory = ConfigDirCollection.CreateQuietFactory(s => s.AddSingleton<IStartupFilter, LoopbackCallerFilter>());
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login") {
            Content = JsonContent.Create(new { username = "nobody", password = "wrong password" })
        };
        request.Headers.Add("X-Forwarded-For", ForgedAddress); await client.SendAsync(request);
        using var check = factory.Services.CreateScope();
        var events = await check.ServiceProvider.GetRequiredService<MakiDbContext>().AuthEvents.AsNoTracking().Where(e => e.Type == AuthEventType.LoginFailed).ToListAsync(); var recorded = Assert.Single(events);
        Assert.Equal(expected, recorded.ClientIp);
    }
    private sealed class LoopbackCallerFilter : IStartupFilter {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app => {
            app.Use((context, nextMiddleware) => { context.Connection.RemoteIpAddress = IPAddress.Loopback; return nextMiddleware(context); });
            next(app);
        };
    }
}
