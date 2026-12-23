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

        File.Delete(onDemand.SnapshotPath);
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
    public async Task A_restart_reads_the_saved_standings_without_scanning_the_dump()
    {
        SeedManga(15);
        _db.AddSeries(100, "Lone OEL", type: "oel", rating: 90, popularityType: 1);
        var built = Standings();
        var before = await built.GetAsync("manga", 75);
        var beforeAll = await built.GetAsync("oel", 90);
        var sharesBefore = await built.GetSharesAsync();

        var restarted = new ScoreStandings(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), 3)
        {
            OnBuildLockAcquiredForTest = () => throw new InvalidOperationException("scanned the dump"),
        };
        var after = await restarted.GetAsync("manga", 75);
        var afterAll = await restarted.GetAsync("oel", 90);
        var sharesAfter = await restarted.GetSharesAsync();

        Assert.Equivalent(before, after, strict: true);
        Assert.Equivalent(beforeAll, afterAll, strict: true);
        Assert.Equivalent(sharesBefore, sharesAfter, strict: true);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(40)]
    [InlineData(-9)]
    public async Task A_damaged_saved_file_is_rebuilt(int keep)
    {
        SeedManga(15);
        var built = Standings();
        var before = await built.GetAsync("manga", 75);
        var bytes = File.ReadAllBytes(built.SnapshotPath);
        File.WriteAllBytes(built.SnapshotPath, bytes[..(keep < 0 ? bytes.Length + keep : keep)]);

        Assert.Equivalent(before, await Standings().GetAsync("manga", 75), strict: true);
        Assert.Equal(bytes, File.ReadAllBytes(built.SnapshotPath));
    }

    /// <summary>A string whose length cannot be read fails with another exception than a file cut short.</summary>
    [Fact]
    public async Task A_saved_file_with_an_unreadable_name_is_rebuilt()
    {
        SeedManga(15);
        var built = Standings();
        var before = await built.GetAsync("manga", 75);
        var bytes = File.ReadAllBytes(built.SnapshotPath);
        var damaged = bytes.ToArray();
        var name = bytes.AsSpan().IndexOf("\u0005manga"u8);
        Assert.True(name > 0);
        damaged.AsSpan(name, 6).Fill(0xFF);
        File.WriteAllBytes(built.SnapshotPath, damaged);

        Assert.Equivalent(before, await Standings().GetAsync("manga", 75), strict: true);
        Assert.Equal(bytes, File.ReadAllBytes(built.SnapshotPath));
    }

    [Fact]
    public async Task A_saved_file_of_another_dump_is_not_used()
    {
        SeedManga(15);
        Assert.Equal(3, (await Standings().GetAsync("manga", 75))!.GroupSize);
        for (var i = 16; i <= 30; i++)
        {
            _db.AddSeries(i, $"Manga {i}", type: "manga", rating: 50, popularityType: i);
        }

        File.SetLastWriteTimeUtc(_db.Path, DateTime.UtcNow.AddMinutes(1));

        Assert.Equal(6, (await Standings().GetAsync("manga", 75))!.GroupSize);
    }

    [Fact]
    public async Task Ties_keep_the_first_inserted_row_and_custom_types_get_a_standing()
    {
        // Five rows with identical rank 1 so keep = ceil(5 * 0.2) = 1 must stably pick the first inserted row (rating 95).
        _db.AddSeries(1, "Tie 1", type: "custom-web", rating: 95, popularityType: 1);
        _db.AddSeries(2, "Tie 2", type: "custom-web", rating: 55, popularityType: 1);
        _db.AddSeries(3, "Tie 3", type: "custom-web", rating: 55, popularityType: 1);
        _db.AddSeries(4, "Tie 4", type: "custom-web", rating: 55, popularityType: 1);
        _db.AddSeries(5, "Tie 5", type: "custom-web", rating: 55, popularityType: 1);
        var standings = new ScoreStandings(new MangaBakaDumpOptions(_db.Path, Path.GetTempPath()), minGroupSize: 1);

        var standing = await standings.GetAsync("custom-web", 95);

        Assert.NotNull(standing);
        Assert.Equal("custom-web", standing.Group);
        Assert.Equal(1, standing.GroupSize);
        Assert.Equal(0, standing.Percentile, 6);
        Assert.Equal([0, 0, 0, 0, 0, 0, 0, 0, 0, 1], standing.Histogram);
    }

    [Fact]
    public async Task A_build_under_a_sqlite_lock_gives_up_at_the_busy_timeout_and_releases_the_build_lock()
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

            var warm = standings.WarmAsync();
            Assert.True(lockEntered.Wait(TimeSpan.FromSeconds(5)));
            // The build ends within BusyTimeoutMs (~100 ms) rather than blocking for 10 minutes.
            try
            {
                await warm.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is not TimeoutException)
            {
            }

            tx.Rollback();
        }

        // Subsequent detail lookup acquires the released lock and builds cleanly.
        var standing = await standings.GetAsync("manga", 75);
        Assert.NotNull(standing);
        Assert.Equal(3, standing.GroupSize);
    }
}
