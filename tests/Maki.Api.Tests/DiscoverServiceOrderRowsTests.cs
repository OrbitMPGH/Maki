using Maki.Api.Services;
using Maki.Metadata.Embedding;

namespace Maki.Api.Tests;

/// <summary>
/// <see cref="DiscoverService.OrderRows"/>: the newest/oldest release-date orderings and the rating
/// popularity gate. Internal, reachable here through Maki.Metadata's InternalsVisibleTo grant.
/// </summary>
public class DiscoverServiceOrderRowsTests
{
    private const int Dim = 4;

    [Fact]
    public void Newest_sorts_by_start_day_descending()
    {
        var today = new DateOnly(2026, 9, 23).DayNumber;
        var index = Build(
            ids: [100, 101, 102],
            startDays:
            [
                new DateOnly(2010, 1, 1).DayNumber,
                new DateOnly(2020, 6, 15).DayNumber,
                new DateOnly(2015, 3, 1).DayNumber,
            ],
            popularity: [1, 2, 3]);

        var ordered = DiscoverService.OrderRows(index, FilterPlan.None, BrowseSort.Newest, 0, 10, today);

        Assert.Equal([101L, 102L, 100L], ordered);
    }

    [Fact]
    public void Oldest_sorts_by_start_day_ascending()
    {
        var today = new DateOnly(2026, 9, 23).DayNumber;
        var index = Build(
            ids: [100, 101, 102],
            startDays:
            [
                new DateOnly(2010, 1, 1).DayNumber,
                new DateOnly(2020, 6, 15).DayNumber,
                new DateOnly(2015, 3, 1).DayNumber,
            ],
            popularity: [1, 2, 3]);

        var ordered = DiscoverService.OrderRows(index, FilterPlan.None, BrowseSort.Oldest, 0, 10, today);

        Assert.Equal([100L, 102L, 101L], ordered);
    }

    [Fact]
    public void Newest_sorts_an_announced_future_release_after_every_released_title()
    {
        var today = new DateOnly(2026, 9, 23).DayNumber;
        var index = Build(
            ids: [100, 101, 102],
            startDays:
            [
                new DateOnly(2010, 1, 1).DayNumber,
                new DateOnly(2020, 6, 15).DayNumber,
                new DateOnly(2030, 1, 1).DayNumber, // announced, not released yet
            ],
            popularity: [1, 2, 3]);

        var ordered = DiscoverService.OrderRows(index, FilterPlan.None, BrowseSort.Newest, 0, 10, today);

        Assert.Equal(102L, ordered[^1]);
    }

    [Fact]
    public void Newest_sorts_an_undated_row_after_every_released_title_too()
    {
        var today = new DateOnly(2026, 9, 23).DayNumber;
        var index = Build(
            ids: [100, 101],
            startDays: [new DateOnly(2010, 1, 1).DayNumber, VectorIndex.Unknown],
            popularity: [1, 2]);

        var ordered = DiscoverService.OrderRows(index, FilterPlan.None, BrowseSort.Newest, 0, 10, today);

        Assert.Equal([100L, 101L], ordered);
    }

    [Fact]
    public void A_start_day_floor_drops_older_and_undated_rows_and_reads_a_bare_year_as_january_first()
    {
        var index = Build(
            ids: [100, 101, 102, 103, 104],
            startDays:
            [
                new DateOnly(2025, 10, 26).DayNumber,
                new DateOnly(2025, 10, 27).DayNumber,
                new DateOnly(2026, 3, 1).DayNumber,
                VectorIndex.Unknown,
                VectorIndex.Unknown,
            ],
            years: [2025, 2025, 2026, 2026, VectorIndex.Unknown],
            popularity: [1, 2, 3, 4, 5]);

        var plan = FilterPlan.None with { MinStartDay = new DateOnly(2025, 10, 27).DayNumber };
        var ordered = DiscoverService.OrderRows(index, plan, BrowseSort.Newest, 0, 10, new DateOnly(2026, 10, 27).DayNumber);

        Assert.Equal([102L, 103L, 101L], ordered);
    }

    [Fact]
    public void Rating_puts_a_row_below_the_popularity_gate_after_every_gated_row_regardless_of_rating()
    {
        var index = Build(
            ids: [100, 101],
            ratings: [95f, 60f],
            // Row 0's rating is far higher, but it sits below the gate: one enthusiastic vote must
            // not outrank a broadly-rated, popular title.
            popularity: [20000, 500]);

        var ordered = DiscoverService.OrderRows(index, FilterPlan.None, BrowseSort.Rating, 0, 10);

        Assert.Equal([101L, 100L], ordered);
    }

    [Fact]
    public void Rating_orders_gated_rows_by_rating_then_by_popularity_on_a_tie()
    {
        var index = Build(
            ids: [100, 101, 102],
            ratings: [70f, 90f, 90f],
            popularity: [1, 5, 3]);

        var ordered = DiscoverService.OrderRows(index, FilterPlan.None, BrowseSort.Rating, 0, 10);

        // 101 and 102 both rate 90; the more popular (lower rank number) of the two leads.
        Assert.Equal([102L, 101L, 100L], ordered);
    }

