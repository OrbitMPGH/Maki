using Maki.Api.Auth;
using Maki.Api.Controllers;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Security;
using Maki.Core.Entities;
using Maki.Core.Kavita;
using Maki.Core.Metadata;
using Maki.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maki.Api.Tests;

public class MetadataRefreshRaceTests : IDisposable
{
    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private static SeriesMetadata ProviderValues() => new()
    {
        ProviderId = "42",
        Title = "Provider Title",
        Description = "Provider synopsis",
        Status = SeriesStatus.Completed,
        TotalChapters = 120,
    };

    [Fact]
    public async Task A_hand_edit_saved_while_the_job_waits_on_the_provider_survives_the_refresh()
    {
        var id = _db.SeedSeries("Old Title", configure: s =>
        {
            s.MangaBakaId = 42;
            s.Overview = "Old synopsis";
        });
        var provider = new EditingProvider(ProviderValues(), async () =>
        {
            await using var db = _db.NewContext();
            var series = await db.Series.SingleAsync(s => s.Id == id);
            series.Title = "My Title";
            series.LockedFields |= SeriesMetadataField.Title;
            await db.SaveChangesAsync();
        });
        var job = new MetadataRefreshJob(Scopes(provider), NullLogger<MetadataRefreshJob>.Instance);

        Assert.True(await job.RefreshSeriesAsync(id, CancellationToken.None));

        await using var read = _db.NewContext();
        var stored = await read.Series.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal("My Title", stored.Title);
        Assert.Equal(SeriesMetadataField.Title, stored.LockedFields);
        Assert.Equal("Provider synopsis", stored.Overview);
        Assert.Equal(SeriesStatus.Completed, stored.Status);
    }

    // The dump merging a series' MangaBaka id into another moved its identity key, splitting its stats in two,
    // and could give two library series one id (bug hunt L20-01).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task A_merged_mangabaka_id_rekeys_the_series_stats_unless_another_series_holds_it(bool taken, bool bulk)
    {
        var id = _db.SeedSeries("Merged", configure: s => s.MangaBakaId = 42);
        if (taken)
        {
            _db.SeedSeries("Other", configure: s => s.MangaBakaId = 200);
        }

        await using (var seed = _db.NewContext())
        {
            seed.StatsEvents.Add(new StatsEvent
            {
                Type = StatsEventType.ChaptersRead, Timestamp = DateTime.UtcNow, SeriesId = id, SeriesKey = "mb:42",
                SeriesTitle = "Merged", Value = 1,
            });
            await seed.SaveChangesAsync();
        }

        var merged = new SeriesMetadata
        {
            ProviderId = "42", Title = "Merged", Status = SeriesStatus.Completed, MangaBakaId = 200,
        };
        if (bulk)
        {
            using var services = SeriesBulkTestKit.Services(_db, s =>
            {
                s.AddScoped(_ => new SeriesMetadataRefreshService([new EditingProvider(merged, null)], null!));
                s.AddSingleton(new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(),
                    _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance));
            });
            var operations = new SeriesBulkOperations();
            var operation = operations.Enqueue(SeriesBulkAction.RefreshMetadata, [id],
                SeriesBulkTestKit.Caller(_db.SeedUser("alice", MakiPermission.EditMetadata), true));
            await SeriesBulkTestKit.Worker(services, operations).RunAsync(operation, default);
            Assert.Empty(operation.Snapshot().Failures);
        }
        else
        {
            var job = new MetadataRefreshJob(Scopes(new EditingProvider(merged, null)), NullLogger<MetadataRefreshJob>.Instance);
            Assert.True(await job.RefreshSeriesAsync(id, CancellationToken.None));
        }

