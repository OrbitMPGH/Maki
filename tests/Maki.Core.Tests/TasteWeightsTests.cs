using Maki.Core.Recommendations;

namespace Maki.Core.Tests;

/// <summary>
/// The behavioural seed weight. Most of these pin properties that are easy to lose while tuning the
/// curves: the scale has to stay commensurable with <c>rating / 5.0</c>, the output has to stay
/// coarse enough not to churn the recommendation pool cache, and missing time data must never read
/// as an absence of engagement.
/// </summary>
public class TasteWeightsTests
{
    private static readonly DateOnly Today = new(2026, 8, 24);
    private static readonly DateTime Now = new(2026, 8, 24, 12, 0, 0, DateTimeKind.Utc);
    private static readonly TasteTuning Tuning = TasteTuning.Default;

    private static double Weight(
        int completed, int downloaded, long seconds, DateTime? lastReadAt, TasteTuning? tuning = null) =>
        TasteWeights.Weight(
            new SeriesReadSignal(completed, downloaded, seconds, lastReadAt), Today, tuning ?? Tuning);

    [Fact]
    public void Unread_series_is_neutral()
    {
        Assert.Equal(TasteWeights.Neutral, Weight(0, 40, 0, null));
    }

    [Fact]
    public void Uniform_tuning_weights_everything_neutrally()
    {
        Assert.Equal(TasteWeights.Neutral, Weight(200, 200, 100_000, Now, TasteTuning.Uniform));
    }

    [Fact]
    public void Finished_series_read_today_hits_the_ceiling()
    {
        Assert.Equal(Tuning.MaxWeight, Weight(80, 80, 20_000, Now), 3);
    }

    [Fact]
    public void Weight_stays_inside_the_configured_band()
    {
        int[] chapters = [1, 2, 5, 30, 400];
        int[] libraries = [1, 5, 50, 400];
        long[] times = [0, 30, 600, 500_000];
        DateTime?[] dates = [null, Now, Now.AddDays(-30), Now.AddYears(-8)];

        foreach (var completed in chapters)
        foreach (var downloaded in libraries)
        foreach (var seconds in times)
        foreach (var date in dates)
        {
            var weight = Weight(completed, downloaded, seconds, date);
            Assert.InRange(weight, Tuning.MinWeight, Tuning.MaxWeight);
        }
    }

    [Fact]
    public void Weight_is_a_multiple_of_the_quantum()
    {
        // Load-bearing: these values are rendered into RecommendationService's pool cache key, so a
        // weight that drifts below the quantum would invalidate a 12-hour pool on every chapter read.
        foreach (var completed in Enumerable.Range(1, 60))
        {
            var steps = Weight(completed, 60, completed * 137L, Now.AddDays(-completed)) / Tuning.WeightQuantum;
            Assert.Equal(Math.Round(steps), steps, 6);
        }
    }

    [Fact]
    public void Materially_different_histories_do_not_collapse_to_the_same_weight()
    {
        // The quantum is not free. SemanticRecommender.PickRepresentativeSeeds orders seeds by weight
        // and breaks ties with ThenBy(id), and the top seed starts the farthest-point walk that decides
        // the whole pool — so a quantum coarse enough to tie two genuinely different histories hands
        // that decision to an arbitrary catalogue id. These two are the real pair that exposed it
        // (62/74 chapters versus 41/43, both read a month ago), which tied at the original 0.1.
        var thorough = Weight(41, 43, 0, Now.AddDays(-30));
        var broader = Weight(62, 74, 0, Now.AddDays(-30));

        Assert.True(
            thorough > broader,
            $"41/43 ({thorough}) must outrank 62/74 ({broader}) rather than tie and lose on id");
    }

    [Fact]
    public void The_quantum_stays_finer_than_the_cache_key_it_serves()
    {
        // RecommendationService renders weights into the pool cache key at one decimal. The quantum
        // exists to snap float noise, not to do that coarsening, and a quantum at or above the key's
        // resolution starts deciding seed order instead.
        Assert.True(Tuning.WeightQuantum <= 0.05);
    }

    [Fact]
    public void More_chapters_finished_never_lowers_the_weight()
    {
        var previous = 0.0;
        foreach (var completed in Enumerable.Range(1, 120))
        {
            var weight = Weight(completed, 120, 0, Now);
            Assert.True(weight >= previous, $"{completed} chapters dropped below {completed - 1}");
            previous = weight;
        }

        Assert.True(Weight(120, 120, 0, Now) > Weight(1, 120, 0, Now));
    }

