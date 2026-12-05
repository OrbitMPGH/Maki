using Maki.Metadata.MangaBaka;

namespace Maki.Metadata.Tests;

public class ScoreStandingsTests : IDisposable
{
    private readonly DumpDbBuilder _db = new();

    public void Dispose() => _db.Dispose();

    private ScoreStandings Standings(int minGroupSize = 3) =>
        new(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), minGroupSize);

    /// <summary>Ten manga ranked 1 to 10 by popularity, the popular two scoring 80 and 70.</summary>
    private void SeedManga(int count = 10)
    {
        for (var i = 1; i <= count; i++)
        {
            _db.AddSeries(i, $"Manga {i}", type: "manga", rating: i switch { 1 => 80, 2 => 70, _ => 40 }, popularityType: i);
        }
    }

    [Fact]
    public async Task Compares_against_the_most_popular_fifth_of_the_type()
    {
        SeedManga(15);

        var standing = await Standings().GetAsync("manga", 75);

        Assert.NotNull(standing);
        Assert.Equal("manga", standing.Group);
        Assert.Equal(3, standing.GroupSize);
        Assert.Equal(200.0 / 3, standing.Percentile, 6);
    }

    [Fact]
    public async Task A_type_with_too_few_popular_series_falls_back_to_all_of_them()
    {
        SeedManga(15);
        _db.AddSeries(100, "Lone OEL", type: "oel", rating: 90, popularityType: 1);

        var standing = await Standings().GetAsync("oel", 90);

        Assert.NotNull(standing);
        Assert.Equal(ScoreStandings.AllGroup, standing.Group);
        Assert.Equal(4, standing.GroupSize);
        Assert.Equal(75, standing.Percentile, 6);
    }

    [Fact]
    public async Task Novels_merged_rows_and_unranked_series_are_left_out()
    {
        SeedManga(15);
        _db.AddSeries(200, "Novel", type: "novel", rating: 99, popularityType: 1);
        _db.AddSeries(201, "Merged", state: "merged", mergedWith: "1", type: "manga", rating: 99, popularityType: 1);
        _db.AddSeries(202, "Unranked", type: "manga", rating: 99);

        var standing = await Standings().GetAsync("manga", 99);

        Assert.NotNull(standing);
        Assert.Equal(3, standing.GroupSize);
        Assert.Equal(100, standing.Percentile, 6);
    }

    [Fact]
    public async Task The_histogram_counts_half_point_bins_from_five_and_skips_lower_scores()
    {
        SeedManga(15);

        var standing = await Standings().GetAsync("manga", 70);

        Assert.NotNull(standing);
        Assert.Equal([0, 0, 0, 0, 1, 0, 1, 0, 0, 0], standing.Histogram);
    }

    [Fact]
    public async Task Shares_count_popular_series_at_or_above_each_point()
    {
        SeedManga(15);

        var shares = await Standings().GetSharesAsync();

        Assert.NotNull(shares);
        Assert.Equal(3, shares.GroupSize);
        Assert.Equal(101, shares.AtOrAbove.Count);
        Assert.Equal(100, shares.AtOrAbove[40], 6);
        Assert.Equal(200.0 / 3, shares.AtOrAbove[41], 6);
        Assert.Equal(200.0 / 3, shares.AtOrAbove[70], 6);
        Assert.Equal(100.0 / 3, shares.AtOrAbove[71], 6);
        Assert.Equal(0, shares.AtOrAbove[81], 6);
    }

    [Fact]
    public async Task An_unrated_series_has_no_standing()
    {
        SeedManga();

        Assert.Null(await Standings().GetAsync("manga", null));
    }

    [Fact]
    public async Task Only_the_warm_build_drops_the_dump_from_the_page_cache()
    {
        SeedManga(15);
        var dropped = new List<string>();
        var onDemand = new ScoreStandings(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), 3)
        {
            DropCache = dropped.Add,
        };

        await onDemand.GetAsync("manga", 75);
        await onDemand.GetSharesAsync();
        await onDemand.WarmAsync();
        Assert.Empty(dropped);

        var warmed = new ScoreStandings(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), 3)
        {
            DropCache = dropped.Add,
        };
        await warmed.WarmAsync();
        await warmed.WarmAsync();
        await warmed.GetAsync("manga", 75);

        Assert.Equal([_db.Path], dropped);
    }

    [Fact]
    public async Task A_replaced_dump_is_read_again()
    {
        SeedManga(15);
        var standings = Standings();
        Assert.Equal(3, (await standings.GetAsync("manga", 75))!.GroupSize);

        for (var i = 16; i <= 30; i++)
        {
            _db.AddSeries(i, $"Manga {i}", type: "manga", rating: 50, popularityType: i);
        }

        File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(6, (await standings.GetAsync("manga", 75))!.GroupSize);
    }

    [Fact]
    public async Task Prefetch_warms_without_dropping_page_cache_coalesces_and_handles_ties_and_custom_types()
    {
        // Five rows with identical rank 1 so keep = ceil(5 * 0.2) = 1 must stably pick the first inserted row (rating 95).
        _db.AddSeries(1, "Tie 1", type: "custom-web", rating: 95, popularityType: 1);
        _db.AddSeries(2, "Tie 2", type: "custom-web", rating: 55, popularityType: 1);
        _db.AddSeries(3, "Tie 3", type: "custom-web", rating: 55, popularityType: 1);
        _db.AddSeries(4, "Tie 4", type: "custom-web", rating: 55, popularityType: 1);
        _db.AddSeries(5, "Tie 5", type: "custom-web", rating: 55, popularityType: 1);

        var dropped = new List<string>();
        var builds = 0;
        using var releaseBuild = new ManualResetEventSlim(false);
        using var buildEntered = new ManualResetEventSlim(false);
        var standings = new ScoreStandings(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), minGroupSize: 1)
        {
            DropCache = dropped.Add,
            OnBuildLockAcquiredForTest = () =>
            {
                Interlocked.Increment(ref builds);
                buildEntered.Set();
                releaseBuild.Wait(TimeSpan.FromSeconds(5));
            },
        };

        standings.Prefetch();
        Assert.True(buildEntered.Wait(TimeSpan.FromSeconds(5)));
        var firstTask = standings.PrefetchTaskForTest;
        // Concurrent prefetches must coalesce instead of queuing extra background tasks.
        standings.Prefetch();
        standings.Prefetch();
        Assert.Same(firstTask, standings.PrefetchTaskForTest);

        releaseBuild.Set();
        await firstTask;

        // Snapshot is already built by Prefetch, so GetAsync returns without building again.
        var standing = await standings.GetAsync("custom-web", 95);

        Assert.Equal(1, Volatile.Read(ref builds));
        Assert.NotNull(standing);
        Assert.Equal("custom-web", standing.Group);
        Assert.Equal(1, standing.GroupSize);
        Assert.Equal(0, standing.Percentile, 6);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0, 0, 1], standing.Histogram);
        Assert.Empty(dropped);
    }

    [Fact]
    public async Task Prefetch_under_sqlite_lock_respects_busy_timeout_and_releases_build_lock_for_detail()
    {
        SeedManga(15);

        using var lockEntered = new ManualResetEventSlim(false);
        var standings = new ScoreStandings(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), minGroupSize: 3)
        {
            BusyTimeoutMs = 100,
            OnBuildLockAcquiredForTest = () => lockEntered.Set(),
        };

        using var writer = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_db.Path};Pooling=False");
        writer.Open();
        using (var tx = writer.BeginTransaction())
        {
            using (var cmd = writer.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE series SET title = title WHERE id = 1";
                cmd.ExecuteNonQuery();
            }

            standings.Prefetch();
            Assert.True(lockEntered.Wait(TimeSpan.FromSeconds(5)));
            // Prefetch fails within BusyTimeoutMs (~100 ms) rather than blocking for 10 minutes.
            await standings.PrefetchTaskForTest.WaitAsync(TimeSpan.FromSeconds(5));
            tx.Rollback();
        }

        // Subsequent detail lookup acquires the released lock and builds cleanly.
        var standing = await standings.GetAsync("manga", 75);
        Assert.NotNull(standing);
        Assert.Equal(3, standing.GroupSize);
    }

    [Fact]
    public async Task Float_storage_preserves_fractional_lower_bound_and_histogram_precision()
    {
        // Popular top 5 of 25 rows have exact fractional scores that test float-to-double promotion pitfalls.
        double[] topScores = [54.99, 70.1, 74.99, 75.0, 82.55];
        for (var i = 0; i < 25; i++)
        {
            var rating = i < topScores.Length ? topScores[i] : 40.0;
            _db.AddSeries(i + 1, $"Manga {i + 1}", type: "manga", rating: rating, popularityType: i + 1);
        }

        var standings = Standings(minGroupSize: 3);

        // Exact equality on 70.1 must count only 54.99 strictly below it (1 of 5 = 20%).
        var at701 = await standings.GetAsync("manga", 70.1);
        Assert.NotNull(at701);
        Assert.Equal(5, at701.GroupSize);
        Assert.Equal(20.0, at701.Percentile, 6);

        // 75.0 must count 54.99, 70.1, 74.99 strictly below it (3 of 5 = 60%).
        var at75 = await standings.GetAsync("manga", 75.0);
        Assert.NotNull(at75);
        Assert.Equal(60.0, at75.Percentile, 6);
        // Histogram bins: [50-55):1 (54.99), [70-75):2 (70.1, 74.99), [75-80):1 (75.0), [80-85):1 (82.55)
        Assert.Equal([1, 0, 0, 0, 2, 1, 1, 0, 0, 0], at75.Histogram);
    }

    [Fact]
    public async Task ReleaseIfIdle_drops_snapshot_when_past_window_and_reloads_on_next_read()
    {
        SeedManga(15);
        var standings = Standings();

        Assert.False(standings.IsLoaded);
        Assert.False(standings.ReleaseIfIdle(TimeSpan.Zero));

        var first = await standings.GetAsync("manga", 75);
        Assert.NotNull(first);
        Assert.True(standings.IsLoaded);

        Assert.False(standings.ReleaseIfIdle(TimeSpan.FromMinutes(15)));
        Assert.True(standings.IsLoaded);

        Assert.True(standings.ReleaseIfIdle(TimeSpan.Zero));
        Assert.False(standings.IsLoaded);

        var reloaded = await standings.GetAsync("manga", 75);
        Assert.NotNull(reloaded);
        Assert.Equal(first.Group, reloaded.Group);
        Assert.Equal(first.GroupSize, reloaded.GroupSize);
        Assert.Equal(first.Percentile, reloaded.Percentile, 6);
        Assert.Equal(first.Histogram, reloaded.Histogram);
        Assert.True(standings.IsLoaded);
    }
}
