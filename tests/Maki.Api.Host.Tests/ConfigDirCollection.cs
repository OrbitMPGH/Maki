using Maki.Api.Auth;
using Maki.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

using Maki.Api.Tests;

namespace Maki.Api.Host.Tests;

/// <summary>
/// A host booted through WebApplicationFactory finds its config dir the way production does, from
/// the process-global MAKI_CONFIG_DIR, and each class that boots one points the variable at its
/// own temp directory and deletes it on dispose. xUnit runs test classes in parallel, so without
/// this collection one class can retarget or delete the directory while another host is starting
/// on it (a DirectoryNotFoundException on config.json, or an empty route collection). Sharing a
/// collection serialises them.
///
/// It also runs apart from every other class. A booting host writes process-wide state of its own,
/// such as <c>DataDiagnostics.Logger</c>, so a test elsewhere that reads a deliberately broken row
/// logs its warning into the host's log file, and the first-boot test that asserts a clean log
/// fails whenever the timing lines up.
///
/// Everything else passes its own directory to <c>new AppPaths(dir)</c> and stays out of here.
/// Only classes that set MAKI_CONFIG_DIR belong, plus the few that change other process-wide state
/// a booting host reads. <see cref="ConfigDirCollectionUsageTests"/> checks both rules.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfigDirCollection : ICollectionFixture<ConfigDirCollection.SharedHostFixture>
{
    public const string Name = "config-dir";

    public static WebApplicationFactory<Program> CreateQuietFactory(Action<IServiceCollection>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IHostedService>();
            configure?.Invoke(s);
        }));

    /// <summary>
    /// Single default <see cref="WebApplicationFactory{TEntryPoint}"/> shared across standard-config
    /// pipeline tests in <see cref="ConfigDirCollection"/> so the serial collection does not boot
    /// and tear down a dozen identical hosts.
    /// </summary>
    public sealed class SharedHostFixture : IDisposable
    {
        private readonly string? _previousConfigDir;

        public string ConfigDir { get; }
        public WebApplicationFactory<Program> Factory { get; }

        public SharedHostFixture()
        {
            CookieSession.EnsureWebRoot();
            ConfigDir = Path.Combine(Path.GetTempPath(), "maki-shared-host-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(ConfigDir);
            TestMigrations.WriteHeadDatabaseFile(Path.Combine(ConfigDir, "maki.db"));
            _previousConfigDir = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", ConfigDir);
            Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
                s.Configure<Quartz.QuartzHostedServiceOptions>(o => o.StartDelay = TimeSpan.FromHours(1))));
            _ = Factory.Services;
        }

        public void ResetDatabase()
        {
            using var scope = Factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            var userIds = db.Users.AsNoTracking().Select(u => u.Id).ToList();
            var conn = db.Database.GetDbConnection();
            if (conn.State != System.Data.ConnectionState.Open)
            {
                conn.Open();
            }

            var tables = new List<string>();
            using (var list = conn.CreateCommand())
            {
                list.CommandText = """
                    SELECT name FROM sqlite_master
                    WHERE type = 'table'
                      AND name NOT LIKE 'sqlite_%'
                      AND name <> '__EFMigrationsHistory';
                    """;
                using var reader = list.ExecuteReader();
                while (reader.Read())
                {
                    tables.Add(reader.GetString(0));
                }
            }

            var sb = new System.Text.StringBuilder("PRAGMA foreign_keys = OFF;\n");
            foreach (var table in tables)
            {
                var escaped = table.Replace("\"", "\"\"");
                if (string.Equals(table, "AspNetUsers", StringComparison.Ordinal))
                {
                    sb.AppendLine("DELETE FROM \"AspNetUsers\" WHERE \"Id\" <> 1;");
                }
                else
                {
                    sb.AppendLine($"DELETE FROM \"{escaped}\";");
                }
            }

            sb.AppendLine("PRAGMA foreign_keys = ON;");
            db.Database.ExecuteSqlRaw(sb.ToString());
            var cache = Factory.Services.GetRequiredService<IUserSnapshotCache>();
            foreach (var id in userIds)
            {
                cache.Evict(id);
            }
        }

        public void Dispose()
        {
            Factory.Dispose();
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", _previousConfigDir);
            try { Directory.Delete(ConfigDir, recursive: true); } catch (IOException) { }
            GC.SuppressFinalize(this);
        }
    }
}