    [Fact]
    public void More_time_never_lowers_the_weight()
    {
        var previous = 0.0;
        foreach (var minutes in new[] { 1, 5, 20, 60, 240, 1200 })
        {
            var weight = Weight(20, 40, minutes * 60L, Now);
            Assert.True(weight >= previous, $"{minutes} minutes dropped below the previous step");
            previous = weight;
        }
    }

    [Fact]
    public void Older_reading_never_raises_the_weight()
    {
        var previous = double.MaxValue;
        foreach (var days in new[] { 0, 30, 120, 365, 1500, 5000 })
        {
            var weight = Weight(40, 40, 6000, Now.AddDays(-days));
            Assert.True(weight <= previous, $"{days} days ago outranked something more recent");
            previous = weight;
        }
    }

    [Fact]
    public void Recency_decays_to_the_floor_and_no_further()
    {
        var decade = Weight(40, 40, 6000, Now.AddYears(-10));
        var century = Weight(40, 40, 6000, Now.AddYears(-100));
        Assert.Equal(decade, century, 3);

        // The floor sits above NeutralSignal on purpose: an old favourite is still evidence, and must
        // not decay into the same weight as a series that was never opened.
        Assert.True(decade > TasteWeights.Neutral);
    }

    [Fact]
    public void Missing_time_is_unknown_rather_than_zero_engagement()
    {
        // The Kavita import case. Those rows carry no ReadSeconds at all, so scoring them as no
        // engagement would rank a whole imported back catalogue below a series somebody opened twice.
        var imported = Weight(50, 50, 0, Now);
        var dipped = Weight(2, 50, 300, Now);

        Assert.True(imported > dipped, $"imported finish {imported} did not outrank a two-chapter dip {dipped}");
        Assert.Equal(Tuning.MaxWeight, imported, 3);
    }

    [Fact]
    public void Missing_time_scores_the_same_as_time_that_matches_the_other_channels()
    {
        // Renormalizing (rather than substituting a value) means dropping the channel cannot move the
        // weight on its own — a series with no time data scores exactly what the remaining evidence says.
        var noTime = Weight(12, 40, 0, Now);
        var withAverageTime = TasteWeights.Weight(
            new SeriesReadSignal(12, 40, 0, Now), Today, Tuning with { EngageWeight = 0 });

        Assert.Equal(withAverageTime, noTime, 6);
    }

    [Fact]
    public void Deep_reading_of_a_long_series_outranks_a_finished_one_shot()
    {
        var epic = Weight(180, 400, 90_000, Now);
        var oneShot = Weight(1, 1, 400, Now);

        Assert.True(epic > oneShot, $"180 chapters in ({epic}) lost to a finished one-shot ({oneShot})");
    }

    [Fact]
    public void Blend_returns_the_rating_untouched_at_alpha_one()
    {
        foreach (var rating in Enumerable.Range(1, 10).Select(r => r / 5.0))
        {
            Assert.Equal(rating, TasteWeights.Blend(rating, 0.4, Tuning));
        }
    }

    [Fact]
    public void Blend_moves_toward_behaviour_as_alpha_falls()
    {
        var half = TasteWeights.Blend(2.0, 0.4, Tuning with { RatingBlendAlpha = 0.5 });
        Assert.Equal(1.2, half, 6);

        Assert.Equal(0.4, TasteWeights.Blend(2.0, 0.4, Tuning with { RatingBlendAlpha = 0 }), 6);
    }

    [Fact]
    public void Derived_weight_never_outranks_a_top_rating()
    {
        // The blend rule already gives an explicit rating the last word; keeping the ceiling below
        // 10/10's 2.0 means it wins on the scale too, so a partial blend can never invert them.
        Assert.True(Tuning.MaxWeight < 10 / 5.0);
        Assert.True(Tuning.MinWeight > 1 / 5.0);
    }

    private static Dictionary<long, double> Shelf(
        Dictionary<long, double> weights, params (long Id, DateTime? LastReadAt)[] read) =>
        TasteWeights.ForShelf(
            weights, read.ToDictionary(r => r.Id, r => new SeriesReadSignal(40, 40, 0, r.LastReadAt)), Today, Tuning with { ShelfHalfLifeDays = 180 });

