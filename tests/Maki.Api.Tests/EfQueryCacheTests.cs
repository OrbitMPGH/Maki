using System.Linq.Expressions;
using Maki.Api.Jobs;
using Maki.Api.Services;
using Maki.Core.Entities;
using Maki.Core.Sources;
using Maki.Data;
using Maki.Metadata.MangaBaka;
using Maki.Metadata.Catalogue;
using Maki.Metadata.CoRead;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Maki.Metadata.ReaderCohorts;
using Maki.Metadata.RecoGraph;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Api.Tests;

public sealed class EfQueryCacheTests : IDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private readonly FakeClock _clock = new();
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public EfQueryCacheTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    [Fact]
    public void An_unused_query_expires_while_a_query_in_use_stays_compiled()
    {
        using var cache = new EfQueryCache(Window, _clock);
        var options = Options(cache);
        using (var db = new MakiDbContext(options))
        {
            db.Database.EnsureCreated();
        }

        Count(options, 1);
        var hot = NonModelKeys(cache);
        Assert.NotEmpty(hot);

        Count(options, 2);
        var cold = NonModelKeys(cache).Except(hot).ToList();
        Assert.NotEmpty(cold);

        _clock.Advance(TimeSpan.FromMinutes(6));
        Count(options, 1);
        _clock.Advance(TimeSpan.FromMinutes(6));
        cache.Sweep();

        var left = NonModelKeys(cache);
        Assert.All(hot, key => Assert.Contains(key, left));
        Assert.All(cold, key => Assert.DoesNotContain(key, left));
        var runtimeModels = RuntimeModelKeys(cache);
        Assert.Single(runtimeModels);
        Assert.Empty(DesignTimeModelKeys(cache));
        // Design-time model from EnsureCreated also expires alongside the cold queries.
        WaitFor(() => cache.PendingEvictions >= cold.Count + 1);
        Assert.Equal(cold.Count + 1, cache.PendingEvictions);
    }

    [Fact]
    public void The_model_survives_expiry_and_size_pressure()
    {
        // The model takes 250 of the 500, leaving room for 25 query and command entries.
        using var cache = new EfQueryCache(Window, _clock, sizeLimit: 500);
        var options = Options(cache);
        IModel model;
        using (var db = new MakiDbContext(options))
        {
            db.Database.EnsureCreated();
            model = db.Model;
        }

        var runtimeModels = RuntimeModelKeys(cache);
        Assert.Single(runtimeModels);
        Assert.Single(DesignTimeModelKeys(cache));

        for (var i = 0; i < 60; i++)
        {
            Count(options, i);
        }

        WaitFor(() => cache.PendingEvictions > 0);

        _clock.Advance(TimeSpan.FromDays(3));
        cache.Sweep();

        Assert.Equal(runtimeModels.ToHashSet(), ModelKeys(cache).ToHashSet());
        Assert.Empty(DesignTimeModelKeys(cache));
        Assert.Empty(NonModelKeys(cache));
        using var after = new MakiDbContext(options);
        Assert.Same(model, after.Model);
    }

    /// <summary>
    /// The model built ahead at startup belongs to EF's own services. If the app's contexts got other
    /// ones they would build the model a second time and the head start would be lost.
    /// </summary>
    [Fact]
    public void The_model_built_ahead_is_the_one_the_apps_contexts_use()
    {
        MakiDbContext.BuildSharedModel();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<MakiDbContext>(options => options.UseSqlite(_connection));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var app = scope.ServiceProvider.GetRequiredService<MakiDbContext>();
        using var ahead = MakiDbContext.ForModel();

        Assert.Same(ahead.GetService<IModelSource>(), app.GetService<IModelSource>());
        Assert.Same(ahead.Model, app.Model);
    }

    [Fact]
    public void EvictDesignTimeModels_drops_the_design_time_model_while_keeping_the_runtime_model()
    {
        using var cache = new EfQueryCache(Window, _clock);
        var options = Options(cache);
        IModel model;
        using (var db = new MakiDbContext(options))
        {
            db.Database.EnsureCreated();
            model = db.Model;
        }

        Assert.Single(RuntimeModelKeys(cache));
        Assert.Single(DesignTimeModelKeys(cache));

        var removed = cache.EvictDesignTimeModels();

        Assert.Equal(1, removed);
        Assert.Single(RuntimeModelKeys(cache));
        Assert.Empty(DesignTimeModelKeys(cache));
        Assert.Equal(0, cache.EvictDesignTimeModels());
        using var after = new MakiDbContext(options);
        Assert.Same(model, after.Model);
    }

    [Fact]
    public void EvictDesignTimeModels_during_a_design_time_build_still_evicts_it_once_committed()
    {
        using var cache = new EfQueryCache(Window, _clock);
        using var db = new MakiDbContext(Options(cache));
        var key = new MakiModelCacheKey(db, designTime: true);

        using (var entry = cache.CreateEntry(key))
        {
            entry.Value = new object();
            entry.Size = 1;
            Assert.Equal(0, cache.EvictDesignTimeModels());
        }

        Assert.Single(DesignTimeModelKeys(cache));
        Assert.Equal(1, cache.EvictDesignTimeModels());
        Assert.Empty(DesignTimeModelKeys(cache));
    }

    [Fact]
    public void Rebuilding_an_evicted_design_time_model_preserves_the_pinned_runtime_model_and_compiled_queries()
    {
        using var cache = new EfQueryCache(Window, _clock);
        var options = Options(cache);
        IModel originalModel;
        using (var db = new MakiDbContext(options))
        {
            db.Database.EnsureCreated();
            originalModel = db.Model;
        }

        Count(options, 7);
        var warmQueries = NonModelKeys(cache).ToHashSet();
        Assert.NotEmpty(warmQueries);

        Assert.Equal(1, cache.EvictDesignTimeModels());
        Assert.Empty(DesignTimeModelKeys(cache));

        // Requesting IDesignTimeModel again makes EF rebuild and try to re-store both models.
        using (var db = new MakiDbContext(options))
        {
            Assert.NotEmpty(db.GetService<IDesignTimeModel>().Model.GetEntityTypes());
        }

        Assert.Single(DesignTimeModelKeys(cache));
        using (var after = new MakiDbContext(options))
        {
            Assert.Same(originalModel, after.Model);
        }

        // Running the same query must hit the existing compiled query rather than recompiling under a new model identity.
        Count(options, 7);
        Assert.Equal(warmQueries, NonModelKeys(cache).ToHashSet());
    }

    [Fact]
    public void A_zero_window_keeps_every_query()
    {
        using var cache = new EfQueryCache(window: null, _clock);
        cache.Set("query", new object(), new MemoryCacheEntryOptions { Size = 10 });

        _clock.Advance(TimeSpan.FromDays(30));
        cache.Sweep();

        Assert.True(cache.TryGetValue("query", out _));
    }

    [Fact]
    public void An_expiry_the_caller_set_is_kept()
    {
        using var cache = new EfQueryCache(Window, _clock);
        using (var entry = cache.CreateEntry("query"))
        {
            entry.Value = new object();
            entry.Size = 10;
            entry.SlidingExpiration = TimeSpan.FromHours(2);
        }

        _clock.Advance(TimeSpan.FromHours(1));
        cache.Sweep();

        Assert.True(cache.TryGetValue("query", out _));
    }

    [Fact]
    public async Task The_idle_job_collects_only_once_enough_queries_expired()
    {
        using var cache = new EfQueryCache(Window, _clock);
        var collects = 0;
        var job = Job(cache, () => collects++);

        await job.Execute(null!);
        Assert.Equal(0, collects);

        Expire(cache, "a", 10);
        await job.Execute(null!);
        Assert.Equal(0, collects);
        Assert.Equal(10, cache.PendingEvictions);

        Expire(cache, "b", EfQueryCache.MinEvictionsToCollect);
        await job.Execute(null!);
        Assert.Equal(1, collects);
        Assert.Equal(0, cache.PendingEvictions);

        await job.Execute(null!);
        Assert.Equal(1, collects);
    }

    [Fact]
    public void The_window_defaults_to_twenty_minutes_and_zero_keeps_everything()
    {
        Assert.Equal(20, EfQueryCache.ResolveMinutes(null));
        Assert.Equal(20, EfQueryCache.ResolveMinutes("nope"));
        Assert.Equal(0, EfQueryCache.ResolveMinutes("0"));

        var expectedMinutes = EfQueryCache.ResolveMinutes(Environment.GetEnvironmentVariable(EfQueryCache.WindowMinutesVariable));
        Assert.Equal(
            expectedMinutes > 0 ? TimeSpan.FromMinutes(expectedMinutes) : (TimeSpan?)null,
            EfQueryCache.Shared.SlidingWindow);
    }

    [Fact]
    public void Disposing_a_cache_entry_twice_counts_at_most_one_eviction()
    {
        using var cache = new EfQueryCache(Window, _clock);
        var entry = cache.CreateEntry("dup");
        entry.Value = new object();
        entry.Size = 10;
        entry.Dispose();
        entry.Dispose();

        _clock.Advance(Window + TimeSpan.FromMinutes(1));
        cache.Sweep();
        WaitFor(() => cache.PendingEvictions >= 1);
        Thread.Sleep(50);

        Assert.Equal(1, cache.PendingEvictions);
    }

    [Fact]
    public void Contexts_without_their_own_cache_use_the_shared_one()
    {
        var options = new DbContextOptionsBuilder<MakiDbContext>().UseSqlite(_connection).Options;
        using var db = new MakiDbContext(options);

        var core = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();

        Assert.Same(EfQueryCache.Shared, core?.MemoryCache);
    }

    [Fact]
    public void Contexts_with_their_own_cache_do_not_share_the_process_cache()
    {
        using var isolated = new EfQueryCache(Window, _clock);
        var options = new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite(_connection)
            .UseMemoryCache(isolated)
            .Options;
        using var db = new MakiDbContext(options);

        var core = db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();

        Assert.Same(isolated, core?.MemoryCache);
    }

    private void Expire(EfQueryCache cache, string prefix, int count)
    {
        var before = cache.PendingEvictions;
        for (var i = 0; i < count; i++)
        {
            cache.Set($"{prefix}{i}", new object(), new MemoryCacheEntryOptions { Size = 10 });
        }

        _clock.Advance(Window + TimeSpan.FromMinutes(1));
        cache.Sweep();
        // Eviction callbacks run on the thread pool, so the job's own sweep may not see them yet.
        WaitFor(() => cache.PendingEvictions >= before + count);
    }

    private static ArtifactIdleUnloadJob Job(EfQueryCache cache, Action collect)
    {
        var staging = Path.GetTempPath();
        var dump = new MangaBakaDumpOptions("", staging);
        return new ArtifactIdleUnloadJob(
            new CatalogueIndexCache(dump, NullLogger<CatalogueIndexCache>.Instance),
            new VectorIndexCache(new EmbeddingOptions("", "", "", EmbeddingModelProfile.Base), dump,
                NullLogger<VectorIndexCache>.Instance),
            new CoReadCache(new CoReadOptions("", staging), NullLogger<CoReadCache>.Instance),
            new EaseCache(new EaseOptions(""), NullLogger<EaseCache>.Instance),
            new RecoGraphCache(new RecoGraphOptions("", staging), NullLogger<RecoGraphCache>.Instance),
            new ReaderCohortCache(new ReaderCohortOptions("", staging), NullLogger<ReaderCohortCache>.Instance),
            new SourceChapterListCache(TimeProvider.System, NullLogger<SourceChapterListCache>.Instance),
            NullLogger<ArtifactIdleUnloadJob>.Instance,
            new CoreIdleCleanup(NullLogger<CoreIdleCleanup>.Instance, collect: collect, clearSqlitePools: () => false, readManagedHeapBytes: () => 0),
            queryCache: cache);
    }

    private DbContextOptions<MakiDbContext> Options(EfQueryCache cache) =>
        new DbContextOptionsBuilder<MakiDbContext>()
            .UseSqlite(_connection)
            .UseMemoryCache(cache)
            .Options;

    /// <summary>A query whose shape differs per <paramref name="threshold"/>: a literal constant is part of EF Core's cache key.</summary>
    private static void Count(DbContextOptions<MakiDbContext> options, int threshold)
    {
        var series = Expression.Parameter(typeof(Series));
        var filter = Expression.Lambda<Func<Series, bool>>(
            Expression.GreaterThan(Expression.Property(series, nameof(Series.Id)), Expression.Constant(threshold)),
            series);
        using var db = new MakiDbContext(options);
        _ = db.Series.Where(filter).Count();
    }

    private static List<object> ModelKeys(EfQueryCache cache) =>
        cache.Keys.Where(k => k is ModelCacheKey).ToList();

    private static List<object> RuntimeModelKeys(EfQueryCache cache) =>
        cache.Keys.Where(k => k is ModelCacheKey and not MakiModelCacheKey { DesignTime: true }).ToList();

    private static List<object> DesignTimeModelKeys(EfQueryCache cache) =>
        cache.Keys.Where(k => k is MakiModelCacheKey { DesignTime: true }).ToList();

    private static List<object> NonModelKeys(EfQueryCache cache) =>
        cache.Keys.Where(k => k is not ModelCacheKey).ToList();

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "timed out");
            Thread.Sleep(10);
        }
    }

    private sealed class FakeClock : ISystemClock
    {
        public DateTimeOffset UtcNow { get; private set; } = new(2026, 11, 23, 12, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => UtcNow += by;
    }
}
