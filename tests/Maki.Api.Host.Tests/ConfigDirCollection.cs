using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
namespace Maki.Api.Host.Tests;
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfigDirCollection : ICollectionFixture<ConfigDirCollection.SharedHostFixture> {
    public const string Name = "config-dir";
    public static WebApplicationFactory<Program> CreateQuietFactory(Action<IServiceCollection>? configure = null) => new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s => { s.RemoveAll<IHostedService>(); configure?.Invoke(s); }));
    public sealed class SharedHostFixture : IDisposable {
        private readonly string? _previousConfigDir;
        public string ConfigDir { get; }
        public WebApplicationFactory<Program> Factory { get; }
        public SharedHostFixture() {
            CookieSession.EnsureWebRoot();
            ConfigDir = Combine(GetTempPath(), "maki-shared-host-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(ConfigDir);
            TestMigrations.WriteHeadDatabaseFile(Combine(ConfigDir, "maki.db"));
            _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", ConfigDir);
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s => s.Configure<Quartz.QuartzHostedServiceOptions>(o => o.StartDelay = Hours(1))));
            _ = Factory.Services;
        }
        public void ResetDatabase() {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var userIds = db.Users.AsNoTracking().Select(u => u.Id).ToList();
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open) { conn.Open(); }
            var tables = new List<string>();
            using (var list = conn.CreateCommand()) {
                list.CommandText = """
                    SELECT name FROM sqlite_master
                    WHERE type = 'table'
                      AND name NOT LIKE 'sqlite_%'
                      AND name <> '__EFMigrationsHistory';
                    """;
                using var reader = list.ExecuteReader();
                while (reader.Read()) { tables.Add(reader.GetString(0)); }
            }
            var sb = new System.Text.StringBuilder("PRAGMA foreign_keys = OFF;\n");
            foreach (var table in tables) {
                var escaped = table.Replace("\"", "\"\"");
                if (string.Equals(table, "AspNetUsers", Ordinal)) { sb.AppendLine("DELETE FROM \"AspNetUsers\" WHERE \"Id\" <> 1;"); }
                else {
                    sb.AppendLine($"DELETE FROM \"{escaped}\";");
                }
            }
            sb.AppendLine("PRAGMA foreign_keys = ON;");
            db.Database.ExecuteSqlRaw(sb.ToString());
            var cache = Factory.Services.GetRequiredService<IUserSnapshotCache>();
            foreach (var id in userIds) { cache.Evict(id); }
        }
        public void Dispose() {
            Factory.Dispose();
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
            try { Directory.Delete(ConfigDir, recursive: true); } catch (IOException) { }
            GC.SuppressFinalize(this);
        }
    }
}