    private static Dictionary<long, double> AppWeights(params (long Id, DateTime? LastReadAt)[] read) =>
        read.ToDictionary(r => r.Id, r => Weight(40, 40, 0, r.LastReadAt));

    [Fact]
    public void Shelf_weights_halve_every_half_life_and_keep_the_read_total()
    {
        (long, DateTime?)[] read = [(1, Now), (2, Now.AddDays(-180)), (3, Now.AddDays(-360))];
        var app = AppWeights(read);
        var shelf = Shelf(app, read);

        Assert.Equal(2, shelf[1] / shelf[2], 1);
        Assert.Equal(4, shelf[1] / shelf[3], 1);
        Assert.Equal(app.Values.Sum(), shelf.Values.Sum(), 1);
    }

    [Fact]
    public void Shelf_weights_age_a_rating_and_leave_unread_series_alone()
    {
        // 1 and 2 are both rated 10, 3 is an unread recent add.
        var shelf = Shelf(new() { [1] = 2.0, [2] = 2.0, [3] = 1.5 }, (1, Now), (2, Now.AddDays(-360)));

        Assert.Equal(4, shelf[1] / shelf[2], 1);
        Assert.Equal(1.5, shelf[3]);
    }

    [Fact]
    public void Shelf_weights_do_not_mistake_a_rating_for_the_reading_weight_it_equals()
    {
        var read = Now.AddDays(-360);
        var signals = new Dictionary<long, SeriesReadSignal> { [1] = new(40, 40, 0, Now), [2] = new(40, 40, 0, read) };
        var plain = TasteWeights.Weight(signals[2], Today, Tuning);
        var weights = new Dictionary<long, double> { [1] = plain, [2] = plain };

        var rated = TasteWeights.ForShelf(weights, signals, Today, Tuning, new HashSet<long> { 1, 2 });
        var unrated = TasteWeights.ForShelf(weights, signals, Today, Tuning, new HashSet<long> { 1 });

        Assert.Equal(4, rated[1] / rated[2], 1);
        Assert.True(unrated[1] / unrated[2] < 3.5);
    }

    [Fact]
    public void Shelf_weights_give_an_undated_read_a_tenth()
    {
        (long, DateTime?)[] read = [(1, Now), (2, null)];
        var shelf = Shelf(AppWeights(read), read);

        Assert.Equal(10, shelf[1] / shelf[2], 0);
    }

    [Fact]
    public void Shelf_weights_keep_their_proportions_while_nothing_is_read()
    {
        (long, DateTime?)[] read = [(1, Now), (2, Now.AddDays(-180))];
        (long, DateTime?)[] yearOn = [(1, Now.AddYears(-1)), (2, Now.AddYears(-1).AddDays(-180))];
        var before = Shelf(AppWeights(read), read);
        var after = Shelf(AppWeights(yearOn), yearOn);

        Assert.Equal(2, before[1] / before[2], 1);
        Assert.Equal(2, after[1] / after[2], 1);
    }

    [Fact]
    public void Shelf_weights_are_the_plain_weights_when_switched_off_unread_or_undated()
    {
        var weights = new Dictionary<long, double> { [1] = 1.4, [2] = 0.7 };
        var signals = new Dictionary<long, SeriesReadSignal> { [1] = new(40, 40, 0, Now), [2] = new(40, 40, 0, null) };

        Assert.Equal(weights, TasteWeights.ForShelf(weights, signals, Today, Tuning with { ShelfHalfLifeDays = 0 }));
        var undated = signals.ToDictionary(s => s.Key, s => s.Value with { LastReadAt = null });
        Assert.Equal(weights, TasteWeights.ForShelf(weights, undated, Today, Tuning with { ShelfHalfLifeDays = 180 }));
        Assert.Equal(weights, TasteWeights.ForShelf(weights, new Dictionary<long, SeriesReadSignal>(), Today, Tuning with { ShelfHalfLifeDays = 180 }));
    }

    private static double ByRelease(int years) => Math.Pow(2 + years, -0.4);