    [Fact]
    public void Credit_ids_narrow_the_plan_and_an_empty_set_matches_nothing()
    {
        var index = Build(ids: [100, 101, 102], popularity: [1, 2, 3]);

        var plan = index.Plan(new Maki.Metadata.MangaBaka.RecommendationFilters(CreditIds: [102, 100, 999]));
        Assert.Equal([100L, 102L], DiscoverService.OrderRows(index, plan, BrowseSort.Popular, 0, 10));

        var narrowed = plan.RestrictTo(index.BuildRowMask([100L, 101L]));
        Assert.Equal([100L], DiscoverService.OrderRows(index, narrowed, BrowseSort.Popular, 0, 10));

        var none = index.Plan(new Maki.Metadata.MangaBaka.RecommendationFilters(CreditIds: []));
        Assert.Empty(DiscoverService.OrderRows(index, none, BrowseSort.Popular, 0, 10));
    }

    [Theory]
    [InlineData(BrowseSort.Popular)]
    [InlineData(BrowseSort.Rating)]
    [InlineData(BrowseSort.Newest)]
    [InlineData(BrowseSort.Oldest)]
    public void Bounded_selection_matches_full_ordering_across_offsets(string sort)
    {
        // Exceeds the 4,096 bounded-selection cutoff with heavy key ties to verify both paths
        // produce one consistent total order across page boundaries.
        const int count = 4500;
        var today = new DateOnly(2026, 9, 23).DayNumber;
        var rng = new Random(17);
        var ids = Enumerable.Range(1, count).Select(i => (long)i).ToArray();
        var ratings = Enumerable.Range(0, count).Select(_ => (float)(50 + rng.Next(10))).ToArray();
        var popularity = Enumerable.Range(0, count).Select(i => i % 4 == 0 ? VectorIndex.Unknown : 1 + rng.Next(200)).ToArray();
        var startDays = Enumerable.Range(0, count).Select(i => i % 5 == 0 ? VectorIndex.Unknown : today - rng.Next(-100, 300)).ToArray();
        var index = Build(ids, startDays: startDays, ratings: ratings, popularity: popularity);

        // Full reference crosses the 4,096 cutoff and takes the fallback sort path.
        var full = DiscoverService.OrderRows(index, FilterPlan.None, sort, 0, count, today);
        var page1 = DiscoverService.OrderRows(index, FilterPlan.None, sort, 0, 40, today);
        var pageBeforeCutoff = DiscoverService.OrderRows(index, FilterPlan.None, sort, 4050, 46, today);
        var pageAcrossCutoff = DiscoverService.OrderRows(index, FilterPlan.None, sort, 4080, 40, today);
        var pagePastCutoff = DiscoverService.OrderRows(index, FilterPlan.None, sort, 4120, 40, today);
        var pastEnd = DiscoverService.OrderRows(index, FilterPlan.None, sort, count + 10, 40, today);

        Assert.Equal(full.Take(40), page1);
        Assert.Equal(full.Skip(4050).Take(46), pageBeforeCutoff);
        Assert.Equal(full.Skip(4080).Take(40), pageAcrossCutoff);
        Assert.Equal(full.Skip(4120).Take(40), pagePastCutoff);
        Assert.Empty(pastEnd);
    }

    /// <summary>Builds a minimal index over unit vectors, ids by position.</summary>
    private static VectorIndex Build(
        long[] ids, int[]? startDays = null, int[]? years = null, float[]? ratings = null, int[]? popularity = null)
    {
        var count = ids.Length;
        var data = new sbyte[count * Dim];
        var scales = new float[count];
        for (var i = 0; i < count; i++)
        {
            var vector = new float[Dim];
            vector[i % Dim] = 1f;
            scales[i] = EmbeddingMath.Quantize(vector, data.AsSpan(i * Dim, Dim));
        }

        return VectorIndex.FromQuantized(
            ids,
            data,
            scales,
            Dim,
            new VectorIndexColumns(
                Years: years ?? Enumerable.Repeat(VectorIndex.Unknown, count).ToArray(),
                Ratings: ratings ?? Enumerable.Repeat(75f, count).ToArray(),
                Chapters: Enumerable.Repeat(100, count).ToArray(),
                Types: new byte[count],
                Statuses: new byte[count],
                Genres: JaggedInts.From(new int[count][]),
                Authors: JaggedInts.From(new int[count][]),
                Artists: JaggedInts.From(new int[count][]),
                Popularity: popularity ?? Enumerable.Repeat(VectorIndex.Unknown, count).ToArray(),
                Tags: PackedTags.From(new byte[]?[count]),
                ContentRatings: new byte[count],
                Franchise: Enumerable.Repeat(VectorIndex.Unknown, count).ToArray(),
                StartDays: startDays),
            new VectorIndexVocabularies(
                new Dictionary<string, byte>(), new Dictionary<string, byte>(),
                new Dictionary<string, int>(), new Dictionary<string, int>(),
                new Dictionary<string, int[]>(), new Dictionary<string, byte>()));
    }
}