        await using var read = _db.NewContext();
        var expected = taken ? 42 : 200;
        Assert.Equal(expected, (await read.Series.AsNoTracking().SingleAsync(s => s.Id == id)).MangaBakaId);
        Assert.Equal($"mb:{expected}", (await read.StatsEvents.IgnoreQueryFilters().AsNoTracking().SingleAsync()).SeriesKey);
    }

    [Fact]
    public async Task A_series_deleted_while_the_job_waits_is_skipped()
    {
        var id = _db.SeedSeries("Gone", configure: s => s.MangaBakaId = 42);
        var provider = new EditingProvider(ProviderValues(), async () =>
        {
            await using var db = _db.NewContext();
            await db.Series.Where(s => s.Id == id).ExecuteDeleteAsync();
        });
        var job = new MetadataRefreshJob(Scopes(provider), NullLogger<MetadataRefreshJob>.Instance);

        Assert.False(await job.RefreshSeriesAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task A_pass_refreshes_every_stale_series_in_chunks()
    {
        var ids = Enumerable.Range(0, MetadataRefreshJob.ChunkSize * 2 + 7)
            .Select(i => _db.SeedSeries($"Series {i}", configure: s => s.MangaBakaId = 1000 + i))
            .ToList();
        var fresh = _db.SeedSeries("Fresh", configure: s =>
        {
            s.MangaBakaId = 5;
            s.LastMetadataRefresh = DateTime.UtcNow;
        });
        var provider = new EditingProvider(ProviderValues(), null);

        await new MetadataRefreshJob(Scopes(provider), NullLogger<MetadataRefreshJob>.Instance).Execute(new TestJobContext());

        await using var read = _db.NewContext();
        var stored = await read.Series.AsNoTracking().ToListAsync();
        Assert.All(stored.Where(s => ids.Contains(s.Id)), s =>
        {
            Assert.Equal("Provider synopsis", s.Overview);
            Assert.NotNull(s.LastMetadataRefresh);
        });
        Assert.Null(stored.Single(s => s.Id == fresh).Overview);
        Assert.Equal(ids.Count, provider.Calls);
    }

    [Fact]
    public async Task A_hand_edit_saved_while_a_chunk_waits_on_the_provider_survives_the_refresh()
    {
        var first = _db.SeedSeries("First", configure: s => s.MangaBakaId = 1);
        var edited = _db.SeedSeries("Old Title", configure: s => s.MangaBakaId = 42);
        var once = 0;
        var provider = new EditingProvider(ProviderValues(), async () =>
        {
            if (Interlocked.Increment(ref once) != 1)
            {
                return;
            }

            await using var db = _db.NewContext();
            var series = await db.Series.SingleAsync(s => s.Id == edited);
            series.Title = "My Title";
            series.LockedFields |= SeriesMetadataField.Title;
            await db.SaveChangesAsync();
        });
        var job = new MetadataRefreshJob(Scopes(provider), NullLogger<MetadataRefreshJob>.Instance);

        Assert.Equal(2, await job.RefreshChunkAsync([first, edited], CancellationToken.None));

        await using var read = _db.NewContext();
        var stored = await read.Series.AsNoTracking().SingleAsync(s => s.Id == edited);
        Assert.Equal("My Title", stored.Title);
        Assert.Equal(SeriesMetadataField.Title, stored.LockedFields);
        Assert.Equal("Provider synopsis", stored.Overview);
        Assert.Equal("Provider Title", (await read.Series.AsNoTracking().SingleAsync(s => s.Id == first)).Title);
    }

    [Fact]
    public async Task A_series_deleted_while_its_chunk_waits_costs_only_that_series()
    {
        var kept = _db.SeedSeries("Kept", configure: s => s.MangaBakaId = 1);
        var gone = _db.SeedSeries("Gone", configure: s => s.MangaBakaId = 42);
        var provider = new EditingProvider(ProviderValues(), async () =>
        {
            await using var db = _db.NewContext();
            await db.Series.Where(s => s.Id == gone).ExecuteDeleteAsync();
        });
        var job = new MetadataRefreshJob(Scopes(provider), NullLogger<MetadataRefreshJob>.Instance);

        Assert.Equal(1, await job.RefreshChunkAsync([kept, gone], CancellationToken.None));

        await using var read = _db.NewContext();
        Assert.Equal("Provider synopsis", (await read.Series.AsNoTracking().SingleAsync(s => s.Id == kept)).Overview);
    }

    [Fact]
    public async Task A_chunk_whose_save_fails_is_refreshed_one_series_at_a_time()
    {
        var ids = Enumerable.Range(0, 5).Select(i => _db.SeedSeries($"Series {i}", configure: s => s.MangaBakaId = 10 + i)).ToList();
        var failing = new FailFirstMultiSeriesSave();
        var services = new ServiceCollection();
        services.AddScoped(_ => new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(_db.Options).AddInterceptors(failing).Options));
        services.AddScoped(_ => new SeriesMetadataRefreshService([new EditingProvider(ProviderValues(), null)], null!));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        await new MetadataRefreshJob(scopes, NullLogger<MetadataRefreshJob>.Instance).Execute(new TestJobContext());

        Assert.True(failing.Failed);
        await using var read = _db.NewContext();
        Assert.All(await read.Series.AsNoTracking().Where(s => ids.Contains(s.Id)).ToListAsync(),
            s => Assert.Equal("Provider synopsis", s.Overview));
    }

    [Fact]
    public async Task A_hand_edit_cannot_land_between_the_chunk_reading_its_rows_and_saving_them()
    {
        var file = Path.Combine(Path.GetTempPath(), $"maki-metadata-{Guid.NewGuid():N}.db");
        using var fileDb = new TestDb(file);
        var id = fileDb.SeedSeries("Old Title", configure: s => s.MangaBakaId = 42);
        int? editError = null;
        var edit = $"UPDATE \"Series\" SET \"Title\" = 'My Title', \"LockedFields\" = {(int)SeriesMetadataField.Title} WHERE \"Id\" = {id}";
        var interceptor = new BeforeSave(() =>
        {
            using var other = fileDb.OpenOtherConnection();
            using var command = other.CreateCommand();
            command.CommandText = edit;
            command.CommandTimeout = 1;
            try
            {
                command.ExecuteNonQuery();
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex)
            {
                editError = ex.SqliteErrorCode;
            }
        });
        var services = new ServiceCollection();
        services.AddScoped(_ => new MakiDbContext(
            new DbContextOptionsBuilder<MakiDbContext>(fileDb.Options).AddInterceptors(interceptor).Options));
        services.AddScoped(_ => new SeriesMetadataRefreshService([new EditingProvider(ProviderValues(), null)], null!));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        Assert.Equal(1, await new MetadataRefreshJob(scopes, NullLogger<MetadataRefreshJob>.Instance)
            .RefreshChunkAsync([id], CancellationToken.None));

        // SQLITE_BUSY: the chunk read its rows under the write lock, so the edit waits for the commit.
        Assert.Equal(5, editError);
        using (var other = fileDb.OpenOtherConnection())
        using (var command = other.CreateCommand())
        {
            command.CommandText = edit;
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        await using var read = fileDb.NewContext();
        var stored = await read.Series.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal(("My Title", SeriesMetadataField.Title, "Provider synopsis"), (stored.Title, stored.LockedFields, stored.Overview));
    }

    private sealed class BeforeSave(Action action) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            action();
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class FailFirstMultiSeriesSave : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Failed && eventData.Context!.ChangeTracker.Entries<Series>().Count(e => e.State == EntityState.Modified) > 1)
            {
                Failed = true;
                throw new DbUpdateException("simulated");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Concurrent_edits_of_different_fields_keep_both_locks()
    {
        var id = _db.SeedSeries("Berserk", configure: s => s.MangaBakaId = 42);
        await using var first = _db.NewContext();
        await using var second = _db.NewContext();
        var a = Controller(first);
        var b = Controller(second);

        // Both contexts read the series before either saves, which is the race.
        var seriesA = await first.Series.SingleAsync(s => s.Id == id);
        var seriesB = await second.Series.SingleAsync(s => s.Id == id);
        Assert.Equal(SeriesMetadataField.None, seriesA.LockedFields | seriesB.LockedFields);

        Assert.IsType<OkObjectResult>(await a.Edit(
            id, new SeriesMetadataController.EditMetadataRequest(["totalChapters"], TotalChapters: 5), CancellationToken.None));
        Assert.IsType<OkObjectResult>(await b.Edit(
            id, new SeriesMetadataController.EditMetadataRequest(["status"], Status: "hiatus"), CancellationToken.None));

        await using var read = _db.NewContext();
        var stored = await read.Series.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal(SeriesMetadataField.TotalChapters | SeriesMetadataField.Status, stored.LockedFields);
        Assert.Equal(5, stored.TotalChapters);
        Assert.Equal(SeriesStatus.Hiatus, stored.Status);
    }

    [Fact]
    public async Task Resetting_one_field_does_not_drop_a_lock_another_request_added()
    {
        var id = _db.SeedSeries("Berserk", configure: s =>
        {
            s.MangaBakaId = 42;
            s.LockedFields = SeriesMetadataField.Title;
        });
        await using var resetting = _db.NewContext();
        var series = await resetting.Series.Include(s => s.RootFolder).SingleAsync(s => s.Id == id);
        Assert.Equal(SeriesMetadataField.Title, series.LockedFields);

        await using (var other = _db.NewContext())
        {
            Assert.IsType<OkObjectResult>(await Controller(other).Edit(
                id, new SeriesMetadataController.EditMetadataRequest(["status"], Status: "hiatus"), CancellationToken.None));
        }

        // The reset's context still believes only Title is locked.
        Assert.IsType<OkObjectResult>(await Controller(resetting).Reset(
            id, new SeriesMetadataController.ResetMetadataRequest(["title"]), CancellationToken.None));

        await using var read = _db.NewContext();
        var stored = await read.Series.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal(SeriesMetadataField.Status, stored.LockedFields);
        Assert.Equal(SeriesStatus.Hiatus, stored.Status);
        Assert.Equal("Provider Title", stored.Title);
    }

    [Fact]
    public async Task A_reset_sees_a_hand_edit_saved_while_it_waited_on_the_provider()
    {
        var id = _db.SeedSeries("Berserk", configure: s =>
        {
            s.MangaBakaId = 42;
            s.LockedFields = SeriesMetadataField.Title;
        });
        var provider = new EditingProvider(ProviderValues(), async () =>
        {
            await using var db = _db.NewContext();
            var series = await db.Series.SingleAsync(s => s.Id == id);
            series.TotalChapters = 7;
            series.LockedFields |= SeriesMetadataField.TotalChapters;
            await db.SaveChangesAsync();
        });
        await using var resetting = _db.NewContext();

        Assert.IsType<OkObjectResult>(await Controller(resetting, provider).Reset(
            id, new SeriesMetadataController.ResetMetadataRequest(["title"]), CancellationToken.None));

        await using var read = _db.NewContext();
        var stored = await read.Series.AsNoTracking().SingleAsync(s => s.Id == id);
        Assert.Equal(7, stored.TotalChapters);
        Assert.Equal(SeriesMetadataField.TotalChapters, stored.LockedFields);
        Assert.Equal("Provider Title", stored.Title);
    }

    private SeriesMetadataController Controller(MakiDbContext db, IMetadataProvider? provider = null) =>
        new(new TestLocalizer(), db, new SeriesMetadataRefreshService([provider ?? new EditingProvider(ProviderValues(), null)], null!),
            new SeriesMetadataChangeLog(db, new RecordingInbox(), new RecordingNotifications(), new TestUserLocaleResolver(),
                new TestLocalizer(), TimeProvider.System, NullLogger<SeriesMetadataChangeLog>.Instance),
            new SeriesIdentityService(db, NullLogger<SeriesIdentityService>.Instance),
            new TestCurrentUser(1),
            new KavitaScanService(new KavitaClient(new StubHttpClientFactory("{}")), new FakeAppSettings(),
                _db.ScopeFactory(), NullLogger<KavitaScanService>.Instance));

    private IServiceScopeFactory Scopes(IMetadataProvider provider)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _db.NewContext());
        services.AddScoped(_ => new SeriesMetadataRefreshService([provider], null!));
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private sealed class EditingProvider(SeriesMetadata metadata, Func<Task>? whileWaiting) : IMetadataProvider
    {
        private int _calls;

        public int Calls => _calls;

        public string Name => "stub";

        public Task<IReadOnlyList<MetadataSearchResult>> SearchAsync(
            string query, string maxContentRating, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSearchResult>>([]);

        public async Task<SeriesMetadata?> GetAsync(string providerId, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            if (whileWaiting is not null)
            {
                await whileWaiting();
            }

            return metadata;
        }
    }
}