    [Fact]
    public void Undated_reads_share_their_weight_by_release_year()
    {
        (long Id, DateTime? At)[] read = [(1, Now), (2, Now.AddDays(-90)), (3, null), (4, null), (5, null)];
        var weights = AppWeights(read);
        var signals = read.ToDictionary(r => r.Id, r => new SeriesReadSignal(40, 40, 0, r.At));
        // Series 5 has no year and counts as 15 years old. 1 is dated, so its year does not matter.
        var released = new Dictionary<long, int> { [1] = 1990, [3] = Today.Year, [4] = Today.Year - 6 };
        var finer = Tuning with { WeightQuantum = 0.0001 };

        var plain = TasteWeights.ForShelf(weights, signals, Today, finer);
        var shelf = TasteWeights.ForShelf(weights, signals, Today, finer, released: released);

        Assert.Equal(plain[1], shelf[1]);
        Assert.Equal(plain[2], shelf[2]);
        Assert.Equal(plain[3] + plain[4] + plain[5], shelf[3] + shelf[4] + shelf[5], 3);
        Assert.Equal(ByRelease(0) / ByRelease(6), shelf[3] / shelf[4], 1);
        Assert.Equal(ByRelease(0) / ByRelease(15), shelf[3] / shelf[5], 1);
    }

    [Fact]
    public void A_library_without_any_read_date_goes_by_release_year()
    {
        (long Id, DateTime? At)[] read = [(1, null), (2, null)];
        var weights = new Dictionary<long, double> { [1] = 1.2, [2] = 1.2, [3] = 1.5 };
        var signals = read.ToDictionary(r => r.Id, r => new SeriesReadSignal(40, 40, 0, r.At));

        var shelf = TasteWeights.ForShelf(weights, signals, Today, Tuning,
            released: new Dictionary<long, int> { [1] = Today.Year - 1, [2] = Today.Year - 10, [3] = 1980 });

        Assert.Equal(ByRelease(1) / ByRelease(10), shelf[1] / shelf[2], 1);
        Assert.Equal(2.4, shelf[1] + shelf[2], 2);
        Assert.Equal(1.5, shelf[3]); // unread
    }

    [Fact]
    public void Unread_series_of_an_import_share_their_weight_by_release_year()
    {
        var day = Now.AddYears(-1);
        var added = Enumerable.Range(1, 20).ToDictionary(i => (long)i, _ => day);
        added[100] = added[101] = Now;
        var released = added.Keys.ToDictionary(id => id, id => Today.Year - (int)id % 10);

        var shelf = TasteWeights.FadeUnread(new Dictionary<long, double>(), added, Now, Today, Tuning, released);
        var alike = TasteWeights.FadeUnread(new Dictionary<long, double>(), added, Now, Today, Tuning);

        Assert.Equal(ByRelease(0) / ByRelease(9), shelf[10] / shelf[9], 1);
        Assert.Equal(Enumerable.Range(1, 20).Sum(i => alike[i]), Enumerable.Range(1, 20).Sum(i => shelf[i]), 1);
        Assert.DoesNotContain(100L, shelf.Keys); // two adds are not an import

        added.Remove(1);
        Assert.Equal(alike[2], TasteWeights.FadeUnread(new Dictionary<long, double>(), added, Now, Today, Tuning, released)[2]);
    }

    private static Dictionary<long, double> Waiting(
        Dictionary<long, double> weights, DateTime? newestRead, params (long Id, DateTime At)[] added) =>
        TasteWeights.FadeUnread(weights, added.ToDictionary(a => a.Id, a => a.At), newestRead, Today,
            Tuning with { ShelfUnreadHalfLifeDays = 180, ShelfUnreadFloor = 0.1 });

    [Fact]
    public void Unread_series_fade_from_the_newest_read_or_add_down_to_the_floor()
    {
        var shelf = Waiting(new() { [1] = 1.8, [2] = 1.5 }, Now,
            (2, Now), (3, Now.AddDays(-180)), (4, Now.AddYears(-20)));

        Assert.Equal(1.8, shelf[1]); // read, so not in the list of adds
        Assert.Equal(1.5, shelf[2]);
        Assert.Equal(0.55, shelf[3], 2); // half way from 1 to 0.1
        Assert.Equal(0.1, shelf[4], 2);
    }

    [Fact]
    public void Unread_series_added_in_one_import_stay_as_they_are_until_something_newer_happens()
    {
        var import = Now.AddYears(-2);
        (long, DateTime)[] added = [(2, import), (3, import), (4, import)];

        Assert.Empty(Waiting([], null, added));
        Assert.Empty(Waiting([], import.AddDays(-30), added));
        // Reading later says more than the import, for all of it alike.
        var shelf = Waiting([], Now, added);
        Assert.InRange(shelf[2], 0.1, 0.2);
        Assert.Equal(shelf[2], shelf[3]);
        Assert.Equal(shelf[2], shelf[4]);
    }

