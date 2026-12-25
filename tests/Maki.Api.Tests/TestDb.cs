using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Maki.Api.Auth;
using Maki.Api.Hubs;
using Maki.Api.Localization;
using Maki.Core.Entities;
using Maki.Core.Security;
using Maki.Data;
using Maki.Data.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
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
    internal static readonly EfQueryCache TestQueryCache = new(window: null, sizeLimit: 1_000_000);

    private static readonly object TemplateLock = new();
    private static SqliteConnection? _masterTemplate;
    private static readonly ConcurrentBag<SqliteConnection> TemplatePool = [];
    private static readonly Lazy<byte[]> MasterTemplateBytes = new(LoadOrBuildTemplateBytes);
    private static readonly ConcurrentBag<PooledConnection> ReadyPool = [];
    private static volatile bool _deserializeAvailable = true;

    internal static byte[] TemplateBytes => MasterTemplateBytes.Value;

    private readonly PooledConnection? _pooled;
    private readonly long _pooledGeneration;
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<MakiDbContext> _options;
    private IServiceScopeFactory? _defaultScopeFactory;
    private int _disposed;

    private readonly string? _file;

    private sealed class PooledConnection
    {
        public required SqliteConnection Connection { get; init; }
        public required DbContextOptions<MakiDbContext> Options { get; init; }
        public required long InitialSchemaVersion { get; init; }
        public HashSet<string> TouchedTables { get; } = new(StringComparer.Ordinal);
        public long Generation;
        public bool Tracking;
        public int HookHits;
        public bool OwnerRowTouched;
        public int TotalChangesBefore;
        public bool UsedDistinctSeriesIds;
        public bool UncheckedOptionsAccessed;
    }

    private sealed record PooledLease(PooledConnection Entry, long Generation);

    private static readonly ConditionalWeakTable<DbContext, PooledLease> ContextLeases = new();
    private static readonly PooledLeaseInterceptor LeaseInterceptor = new();

    private sealed class PooledLeaseInterceptor : DbCommandInterceptor
    {
        private static void ThrowIfStale(DbContext? context)
        {
            if (context is not null && ContextLeases.TryGetValue(context, out var lease) &&
                Volatile.Read(ref lease.Entry.Generation) != lease.Generation)
            {
                throw new ObjectDisposedException(nameof(TestDb),
                    "A lingering DbContext attempted to use a pooled TestDb connection after disposal.");
            }
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            ThrowIfStale(eventData.Context);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfStale(eventData.Context);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            ThrowIfStale(eventData.Context);
            return base.ScalarExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfStale(eventData.Context);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            ThrowIfStale(eventData.Context);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            ThrowIfStale(eventData.Context);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static void OnSqliteUpdate(
        object userData, int type, SQLitePCL.utf8z dbName, SQLitePCL.utf8z tableName, long rowid)
    {
        var entry = (PooledConnection)userData;
        if (!entry.Tracking)
        {
            return;
        }

        entry.HookHits++;
        var name = tableName.utf8_to_string();
        if (name is null)
        {
            return;
        }

        entry.TouchedTables.Add(name);
        if (rowid == 1 && string.Equals(name, "AspNetUsers", StringComparison.Ordinal))
        {
            entry.OwnerRowTouched = true;
        }
    }

    private static PooledConnection CheckoutPooled()
    {
        if (!ReadyPool.TryTake(out var entry))
        {
            var conn = new SqliteConnection("DataSource=:memory:");
            conn.Open();
            var templateBytes = MasterTemplateBytes.Value;
            if (!TryDeserializeInto(conn, templateBytes))
            {
                CloneTemplateInto(conn);
            }

            long schemaVersion;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA schema_version;";
                schemaVersion = Convert.ToInt64(cmd.ExecuteScalar());
            }

            var options = new DbContextOptionsBuilder<MakiDbContext>()
                .UseSqlite(conn)
                .UseMemoryCache(TestQueryCache)
                .AddInterceptors(LeaseInterceptor)
                .Options;

            entry = new PooledConnection
            {
                Connection = conn,
                Options = options,
                InitialSchemaVersion = schemaVersion,
            };
            SQLitePCL.raw.sqlite3_update_hook(conn.Handle, OnSqliteUpdate, entry);
        }

        entry.TouchedTables.Clear();
        entry.HookHits = 0;
        entry.OwnerRowTouched = false;
        entry.UsedDistinctSeriesIds = false;
        entry.UncheckedOptionsAccessed = false;
        entry.TotalChangesBefore = SQLitePCL.raw.sqlite3_total_changes(entry.Connection.Handle);
        entry.Tracking = true;
        return entry;
    }

    private static void ReturnPooled(PooledConnection entry)
    {
        Interlocked.Increment(ref entry.Generation);
        entry.Tracking = false;
        var conn = entry.Connection;
        try
        {
            if (entry.UncheckedOptionsAccessed ||
                conn.State != ConnectionState.Open || conn.Handle is null || conn.Handle.IsClosed)
            {
                conn.Dispose();
                return;
            }

            if (SQLitePCL.raw.sqlite3_get_autocommit(conn.Handle) == 0 ||
                SQLitePCL.raw.sqlite3_next_stmt(conn.Handle, null) is not null)
            {
                conn.Dispose();
                return;
            }

            using (var check = conn.CreateCommand())
            {
                check.CommandText = "SELECT (SELECT schema_version FROM pragma_schema_version), (SELECT COUNT(*) FROM sqlite_temp_master);";
                using var reader = check.ExecuteReader();
                if (!reader.Read() || reader.GetInt64(0) != entry.InitialSchemaVersion || reader.GetInt64(1) != 0)
                {
                    conn.Dispose();
                    return;
                }
            }

            var changesDelta = SQLitePCL.raw.sqlite3_total_changes(conn.Handle) - entry.TotalChangesBefore;
            // If the pre-seeded owner row (Id = 1) was modified/deleted, or a truncate-optimized
            // DELETE bypassed update_hook, discard and let the next checkout deserialize fresh.
            if (entry.OwnerRowTouched || (changesDelta > 0 && entry.HookHits < changesDelta))
            {
                conn.Dispose();
                return;
            }

            if (entry.TouchedTables.Count > 0 || entry.UsedDistinctSeriesIds)
            {
                var sb = new StringBuilder("PRAGMA foreign_keys = OFF; PRAGMA ignore_check_constraints = OFF;\n");
                foreach (var table in entry.TouchedTables)
                {
                    var escaped = table.Replace("\"", "\"\"");
                    if (string.Equals(table, "AspNetUsers", StringComparison.Ordinal))
                    {
                        sb.Append("DELETE FROM \"AspNetUsers\" WHERE \"Id\" <> 1;\n");
                    }
                    else
                    {
                        sb.Append("DELETE FROM \"").Append(escaped).Append("\";\n");
                    }
                }

                sb.Append("DELETE FROM sqlite_sequence WHERE name <> 'AspNetUsers';\n");
                sb.Append("UPDATE sqlite_sequence SET seq = 1 WHERE name = 'AspNetUsers';\n");
                sb.Append("PRAGMA foreign_keys = ON;");

                using var reset = conn.CreateCommand();
                reset.CommandText = sb.ToString();
                reset.ExecuteNonQuery();
            }
            else
            {
                using var fk = conn.CreateCommand();
                fk.CommandText = "PRAGMA foreign_keys = ON; PRAGMA ignore_check_constraints = OFF;";
                fk.ExecuteNonQuery();
            }

            ReadyPool.Add(entry);
        }
        catch
        {
            try { conn.Dispose(); } catch { }
        }
    }

    /// <param name="file">
    /// A database file instead of memory, for a test that needs a second connection of its own
    /// (<see cref="OpenOtherConnection"/>) to contend with the contexts here. Deleted on dispose.
    /// </param>
    /// <param name="connectionPerContext">
    /// Each context opens its own connection to <paramref name="file"/>, as the app's do. Needed when a test
    /// uses contexts on several threads at once: a SqliteConnection is not thread-safe, and sharing one fails
    /// now and then with "unable to delete/modify user-function due to active statements".
    /// </param>
    public TestDb(string? file = null, bool connectionPerContext = false)
    {
        if (connectionPerContext && file is null)
        {
            throw new ArgumentException("An in-memory TestDb has one connection", nameof(connectionPerContext));
        }

        _file = file;
        if (file is not null)
        {
            var templateBytes = MasterTemplateBytes.Value;
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllBytes(file, templateBytes);
            _connection = new SqliteConnection($"Data Source={file};Pooling=False");
            _connection.Open();
            using var pragma = _connection.CreateCommand();
            pragma.CommandText = "PRAGMA synchronous = OFF;";
            pragma.ExecuteNonQuery();
            var options = new DbContextOptionsBuilder<MakiDbContext>().UseMemoryCache(TestQueryCache);
            _options = (connectionPerContext
                ? options.UseSqlite(_connection.ConnectionString)
                : options.UseSqlite(_connection)).Options;
        }
        else
        {
            _pooled = CheckoutPooled();
            _pooledGeneration = Volatile.Read(ref _pooled.Generation);
            _connection = _pooled.Connection;
            _options = _pooled.Options;
        }
    }

    private static bool TryDeserializeInto(SqliteConnection destination, byte[] templateBytes)
    {
        if (!_deserializeAvailable || destination.Handle is null)
        {
            return false;
        }

        var addedRef = false;
        var buffer = IntPtr.Zero;
        try
        {
            destination.Handle.DangerousAddRef(ref addedRef);
            var dbPtr = destination.Handle.DangerousGetHandle();
            buffer = NativeSqlite.sqlite3_malloc64((ulong)templateBytes.Length);
            if (buffer == IntPtr.Zero)
            {
                return false;
            }

            Marshal.Copy(templateBytes, 0, buffer, templateBytes.Length);
            const uint FreeOnClose = 1;
            const uint Resizeable = 2;
            var rc = NativeSqlite.sqlite3_deserialize(
                dbPtr,
                "main",
                buffer,
                templateBytes.Length,
                templateBytes.Length,
                FreeOnClose | Resizeable);
            // SQLITE_DESERIALIZE_FREEONCLOSE transfers ownership to SQLite even when sqlite3_deserialize returns an error.
            buffer = IntPtr.Zero;
            return rc == 0;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _deserializeAvailable = false;
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero)
            {
                NativeSqlite.sqlite3_free(buffer);
            }

            if (addedRef)
            {
                destination.Handle.DangerousRelease();
            }
        }
    }

    private static class NativeSqlite
    {
        [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr sqlite3_malloc64(ulong n);

        [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
        internal static extern void sqlite3_free(IntPtr ptr);

        [DllImport("e_sqlite3", CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_deserialize(
            IntPtr db,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string zSchema,
            IntPtr pData,
            long szDb,
            long szBuf,
            uint mFlags);
    }

    private static void SeedOwnerUser(MakiDbContext db)
    {
        // Every per-user table has a foreign key to AspNetUsers now, so a fixture with no user at all
        // cannot store a single page of reading progress. EnsureCreated runs no migrations, so the
        // placeholder admin the multi-user migration inserts does not exist here; seed the same id
        // it uses, and tests that only care about reading get an owner for free.
        db.Users.Add(new MakiUser
        {
            UserName = "owner",
            NormalizedUserName = "OWNER",
            Permissions = MakiPermission.None,
            AllRootFolders = true,
            MaxContentRating = "erotica",
            SecurityStamp = Guid.NewGuid().ToString(),
            ConcurrencyStamp = Guid.NewGuid().ToString(),
            LockoutEnabled = true,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        db.SaveChanges();
    }

    private static byte[] LoadOrBuildTemplateBytes()
    {
        var cacheName = $"maki-test-db-v1-{TestMigrations.DataAssemblyFingerprint}.db";
        var cachePath = Path.Combine(Path.GetTempPath(), cacheName);
        try
        {
            if (File.Exists(cachePath))
            {
                var cached = File.ReadAllBytes(cachePath);
                if (cached.Length > 4096)
                {
                    return cached;
                }
            }
        }
        catch
        {
        }

        var temp = Path.Combine(Path.GetTempPath(), $"maki-test-db-build-{Guid.NewGuid():N}.db");
        try
        {
            using (var conn = new SqliteConnection($"Data Source={temp};Pooling=False"))
            {
                conn.Open();
                using var pragma = conn.CreateCommand();
                pragma.CommandText = "PRAGMA synchronous = OFF; PRAGMA journal_mode = MEMORY;";
                pragma.ExecuteNonQuery();

                var options = new DbContextOptionsBuilder<MakiDbContext>()
                    .UseSqlite(conn)
                    .UseMemoryCache(TestQueryCache)
                    .Options;

                using var db = new MakiDbContext(options);
                db.Database.EnsureCreated();
                db.Database.ExecuteSqlRaw(ActivityPrivacyTrigger.Create);
                SeedOwnerUser(db);
            }

            var bytes = File.ReadAllBytes(temp);
            string? tmp = null;
            try
            {
                tmp = $"{cachePath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, cachePath, overwrite: true);
            }
            catch
            {
                if (tmp is not null)
                {
                    try { File.Delete(tmp); } catch { }
                }
            }

            try
            {
                foreach (var stale in Directory.EnumerateFiles(Path.GetTempPath(), "maki-test-db-v1-*.db"))
                {
                    if (!string.Equals(Path.GetFileName(stale), cacheName, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(stale); } catch { }
                    }
                }
            }
            catch
            {
            }

            return bytes;
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static void CloneTemplateInto(SqliteConnection destination)
    {
        if (!TemplatePool.TryTake(out var template))
        {
            template = CreateTemplateClone();
        }

        try
        {
            template.BackupDatabase(destination);
        }
        finally
        {
            TemplatePool.Add(template);
        }
    }

    private static SqliteConnection CreateTemplateClone()
    {
        lock (TemplateLock)
        {
            if (_masterTemplate is null)
            {
                var master = new SqliteConnection("DataSource=:memory:");
                master.Open();
                var options = new DbContextOptionsBuilder<MakiDbContext>()
                    .UseSqlite(master)
                    .UseMemoryCache(TestQueryCache)
                    .Options;

                using var db = new MakiDbContext(options);
                db.Database.EnsureCreated();
                db.Database.ExecuteSqlRaw(ActivityPrivacyTrigger.Create);
                SeedOwnerUser(db);
                _masterTemplate = master;
            }

            var copy = new SqliteConnection("DataSource=:memory:");
            copy.Open();
            _masterTemplate.BackupDatabase(copy);
            return copy;
        }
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
        if (_pooled is not null)
        {
            _pooled.UsedDistinctSeriesIds = true;
        }

        using var seq = _connection.CreateCommand();
        seq.CommandText = "INSERT INTO sqlite_sequence (name, seq) VALUES ($table, $base)";
        seq.Parameters.AddWithValue("$table", table);
        seq.Parameters.AddWithValue("$base", Interlocked.Increment(ref _blocks) * 1_000_000L);
        seq.ExecuteNonQuery();
        return this;
    }

    /// <summary>The options behind every context here, for a test that needs its own scope.</summary>
    public DbContextOptions<MakiDbContext> Options
    {
        get
        {
            if (_pooled is not null)
            {
                _pooled.UncheckedOptionsAccessed = true;
            }

            return _options;
        }
    }

    private MakiDbContext TrackContext(MakiDbContext ctx)
    {
        if (_pooled is not null)
        {
            ContextLeases.AddOrUpdate(ctx, new PooledLease(_pooled, _pooledGeneration));
        }

        return ctx;
    }

    public MakiDbContext NewContext()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return TrackContext(new MakiDbContext(_options));
    }

    /// <summary>
    /// A context scoped to one user, the way <c>CurrentUserMiddleware</c> scopes a request's. Needed by
    /// anything under test that reads its owner off the scope rather than taking it as a parameter —
    /// <c>ReaderService</c> and the controllers — and by any test that wants to prove one user cannot
    /// see another's rows.
    /// </summary>
    public MakiDbContext NewContext(int userId, bool allRootFolders = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var scope = new DataScope();
        scope.SetUser(userId, allRootFolders);
        return TrackContext(new MakiDbContext(_options, scope));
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

    private static readonly ILocalizer SharedLocalizer = new TestLocalizer();
    private static readonly IUserLocaleResolver SharedLocaleResolver = new TestUserLocaleResolver();
    private static readonly InboxRenderer SharedInboxRenderer = new(SharedLocalizer);

    /// <summary>A scope factory whose scopes each resolve a fresh context over this same DB.</summary>
    public IServiceScopeFactory ScopeFactory(IUserLocaleResolver? locales = null)
    {
        if (locales is null)
        {
            return _defaultScopeFactory ??= new DirectScopeFactory(this, SharedLocaleResolver);
        }

        return new DirectScopeFactory(this, locales);
    }

    private sealed class DirectScopeFactory : IServiceScopeFactory
    {
        private readonly TestDb _owner;
        private readonly IUserLocaleResolver _locales;
        private readonly EventBroadcaster _broadcaster;

        public DirectScopeFactory(TestDb owner, IUserLocaleResolver locales)
        {
            _owner = owner;
            _locales = locales;
            _broadcaster = new EventBroadcaster(new NoopHubContext(), this);
        }

        public IServiceScope CreateScope() => new DirectScope(_owner, _locales, _broadcaster, this);

        private sealed class DirectScope(
            TestDb owner,
            IUserLocaleResolver locales,
            EventBroadcaster broadcaster,
            IServiceScopeFactory factory) : IServiceScope, IServiceProvider
        {
            private MakiDbContext? _db;

            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type serviceType)
            {
                if (serviceType == typeof(MakiDbContext)) return _db ??= owner.NewContext();
                if (serviceType == typeof(EventBroadcaster)) return broadcaster;
                if (serviceType == typeof(ILocalizer)) return SharedLocalizer;
                if (serviceType == typeof(IUserLocaleResolver)) return locales;
                if (serviceType == typeof(InboxRenderer)) return SharedInboxRenderer;
                if (serviceType == typeof(IServiceScopeFactory)) return factory;
                if (serviceType == typeof(IServiceProvider)) return this;
                return null;
            }

            public void Dispose() => _db?.Dispose();
        }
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_pooled is not null)
        {
            ReturnPooled(_pooled);
            return;
        }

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
