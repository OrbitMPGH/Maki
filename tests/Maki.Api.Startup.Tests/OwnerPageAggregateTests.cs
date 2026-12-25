using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Recommendations;
using Maki.Core.Security;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit.Abstractions;

namespace Maki.Api.Startup.Tests;

/// <summary>
/// Runs when OWNER_PAGE_LIBRARY_DIR (a config dir whose <c>maki.db</c> holds the library, such as
/// <c>.simulated</c>) and OWNER_PAGE_ARTIFACTS_DIR (the recommendation artifacts to grade) are set.
/// </summary>
public sealed class OwnerPageFactAttribute : FactAttribute
{
    public OwnerPageFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OWNER_PAGE_LIBRARY_DIR"))
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OWNER_PAGE_ARTIFACTS_DIR")))
        {
            Skip = "Set OWNER_PAGE_LIBRARY_DIR and OWNER_PAGE_ARTIFACTS_DIR to compare the owner's Recommended page with and without the ranker.";
        }
    }
}

/// <summary>
/// The owner's first Recommended page with the ranker on and off, reported as aggregates only (type
/// mix, genre spread, popularity, overlap between the two pages), never titles. Copies the library
/// database to a temporary directory, so the source is never written.
/// </summary>
[Collection(ConfigDirCollection.Name)]
public sealed class OwnerPageAggregateTests(ITestOutputHelper output)
{
    private sealed class Owner(int id) : ICurrentUser
    {
        public bool IsAuthenticated => true;
        public int UserId => id;
        public string UserName => "owner";
        public MakiPermission Permissions => MakiPermission.Admin;
        public bool AllRootFolders => true;
        public IReadOnlySet<int> RootFolderIds => new HashSet<int>();
        public string MaxContentRating => "pornographic";
    }

    private sealed class OfflineHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("offline in owner page test"));
    }

    [OwnerPageFact]
    public async Task Owner_page_with_and_without_the_ranker()
    {
        var library = Environment.GetEnvironmentVariable("OWNER_PAGE_LIBRARY_DIR")!;
        var artifacts = Environment.GetEnvironmentVariable("OWNER_PAGE_ARTIFACTS_DIR")!;
        var dumpDir = Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR") ?? library;
        var tempDir = Path.Combine(Path.GetTempPath(), $"maki-ownerpage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var previousConfig = Environment.GetEnvironmentVariable("MAKI_CONFIG_DIR");
        var previousShared = Environment.GetEnvironmentVariable("MAKI_SHARED_DUMP_DIR");
        try
        {
            File.Copy(Path.Combine(library, "maki.db"), Path.Combine(tempDir, "maki.db"));
            foreach (var file in Directory.GetFiles(artifacts, "*.db"))
            {
                File.Copy(file, Path.Combine(tempDir, Path.GetFileName(file)), overwrite: true);
            }

            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", tempDir);
            Environment.SetEnvironmentVariable("MAKI_SHARED_DUMP_DIR", dumpDir);

            int ownerId;
            using (var conn = new SqliteConnection($"Data Source={Path.Combine(tempDir, "maki.db")};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT Id FROM AspNetUsers ORDER BY Id LIMIT 1";
                ownerId = Convert.ToInt32(cmd.ExecuteScalar());
            }

            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IHostedService>();
                    services.AddSingleton<ICurrentUser>(new Owner(ownerId));
                    services.ConfigureHttpClientDefaults(http =>
                        http.ConfigurePrimaryHttpMessageHandler(() => new OfflineHandler()));
                });
            });

            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
            db.Scope.SetUser(ownerId, true);
            var settings = scope.ServiceProvider.GetRequiredService<IAppSettings>();
            var svc = scope.ServiceProvider.GetRequiredService<RecommendationService>();
            var owner = new Owner(ownerId);

            async Task<List<long>> PageAsync(bool ranker)
            {
                await settings.SetAsync(SettingKeys.RecommendationsRanker, ranker ? "true" : "false");
                var result = await svc.GetAsync(
                    new RecommendationRequest(Filters: RecommendationFilters.None, Page: 0, Refresh: true),
                    owner, CancellationToken.None);
                return result.Similar.Take(40).Select(p => long.Parse(p.ProviderId)).ToList();
            }

            var blend = await PageAsync(ranker: false);
            var ranked = await PageAsync(ranker: true);

            using var dump = new SqliteConnection($"Data Source={Path.Combine(dumpDir, "mangabaka.db")};Mode=ReadOnly;Pooling=False");
            dump.Open();
            Report("blend ", blend, dump);
            Report("ranker", ranked, dump);
            output.WriteLine($"shared titles on page 1: {blend.Intersect(ranked).Count()} of {Math.Min(blend.Count, ranked.Count)}");
            Report("only on the blend page ", blend.Except(ranked).ToList(), dump);
            Report("only on the ranker page", ranked.Except(blend).ToList(), dump);

            Assert.Equal(40, blend.Count);
            Assert.Equal(40, ranked.Count);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MAKI_CONFIG_DIR", previousConfig);
            Environment.SetEnvironmentVariable("MAKI_SHARED_DUMP_DIR", previousShared);
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private void Report(string label, IReadOnlyList<long> ids, SqliteConnection dump)
    {
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var genres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ranks = new List<int>();
        foreach (var id in ids)
        {
            using var cmd = dump.CreateCommand();
            cmd.CommandText = "SELECT type, genres, popularity_global_current FROM series WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            if (!row.Read())
            {
                continue;
            }

            var type = row.IsDBNull(0) ? "unknown" : row.GetString(0);
            types[type] = types.GetValueOrDefault(type) + 1;
            if (!row.IsDBNull(1))
            {
                foreach (var g in row.GetString(1).Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    genres.Add(g.Trim().Trim('"'));
                }
            }

            if (!row.IsDBNull(2))
            {
                ranks.Add(row.GetInt32(2));
            }
        }

        ranks.Sort();
        var median = ranks.Count == 0 ? 0 : ranks[ranks.Count / 2];
        output.WriteLine(
            $"{label}: {string.Join(" / ", types.OrderByDescending(t => t.Value).Select(t => $"{t.Value} {t.Key}"))}, " +
            $"{genres.Count} genres, top1k {ranks.Count(r => r <= 1000)}, median popularity rank {median}");
    }
}
