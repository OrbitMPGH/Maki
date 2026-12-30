using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Maki.Api.Auth;
using Maki.Api.Services;
using Maki.Core.Configuration;
using Maki.Core.Entities;
using Maki.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public sealed class StartupMigrationsAndRepairsTests : IDisposable
{
    private readonly CountingSqliteConnection _connection = new("DataSource=:memory:");

    public StartupMigrationsAndRepairsTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private sealed class CountingSqliteConnection(string connectionString) : SqliteConnection(connectionString)
    {
        public List<string> ExecutedCommands { get; } = [];

        protected override DbCommand CreateDbCommand() =>
            new CountingDbCommand(base.CreateDbCommand(), ExecutedCommands);
    }

    private sealed class CountingDbCommand(DbCommand inner, List<string> log) : DbCommand
    {
        [AllowNull]
        public override string CommandText
        {
            get => inner.CommandText;
            set => inner.CommandText = value;
        }

        public override int CommandTimeout
        {
            get => inner.CommandTimeout;
            set => inner.CommandTimeout = value;
        }

        public override CommandType CommandType
        {
            get => inner.CommandType;
            set => inner.CommandType = value;
        }

        public override bool DesignTimeVisible
        {
            get => inner.DesignTimeVisible;
            set => inner.DesignTimeVisible = value;
        }

        public override UpdateRowSource UpdatedRowSource
        {
            get => inner.UpdatedRowSource;
            set => inner.UpdatedRowSource = value;
        }

        protected override DbConnection? DbConnection
        {
            get => inner.Connection;
            set => inner.Connection = value;
        }

        protected override DbParameterCollection DbParameterCollection => inner.Parameters;

        protected override DbTransaction? DbTransaction
        {
            get => inner.Transaction;
            set => inner.Transaction = value;
        }

        public override void Cancel() => inner.Cancel();

        public override int ExecuteNonQuery()
        {
            log.Add(inner.CommandText);
            return inner.ExecuteNonQuery();
        }

        public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
        {
            log.Add(inner.CommandText);
            return inner.ExecuteNonQueryAsync(cancellationToken);
        }

        public override object? ExecuteScalar()
        {
            log.Add(inner.CommandText);
            return inner.ExecuteScalar();
        }

        public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
        {
            log.Add(inner.CommandText);
            return inner.ExecuteScalarAsync(cancellationToken);
        }

        public override void Prepare() => inner.Prepare();

        protected override DbParameter CreateDbParameter() => inner.CreateParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            log.Add(inner.CommandText);
            return inner.ExecuteReader(behavior);
        }

        protected override Task<DbDataReader> ExecuteDbDataReaderAsync(
            CommandBehavior behavior, CancellationToken cancellationToken)
        {
            log.Add(inner.CommandText);
            return inner.ExecuteReaderAsync(behavior, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class CountingInterceptor : DbCommandInterceptor
    {
        public List<string> Queries { get; } = [];

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Queries.Add(command.CommandText);
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Queries.Add(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }

    private MakiDbContext Context(CountingInterceptor? interceptor = null)
    {
        var builder = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection);
        if (interceptor is not null)
        {
            builder.AddInterceptors(interceptor);
        }

        return new MakiDbContext(builder.Options);
    }

    [Fact]
    public void Build_generated_migration_list_matches_ef_GetMigrations_exactly()
    {
        using var db = Context();
        var efMigrations = db.Database.GetMigrations().ToList();

        Assert.Equal(efMigrations.Count, MakiMigrationsInfo.MigrationCount);
        Assert.Equal(efMigrations, MakiMigrationsInfo.AllIds);
        Assert.Equal(efMigrations[^1], MakiMigrationsInfo.LatestMigrationId);
    }

    [Fact]
    public void StartupMigrations_WarmUpToDateDb_SkipsGetMigrationsReflection()
    {
        var called = false;
        var result = StartupMigrations.Check(
            MakiMigrationsInfo.AllIds,
            abandonedLock: false,
            () => { called = true; return MakiMigrationsInfo.AllIds; },
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);

        Assert.False(called);
        Assert.True(result.UsedFastPath);
        Assert.False(result.FreshDatabase);
        Assert.Empty(result.Pending);
        Assert.Empty(result.NewerThanBuild);
    }

    [Fact]
    public void StartupMigrations_FreshPendingGapDowngradeOrAbandonedLock_RunsFullCheck()
    {
        // Fresh database.
        var freshCalls = 0;
        var fresh = StartupMigrations.Check(
            [],
            abandonedLock: false,
            () => { freshCalls++; return MakiMigrationsInfo.AllIds; },
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);
        Assert.Equal(1, freshCalls);
        Assert.False(fresh.UsedFastPath);
        Assert.True(fresh.FreshDatabase);
        Assert.Equal(MakiMigrationsInfo.MigrationCount, fresh.Pending.Count);

        // Missing newest migration (normal upgrade).
        var upgradeCalls = 0;
        var older = MakiMigrationsInfo.AllIds.Take(MakiMigrationsInfo.MigrationCount - 1).ToList();
        var upgrade = StartupMigrations.Check(
            older,
            abandonedLock: false,
            () => { upgradeCalls++; return MakiMigrationsInfo.AllIds; },
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);
        Assert.Equal(1, upgradeCalls);
        Assert.False(upgrade.UsedFastPath);
        Assert.Equal([MakiMigrationsInfo.LatestMigrationId], upgrade.Pending);
        Assert.Empty(upgrade.NewerThanBuild);

        // Missing an earlier migration even though LatestMigrationId is applied (branch merge gap).
        var gapCalls = 0;
        var missingIndex = MakiMigrationsInfo.MigrationCount - 2;
        var gapped = MakiMigrationsInfo.AllIds.Where((_, idx) => idx != missingIndex).ToList();
        var gap = StartupMigrations.Check(
            gapped,
            abandonedLock: false,
            () => { gapCalls++; return MakiMigrationsInfo.AllIds; },
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);
        Assert.Equal(1, gapCalls);
        Assert.False(gap.UsedFastPath);
        Assert.Equal([MakiMigrationsInfo.AllIds[missingIndex]], gap.Pending);

        // Downgrade: database has a migration newer than this build.
        var downgradeCalls = 0;
        var futureId = "99991231235959_FutureMigration";
        var futureApplied = MakiMigrationsInfo.AllIds.Append(futureId).ToList();
        var downgrade = StartupMigrations.Check(
            futureApplied,
            abandonedLock: false,
            () => { downgradeCalls++; return MakiMigrationsInfo.AllIds; },
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);
        Assert.Equal(1, downgradeCalls);
        Assert.False(downgrade.UsedFastPath);
        Assert.Empty(downgrade.Pending);
        Assert.Equal([futureId], downgrade.NewerThanBuild);

        // Abandoned lock forces full check even when history looks current.
        var lockCalls = 0;
        var locked = StartupMigrations.Check(
            MakiMigrationsInfo.AllIds,
            abandonedLock: true,
            () => { lockCalls++; return MakiMigrationsInfo.AllIds; },
            MakiMigrationsInfo.AllIds,
            MakiMigrationsInfo.LatestMigrationId);
        Assert.Equal(1, lockCalls);
        Assert.False(locked.UsedFastPath);
        Assert.Empty(locked.Pending);
    }

    [Fact]
    public async Task StartupRepairs_WarmDb_UsesSingleBatchedMarkerQuery_AndSkipsCompletedServices()
    {
        using (var seed = Context())
        {
            seed.Database.EnsureCreated();
            foreach (var key in StartupRepairs.AllMarkerKeys)
            {
                seed.AppConfig.Add(new AppConfigEntry { Key = key, Value = "2026-12-25T00:00:00Z" });
            }

            await seed.SaveChangesAsync();
        }

        var interceptor = new CountingInterceptor();
        using var db = Context(interceptor);
        // Empty service provider proves zero repair services are even resolved when all markers exist.
        var emptyServices = new ServiceCollection().BuildServiceProvider();

        _connection.ExecutedCommands.Clear();
        var present = await StartupRepairs.LoadPresentMarkersAsync(db, CancellationToken.None);
        await StartupRepairs.RunBeforeCoverRepointAsync(emptyServices, present, CancellationToken.None);
        await StartupRepairs.RunAfterShortlistRekeyAsync(emptyServices, present, CancellationToken.None);

        Assert.Equal(StartupRepairs.AllMarkerKeys.Length, present.Count);
        // LoadPresentMarkersAsync executes exactly one parameterized SQL command directly on the
        // connection, with zero per-service EF Core marker queries compiled or executed.
        Assert.Single(_connection.ExecutedCommands);
        Assert.Empty(interceptor.Queries);
    }

    [Fact]
    public void StartupRepairs_AllMarkerKeys_MatchesEveryStartupRepairServiceMarkerKey()
    {
        Type[] repairServices =
        [
            typeof(StatsBackfillService),
            typeof(UpgradeProfileSeeder),
            typeof(SourceQualitySeeder),
            typeof(ReadingSessionBackfillService),
            typeof(SeriesCompletionBackfillService),
            typeof(SeriesIdentityRepairService),
            typeof(ImportPathRepairService),
            typeof(OidcLoginIssuerRepairService),
            typeof(ChapterFileDuplicateRepairService),
            typeof(BaoziChapterRenumberRepairService),
            typeof(TapasChapterRenumberRepairService),
        ];

        // Also scan Maki.Api so a new startup repair service with a public *MarkerKey constant cannot slip by.
        var discoveredTypes = typeof(StartupRepairs).Assembly
            .GetTypes()
            .Where(t => t.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Any(f => f.IsLiteral && f.FieldType == typeof(string)
                    && f.Name.EndsWith("MarkerKey", StringComparison.Ordinal)
                    && f.Name != "PreviousMarkerKey"))
            .ToHashSet();

        Assert.Equal(repairServices.ToHashSet(), discoveredTypes);

        var expectedKeys = repairServices
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static)
                .Where(f => f.IsLiteral && f.FieldType == typeof(string)
                    && f.Name.EndsWith("MarkerKey", StringComparison.Ordinal)
                    && f.Name != "PreviousMarkerKey")
                .Select(f => (string)f.GetRawConstantValue()!))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        var actualKeys = StartupRepairs.AllMarkerKeys
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(expectedKeys, actualKeys);
    }

    [Fact]
    public async Task StartupRepairs_WarmDbWithoutOidcConfigured_StillUsesSingleQuery()
    {
        using (var seed = Context())
        {
            seed.Database.EnsureCreated();
            foreach (var key in StartupRepairs.AllMarkerKeys.Where(k => k != OidcLoginIssuerRepairService.MarkerKey))
            {
                seed.AppConfig.Add(new AppConfigEntry { Key = key, Value = "2026-12-25T00:00:00Z" });
            }

            await seed.SaveChangesAsync();
        }

        var interceptor = new CountingInterceptor();
        using var db = Context(interceptor);
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton(new OidcRuntimeOptions());
        services.AddSingleton<ILogger<OidcLoginIssuerRepairService>>(NullLogger<OidcLoginIssuerRepairService>.Instance);
        services.AddSingleton<OidcLoginIssuerRepairService>();
        using var provider = services.BuildServiceProvider();

        _connection.ExecutedCommands.Clear();
        var present = await StartupRepairs.LoadPresentMarkersAsync(db, CancellationToken.None);
        await StartupRepairs.RunBeforeCoverRepointAsync(provider, present, CancellationToken.None);
        await StartupRepairs.RunAfterShortlistRekeyAsync(provider, present, CancellationToken.None);

        // OIDC authority is empty, so RunAfterMarkerCheckAsync postpones without re-querying AppConfig.
        Assert.Single(_connection.ExecutedCommands);
        Assert.Empty(interceptor.Queries);
    }

    [Fact]
    public async Task StartupRepairs_MissingMarker_RunsOnlyThatService_AndWritesItsMarker()
    {
        using (var seed = Context())
        {
            seed.Database.EnsureCreated();
            foreach (var key in StartupRepairs.AllMarkerKeys.Where(k => k != StatsBackfillService.MarkerKey))
            {
                seed.AppConfig.Add(new AppConfigEntry { Key = key, Value = "2026-12-25T00:00:00Z" });
            }

            await seed.SaveChangesAsync();
        }

        using var db = Context();
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<ILogger<StatsBackfillService>>(NullLogger<StatsBackfillService>.Instance);
        services.AddSingleton<StatsBackfillService>();
        using var provider = services.BuildServiceProvider();

        var present = await StartupRepairs.LoadPresentMarkersAsync(db, CancellationToken.None);
        Assert.DoesNotContain(StatsBackfillService.MarkerKey, present);

        await StartupRepairs.RunBeforeCoverRepointAsync(provider, present, CancellationToken.None);
        await StartupRepairs.RunAfterShortlistRekeyAsync(provider, present, CancellationToken.None);

        Assert.True(await db.AppConfig.AnyAsync(c => c.Key == StatsBackfillService.MarkerKey));
    }
}
