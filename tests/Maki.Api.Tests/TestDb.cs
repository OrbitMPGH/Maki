using Maki.Api.Auth;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Maki.Api.Tests;

/// <summary>
/// A throwaway <see cref="MakiDbContext"/> over an in-memory SQLite database.
/// The connection is kept open for the fixture's lifetime so the schema survives
/// between contexts; each <see cref="NewContext"/> is a fresh unit-of-work over the
/// same data, which is how the real per-scope DbContext usage behaves.
/// </summary>
internal sealed class TestDb : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<MakiDbContext> _options;

    private readonly string? _file;

    /// <param name="file">
    /// A database file instead of memory, for a test that needs a second connection of its own
    /// (<see cref="OpenOtherConnection"/>) to contend with the contexts here. Deleted on dispose.
    /// </param>
    public TestDb(string? file = null)
    {
        _file = file;
        _connection = new SqliteConnection(file is null ? "DataSource=:memory:" : $"Data Source={file};Pooling=False");
        _connection.Open();
        _options = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite(_connection)
            .Options;

        using var db = NewContext();
        db.Database.EnsureCreated();
        db.Database.ExecuteSqlRaw(ActivityPrivacyTrigger.Create);

        // Every per-user table has a foreign key to AspNetUsers now, so a fixture with no user at all
        // cannot store a single page of reading progress. EnsureCreated runs no migrations, so the
        // placeholder admin the multi-user migration inserts does not exist here — seed the same id
        // it uses, and tests that only care about reading get an owner for free.
        SeedUser("owner", MakiPermission.None);
    }

    private static long _blocks;

    /// <summary>
    /// Numbers this fixture's series from a block of ids no other fixture uses. SeriesLocks is
    /// process-wide and keyed by series id, and every fixture otherwise starts at 1, so a test that
    /// holds the folder-name lock while waiting on a series lock can deadlock with another class
    /// that holds "the same" series lock while waiting on the folder-name lock.
    /// </summary>
    public TestDb WithDistinctSeriesIds() => NumberFromOwnBlock("Series");

    /// <summary>
    /// Numbers this fixture's queue rows from a block of ids no other fixture uses. The automatic
    /// import registry in TorrentImportService is process-wide and keyed by queue id, so a fixture
    /// that registers its row 1 makes every other fixture's row 1 read as in flight.
    /// </summary>
    public TestDb WithDistinctQueueIds() => NumberFromOwnBlock("DownloadQueue");

    private TestDb NumberFromOwnBlock(string table)
    {
        using var seq = _connection.CreateCommand();
        seq.CommandText = "INSERT INTO sqlite_sequence (name, seq) VALUES ($table, $base)";
        seq.Parameters.AddWithValue("$table", table);
        seq.Parameters.AddWithValue("$base", Interlocked.Increment(ref _blocks) * 1_000_000L);
        seq.ExecuteNonQuery();
        return this;
    }

    /// <summary>The options behind every context here, for a test that needs its own scope.</summary>
    public DbContextOptions<MakiDbContext> Options => _options;

    public MakiDbContext NewContext() => new(_options);

    /// <summary>
    /// A context scoped to one user, the way <c>CurrentUserMiddleware</c> scopes a request's. Needed by
    /// anything under test that reads its owner off the scope rather than taking it as a parameter —
    /// <c>ReaderService</c> and the controllers — and by any test that wants to prove one user cannot
    /// see another's rows.
    /// </summary>
    public MakiDbContext NewContext(int userId, bool allRootFolders = true)
    {
        var scope = new DataScope();
        scope.SetUser(userId, allRootFolders);
        return new MakiDbContext(_options, scope);
    }

    /// <summary>Writes per-user settings rows, the counterpart of <see cref="SetConfig"/>.</summary>
    public void SetUserConfig(int userId, params (string Key, string Value)[] entries)
    {
        using var db = NewContext();
        foreach (var (key, value) in entries)
        {
            // Upsert, so a test can set a key twice to prove the *second* value is what takes effect.
            var row = db.UserSettings.FirstOrDefault(x => x.UserId == userId && x.Key == key);
            if (row is null)
            {
                db.UserSettings.Add(new UserSetting { UserId = userId, Key = key, Value = value });
            }
            else
            {
                row.Value = value;
            }
        }

        db.SaveChanges();
    }

    /// <summary>A scope factory whose scopes each resolve a fresh context over this same DB.</summary>
    public IServiceScopeFactory ScopeFactory(IUserLocaleResolver? locales = null)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => NewContext());
        services.AddSingleton<EventBroadcaster>(
            sp => new EventBroadcaster(new NoopHubContext(), sp.GetRequiredService<IServiceScopeFactory>()));

        // InboxService renders each notification out of the scope it already opens, so a scope with
        // no renderer in it means every raise fails and writes nothing. Registered here rather than
        // in each test, because the failure is silent: RaiseAsync swallows its own exceptions so a
        // notification can never be the reason a download fails.
        services.AddSingleton<ILocalizer>(new TestLocalizer());
        services.AddSingleton(locales ?? new TestUserLocaleResolver());
        services.AddScoped<InboxRenderer>();
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    /// <summary>
    /// Seeds a user and returns its id.
    /// <para>
    /// Needed explicitly because this fixture builds the schema with <c>EnsureCreated()</c>, which
    /// runs no migrations — so the placeholder admin that the multi-user migration inserts does not
    /// exist here. <see cref="MultiUserMigrationTests"/> is what covers that row.
    /// </para>
    /// </summary>
    public int SeedUser(
        string userName = "reader",
        MakiPermission permissions = MakiPermission.Admin,
        bool allRootFolders = true,
        string maxContentRating = "erotica",
        Action<MakiUser>? configure = null)
    {
        using var db = NewContext();
        var user = new MakiUser
        {
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            Permissions = permissions,
            AllRootFolders = allRootFolders,
            MaxContentRating = maxContentRating,
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            LockoutEnabled = true,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        configure?.Invoke(user);

        db.Users.Add(user);
        db.SaveChanges();
        return user.Id;
    }

    /// <summary>
    /// Seeds an API key for a user and returns the plaintext secret — the only place it exists, since
    /// the row stores nothing but its digest.
    /// </summary>
    public string SeedApiKey(
        int userId,
        UserApiKeyScope scope = UserApiKeyScope.Full,
        bool revoked = false)
    {
        var secret = ApiKeyCrypto.Generate();

        using var db = NewContext();
        db.UserApiKeys.Add(new UserApiKey
        {
            UserId = userId,
            Name = $"{scope} key",
            KeyHash = ApiKeyCrypto.Hash(secret),
            Prefix = ApiKeyCrypto.Prefix(secret),
            Scope = scope,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            RevokedAt = revoked ? new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) : null
        });
        db.SaveChanges();

        return secret;
    }

    /// <summary>Replaces the AppConfig table with exactly these entries.</summary>
    public void SetConfig(params (string Key, string Value)[] entries)
    {
        using var db = NewContext();
        db.AppConfig.RemoveRange(db.AppConfig);
        db.AppConfig.AddRange(entries.Select(e => new AppConfigEntry { Key = e.Key, Value = e.Value }));
        db.SaveChanges();
    }

    /// <summary>Seeds a series (with a backing root folder) and optional source mappings, returns its id.</summary>
    public int SeedSeries(
        string title = "Test Series",
        NewChapterMonitorMode monitor = NewChapterMonitorMode.All,
        string? originalTitle = null,
        string? mangaDexUuid = null,
        Action<Series>? configure = null,
        params SourceMapping[] mappings)
    {
        using var db = NewContext();
        var root = new RootFolder { Path = "/manga" };
        db.RootFolders.Add(root);
        db.SaveChanges();

        var series = new Series
        {
            Title = title,
            SortTitle = title.ToLowerInvariant(),
            OriginalTitle = originalTitle,
            MangaDexUuid = mangaDexUuid,
            MonitorNewItems = monitor,
            RootFolderId = root.Id,
            FolderName = title,
            Added = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        };
        series.SourceMappings.AddRange(mappings);
        configure?.Invoke(series);

        db.Series.Add(series);
        db.SaveChanges();
        return series.Id;
    }

    /// <summary>Another connection to this database file: what a worker's own scope would write through.</summary>
    public SqliteConnection OpenOtherConnection()
    {
        var other = new SqliteConnection($"Data Source={_file ?? throw new InvalidOperationException("an in-memory TestDb has one connection")};Pooling=False");
        other.Open();
        return other;
    }

    public void Dispose()
    {
        _connection.Dispose();
        if (_file is not null)
        {
            try
            {
                File.Delete(_file);
            }
            catch (IOException)
            {
            }
        }
    }
}
