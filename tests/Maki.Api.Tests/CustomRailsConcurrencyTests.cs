using System.Data.Common; using Microsoft.EntityFrameworkCore.Diagnostics;
namespace Maki.Api.Tests;
public sealed class CustomRailsConcurrencyTests : IDisposable {
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"maki-customrails-{Guid.NewGuid():N}.db");
    public void Dispose() {
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_dbPath)) File.Delete(_dbPath); }
        catch (IOException) {
        }
    }
    private DbContextOptions<MakiDbContext> Options(params IInterceptor[] interceptors) {
        var builder = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite($"Data Source={_dbPath}");
        if (interceptors.Length > 0) { builder.AddInterceptors(interceptors); }
        return builder.Options;
    }
    private void MigrateToHead() => TestMigrations.WriteHeadDatabaseFile(_dbPath);
    private int SeedUser(string userName) {
        using var db = new MakiDbContext(Options());
        var user = new MakiUser {
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            Permissions = Maki.Core.Security.MakiPermission.Admin,
            AllRootFolders = true,
            MaxContentRating = "erotica",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            LockoutEnabled = true,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };
        db.Users.Add(user); db.SaveChanges(); return user.Id;
    }
    private static CustomRailsController Controller(int userId, MakiDbContext db) { var service = new CustomRailService(db, new TestCurrentUser(userId), null!, null!, null!, null!, null!); return new CustomRailsController(new TestLocalizer(), db, service); }
    private MakiDbContext NewContext(int userId, params IInterceptor[] interceptors) { var scope = new DataScope(); scope.SetUser(userId, allRootFolders: true); return new MakiDbContext(Options(interceptors), scope); }
    private static SaveCustomRailRequest Request(string name) => new(name, CustomRailPlacements.Home, new CustomRailSpec(Source: CustomRailSources.Catalogue));
    private sealed class PauseAfterFirstCount : DbCommandInterceptor {
        private bool _fired;
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default) {
            if (!_fired && command.CommandText.Contains("COUNT")) { _fired = true; Paused.SetResult(); await Release.Task.WaitAsync(cancellationToken); }
            return result;
        }
    }
    [Fact] public async Task Concurrent_creates_never_exceed_the_cap() {
        MigrateToHead(); var alice = SeedUser("alice");
        for (var i = 0; i < 29; i++) {
            using var seedDb = NewContext(alice);
            Assert.IsType<OkObjectResult>(await Controller(alice, seedDb).Create(Request($"Rail {i}"), CancellationToken.None));
        }
        var pause = new PauseAfterFirstCount();
        using var dbA = NewContext(alice, pause);
        using var dbB = NewContext(alice);
        var racerA = Task.Run(() => Controller(alice, dbA).Create(Request("Racer A"), CancellationToken.None)); await pause.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var racerB = Task.Run(() => Controller(alice, dbB).Create(Request("Racer B"), CancellationToken.None)); await Task.WhenAny(racerB, Task.Delay(TimeSpan.FromMilliseconds(500))); pause.Release.SetResult();
        var results = await Task.WhenAll(racerA, racerB); Assert.Single(results, r => r is OkObjectResult);
        using var check = new MakiDbContext(Options());
        Assert.True(check.SavedFilters.Count(f => f.UserId == alice) <= 30);
    }
}