    [Fact]
    public void A_date_in_the_future_does_not_age_unread_series()
    {
        (long, DateTime)[] added = [(2, Now), (3, Now.AddDays(-180))];
        var expected = Waiting([], Now, added);

        Assert.Equal(expected, Waiting([], Now.AddYears(5), added));
        Assert.Equal(expected, Waiting([], Now, [.. added, (4, Now.AddYears(5))]));
    }

    [Fact]
    public void Unread_series_keep_their_weight_when_the_fade_or_the_weighting_is_off()
    {
        var weights = new Dictionary<long, double> { [1] = 1.2 };
        var added = new Dictionary<long, DateTime> { [1] = Now.AddYears(-1), [2] = Now };

        Assert.Equal(weights, TasteWeights.FadeUnread(weights, added, Now, Today, Tuning with { ShelfUnreadHalfLifeDays = 0 }));
        Assert.Equal(weights, TasteWeights.FadeUnread(weights, added, Now, Today, TasteTuning.Uniform));
    }

    [Theory]
    // library, elsewhere, rest, expected
    [InlineData(30, 10, 200, 40)] // room left: the list counts in full
    [InlineData(30, 1000, 60, 60)] // up to what everything unread weighs
    [InlineData(80, 1000, 60, 80)] // never below what the library's own reading weighed
    [InlineData(0, 1000, 0, 20)]
    [InlineData(5, 0, 90, 5)] // nothing on a list: unchanged
    public void A_tracker_list_adds_weight_only_until_reading_matches_the_rest(
        double library, double elsewhere, double rest, double expected) =>
        Assert.Equal(expected, TasteWeights.ReadTotal(library, elsewhere, rest, Tuning));

    [Fact]
    public void Shelf_weights_hold_one_fresh_read_to_its_share_and_keep_the_total()
    {
        // A library last read four years ago, and one title read yesterday.
        (long Id, DateTime? At)[] read =
            [(1, Now), .. Enumerable.Range(2, 40).Select(i => ((long)i, (DateTime?)Now.AddYears(-4).AddDays(-i)))];
        var weights = read.ToDictionary(r => r.Id, _ => 1.0);
        var signals = read.ToDictionary(r => r.Id, r => new SeriesReadSignal(40, 40, 0, r.At));
        var rated = weights.Keys.ToHashSet();

        var free = TasteWeights.ForShelf(weights, signals, Today, Tuning, rated);
        var held = TasteWeights.ForShelf(weights, signals, Today, Tuning, rated, readTotal: 100, maxShare: 0.25);

        Assert.True(free[1] / free.Values.Sum() > 0.85);
        Assert.Equal(25, held[1], 1);
        Assert.InRange(held.Values.Sum(), 99, 101);
        Assert.True(held[2] > held[41]);
    }

    [Fact]
    public void An_undated_shelf_still_keeps_to_the_total_a_tracker_list_was_given()
    {
        var weights = Enumerable.Range(1, 40).ToDictionary(i => (long)i, i => i <= 20 ? 2.0 : 1.0);
        var signals = weights.Keys.ToDictionary(id => id, _ => new SeriesReadSignal(40, 40, 0, null));

        var shelf = TasteWeights.ForShelf(weights, signals, Today, Tuning, readTotal: 30, maxShare: 0.25);

        Assert.InRange(shelf.Values.Sum(), 29, 31);
        Assert.Equal(2, shelf[1] / shelf[40], 1);
    }

    [Fact]
    public void The_share_limit_leaves_an_even_or_a_small_shelf_alone()
    {
        (long, DateTime?)[] even = [.. Enumerable.Range(1, 20).Select(i => ((long)i, (DateTime?)Now.AddDays(-i)))];
        (long, DateTime?)[] small = [(1, Now), (2, Now.AddDays(-720))];
        foreach (var read in new[] { even, small })
        {
            var weights = AppWeights(read);
            var signals = read.ToDictionary(r => r.Item1, r => new SeriesReadSignal(40, 40, 0, r.Item2));

            Assert.Equal(TasteWeights.ForShelf(weights, signals, Today, Tuning),
                TasteWeights.ForShelf(weights, signals, Today, Tuning, maxShare: 0.25));
        }
    }
}
