using System.Buffers.Binary;
using System.Globalization;
using Maki.Metadata.Ease;
using Maki.Metadata.Embedding;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>The factor model beside the EASE weights: the fold-in, the mix, and every way the rows travel.</summary>
public sealed class EaseFactorTests : IDisposable
{
    private const int Dims = 6;
    private static readonly EaseFactorSettings Settings = new(Dims, Unobserved: 0.1, Ridge: 0.003, TrainItems: 40, SeedScale: 1);

    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-easef-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed record Row(long Id, double Gain, Half[] Vector);

    /// <summary>Titles 101 to 140, with vectors that do not line up with anything.</summary>
    private static List<Row> Model(int count = 40, int dims = Dims)
    {
        var rng = new Random(20261223);
        return [.. Enumerable.Range(0, count).Select(i => new Row(
            101 + i,
            0.5 + rng.NextDouble(),
            [.. Enumerable.Range(0, dims).Select(_ => (Half)((rng.NextDouble() * 2) - 0.8))]))];
    }

    /// <summary>Weights from titles 101 to 105 to some of the others.</summary>
    private static (long Seed, long Target, float Weight)[] Weights() =>
    [
        (101, 110, 0.4f), (101, 111, -0.1f), (101, 112, 0.2f),
        (102, 110, 0.1f), (102, 113, 0.3f),
        (103, 102, 0.5f), (103, 114, 0.25f),
    ];

    private static EaseFactorRows Rows(IEnumerable<Row> model, EaseFactorSettings? settings = null)
    {
        var rows = new EaseFactorRows(settings ?? Settings);
        foreach (var row in model)
        {
            rows.Add(row.Id, row.Gain, row.Vector);
        }

        return rows;
    }

    private static EaseTable Table(IEnumerable<Row> model)
    {
        using var rows = Rows(model);
        return EaseTable.Build(Weights(), null, 0, true, rows);
    }

    /// <summary>The vector the table keeps: int8 values with a scale.</summary>
    private static double[] Kept(Half[] vector)
    {
        var values = new sbyte[vector.Length];
        var scale = EmbeddingMath.Quantize([.. vector.Select(v => (float)v)], values);
        return [.. values.Select(v => v * (double)scale)];
    }

    /// <summary>The factor score of every title straight from the formula, solved by Gauss-Jordan elimination.</summary>
    private static Dictionary<long, double> Reference(List<Row> model, Dictionary<long, double> seeds, EaseFactorSettings s)
    {
        var d = s.Dimensions;
        var a = new double[d, d + 1];
        foreach (var row in model)
        {
            var weight = seeds.GetValueOrDefault(row.Id) * s.SeedScale;
            var v = Kept(row.Vector);
            for (var i = 0; i < d; i++)
            {
                for (var j = 0; j < d; j++)
                {
                    a[i, j] += (s.Unobserved + weight) * v[i] * v[j];
                }

                a[i, d] += weight * v[i];
            }
        }

        for (var i = 0; i < d; i++)
        {
            a[i, i] += s.Ridge * ((seeds.Values.Sum() * s.SeedScale) + (s.Unobserved * s.TrainItems));
        }

        for (var p = 0; p < d; p++)
        {
            for (var i = 0; i < d; i++)
            {
                if (i == p)
                {
                    continue;
                }

                var f = a[i, p] / a[p, p];
                for (var j = p; j <= d; j++)
                {
                    a[i, j] -= f * a[p, j];
                }
            }
        }

        return model.ToDictionary(
            r => r.Id, r => r.Gain * Kept(r.Vector).Select((v, i) => a[i, d] / a[i, i] * v).Sum());
    }

    /// <summary>Seeds are folded in four at a time, and a matrix row is summed a machine vector at a time.</summary>
    [Theory]
    [InlineData(3, Dims)]
    [InlineData(4, Dims)]
    [InlineData(5, 19)]
    [InlineData(9, 19)]
    public void The_fold_in_solves_the_same_system_as_a_plain_reference(int seedCount, int dims)
    {
        var model = Model(dims: dims);
        var settings = Settings with { SeedScale = 1.7, Dimensions = dims };
        using var rows = Rows(model, settings);
        var factors = rows.ToFactors(rows.Ids);
        double[] weights = [1.8, 0.4, 0.05];
        var seeds = Enumerable.Range(0, seedCount).ToDictionary(i => 101L + (i * 4), i => weights[i % 3] + (0.1 * (i / 3)));

        var shelf = new float[dims];
        Assert.True(factors.TryFold(seeds.Select(s => ((int)(s.Key - 101), s.Value)), shelf));
        var scores = new float[model.Count];
        factors.Score(shelf, 0, scores.AsSpan(0, 17));
        factors.Score(shelf, 17, scores.AsSpan(17));

        var expected = Reference(model, seeds, settings);
        for (var i = 0; i < scores.Length; i++)
        {
            Assert.Equal(expected[101 + i], scores[i], 1e-4);
        }
    }

    [Fact]
    public void Rounding_the_vectors_moves_a_score_by_less_than_a_hundredth_of_the_best_one()
    {
        const int dims = 128;
        var model = Model(count: 400, dims: dims);
        using var rows = Rows(model, Settings with { Dimensions = dims });
        var shelf = model[3].Vector.Select((v, i) => (float)v + (0.1f * (i % 5))).ToArray();
        var scores = new float[model.Count];

        rows.ToFactors(rows.Ids).Score(shelf, 0, scores);

        var exact = model.Select(r => r.Gain * r.Vector.Select((v, i) => (double)v * shelf[i]).Sum()).ToArray();
        Assert.All(scores.Zip(exact), pair => Assert.Equal(pair.Second, pair.First, exact.Max() / 100));
    }

    [Fact]
    public void The_whole_number_sum_holds_the_largest_vectors_a_file_may_have()
    {
        const int dims = EaseFactorSettings.MaxDimensions;
        Half[] ones = [.. Enumerable.Repeat(Half.One, dims)];
        using var rows = Rows([new(101, 1, ones), new(102, 1, [.. ones.Select(v => -v)])], Settings with { Dimensions = dims, TrainItems = 2 });
        var factors = rows.ToFactors(rows.Ids);
        var shelf = Enumerable.Repeat(3f, dims).ToArray();
        var scores = new float[2];

        factors.Score(shelf, 0, scores);
        Assert.Equal(3f * dims, scores[0], 0.5f);
        Assert.Equal(-3f * dims, scores[1], 0.5f);

        // Too small to round: without the check, the values wrap around and the signs swap.
        scores.AsSpan().Fill(1);
        factors.Score(Enumerable.Repeat(5e-41f, dims).ToArray(), 0, scores);
        Assert.Equal([0f, 0f], scores);
    }

    [Theory]
    [InlineData(0.5, false)]
    [InlineData(0.7, false)]
    [InlineData(1.0, false)]
    [InlineData(0.5, true)]
    public void The_mix_measures_each_half_in_its_best_shown_titles_and_puts_the_best_at_one(double share, bool filtered)
    {
        const int titles = 3;
        var model = Model();
        var table = Table(model);
        var seeds = new Dictionary<long, double> { [101] = 1.5, [102] = 0.5 };
        Func<long, bool>? eligible = filtered ? id => id % 2 == 0 : null;
        var tuning = EaseTuning.Default with { FactorShare = share, FactorNormTitles = titles, FactorFit = false };

        var factor = Reference(model, seeds, Settings);
        var weight = model.ToDictionary(r => r.Id, r => Weights().Where(w => w.Target == r.Id).Sum(w => seeds.GetValueOrDefault(w.Seed) * w.Weight));
        var shown = model.Select(r => r.Id).Where(id => !seeds.ContainsKey(id) && (eligible is null || eligible(id))).ToList();
        double Unit(Dictionary<long, double> s) => shown.Select(id => Math.Max(0, s[id])).OrderDescending().Take(titles).Sum() / titles;
        bool InTable(long id) => Weights().Any(w => w.Seed == id || w.Target == id);
        var mixed = model.Where(r => !seeds.ContainsKey(r.Id)).ToDictionary(
            r => r.Id,
            r => ((1 - share) * (InTable(r.Id) ? weight[r.Id] / Unit(weight) : 0.75 * factor[r.Id] / Unit(factor)))
                + (share * factor[r.Id] / Unit(factor)));
        var best = shown.Max(id => mixed[id]);

        using var scores = EaseScorer.ScorePaged(table, [101, 102], seeds, tuning, eligible);

        Assert.Equal(mixed.Count, scores.TouchedCount);
        foreach (var (id, value) in mixed)
        {
            Assert.True(table.TryGetItem(id, out var item));
            Assert.Equal(Math.Clamp(value / best, -1, filtered ? 1 : double.MaxValue), scores.Get(item), 1e-4);
        }

        Assert.Equal(1, shown.Max(id => table.TryGetItem(id, out var item) ? scores.Get(item) : 0), 1e-9);
    }

    [Fact]
    public void Without_factors_or_at_share_zero_the_scores_are_the_weights_alone()
    {
        var plain = EaseTable.Build(Weights());
        var with = Table(Model());
        long[] seeds = [101, 102, 103];

        var expected = EaseScorer.Score(plain, seeds, null, EaseTuning.Default with { FactorShare = 0 });

        Assert.NotEmpty(expected);
        Assert.Equal(expected, EaseScorer.Score(plain, seeds, null, EaseTuning.Default with { FactorShare = 0.7 }));
        Assert.Equal(expected, EaseScorer.Score(with, seeds, null, EaseTuning.Default with { FactorShare = 0 }));
        Assert.NotEqual(expected.Count, EaseScorer.Score(with, seeds, null, EaseTuning.Default with { FactorShare = 0.7 }).Count);
    }

    [Fact]
    public void Seeds_the_factors_do_not_know_and_seeds_that_count_nothing()
    {
        // The model starts at title 103, so 101 has weights and no vector.
        var table = Table(Model().Skip(2).Select(r => r));
        var tuning = EaseTuning.Default with { FactorShare = 0.7, MinSeeds = 1 };
        var weightsOnly = EaseScorer.Score(table, [101], null, tuning with { FactorShare = 0 });

        Assert.Equal(weightsOnly, EaseScorer.Score(table, [101], null, tuning));
        Assert.Empty(EaseScorer.Score(table, [9_999], null, tuning));
        Assert.Empty(EaseScorer.Score(table, [], null, tuning));
        Assert.Empty(EaseScorer.Score(table, [101, 103], new Dictionary<long, double> { [101] = 0, [103] = 0 }, tuning));

        // A title with a vector and no weights of its own still gets the shelf a score, and a NaN weight counts nothing.
        var factorsOnly = EaseScorer.Score(table, [130], null, tuning);
        Assert.Equal(1, factorsOnly.Values.Max(), 1e-9);
        Assert.DoesNotContain(130L, factorsOnly.Keys);
        Assert.Equal(factorsOnly, EaseScorer.Score(table, [130, 131], new Dictionary<long, double> { [130] = 1, [131] = double.NaN }, tuning)
            .Append(new(131, factorsOnly[131])).OrderBy(kv => kv.Key).ToDictionary(), new Close());
        Assert.All(factorsOnly.Values, v => Assert.InRange(v, -1, 1));
    }

    /// <summary>Dropping title 131 as a pick can move the units, so only the order of the rest is compared.</summary>
    private sealed class Close : IEqualityComparer<Dictionary<long, double>>
    {
        public bool Equals(Dictionary<long, double>? x, Dictionary<long, double>? y) =>
            x!.Where(kv => kv.Key != 131).OrderByDescending(kv => kv.Value).Select(kv => kv.Key)
                .SequenceEqual(y!.Where(kv => kv.Key != 131).OrderByDescending(kv => kv.Value).Select(kv => kv.Key));

        public int GetHashCode(Dictionary<long, double> obj) => 0;
    }

    [Fact]
    public void A_title_in_no_weight_row_takes_a_discounted_factor_score_for_its_missing_half()
    {
        const double share = 0.6;
        const double standIn = 0.5;
        var model = Model();
        var table = Table(model);
        var seeds = new Dictionary<long, double> { [101] = 1.5, [102] = 0.5 };
        var tuning = EaseTuning.Default with { FactorShare = share, FactorNormTitles = 3, FactorStandIn = standIn, FactorFit = false };

        using var with = EaseScorer.ScorePaged(table, [101, 102], seeds, tuning);
        using var without = EaseScorer.ScorePaged(table, [101, 102], seeds, tuning with { FactorStandIn = 0 });
        double At(Embedding.PagedScoreBuffer scores, long id) => table.TryGetItem(id, out var item) ? scores.Get(item) : 0;

        // 103 is only ever a seed and 110 only a target, so both are in the table. 120 is in neither column.
        var plain = At(with, 110) / At(without, 110);
        Assert.Equal(plain, At(with, 103) / At(without, 103), 1e-6);
        Assert.Equal(plain * (share + ((1 - share) * standIn)) / share, At(with, 120) / At(without, 120), 1e-6);

        Assert.True(table.Covers(110, tuning) && table.Covers(120, tuning));
        Assert.True(table.Covers(110, tuning with { FactorShare = 0 }));
        Assert.False(table.Covers(120, tuning with { FactorShare = 0 }));
        Assert.False(table.Covers(9_999, tuning));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_mixed_order_takes_the_spread_of_the_weight_scores_and_carries_on_below_the_last_one(bool filtered)
    {
        var table = Table(Model());
        long[] seeds = [101, 102];
        Func<long, bool>? eligible = filtered ? id => id % 2 == 0 : null;
        var tuning = EaseTuning.Default with { FactorShare = 0.6, FactorNormTitles = 3, FactorFit = true };
        List<(long Id, double Score)> Shown(EaseTuning t)
        {
            using var scores = EaseScorer.ScorePaged(table, seeds, null, t, eligible);
            return [.. Enumerable.Range(0, scores.TouchedCount)
                .Select(i => (Id: table.ItemIdAt(scores.TouchedAt(i)), Score: scores.Get(scores.TouchedAt(i))))
                .Where(s => !seeds.Contains(s.Id) && (eligible is null || eligible(s.Id)))
                .OrderByDescending(s => s.Score)];
        }

        var weights = Shown(tuning with { FactorShare = 0 }).Where(s => s.Score > 0).ToList();
        var mixed = Shown(tuning with { FactorFit = false });
        var fitted = Shown(tuning);

        Assert.Equal(filtered ? 2 : 3, weights.Count);
        Assert.Equal(mixed.Select(s => s.Id), fitted.Select(s => s.Id));
        Assert.Equal(weights.Select(s => s.Score), fitted.Take(weights.Count).Select(s => s.Score), (x, y) => Math.Abs(x - y) < 1e-9);

        var last = weights.Count - 1;
        var below = mixed.Skip(weights.Count).TakeWhile(s => s.Score > 0).ToList();
        Assert.NotEmpty(below);
        for (var i = 0; i < below.Count; i++)
        {
            var expected = weights[last].Score * below[i].Score / mixed[last].Score;
            Assert.Equal(expected, fitted[weights.Count + i].Score, 1e-9);
        }
    }

    [Fact]
    public void Without_any_weight_score_the_factors_treat_every_title_alike()
    {
        var table = Table(Model());
        var tuning = EaseTuning.Default with { FactorShare = 0.6 };

        // 130 has a vector and no weights, so no title has a weight score to be short of.
        Assert.Equal(
            EaseScorer.Score(table, [130, 131], null, tuning with { FactorStandIn = 0 }),
            EaseScorer.Score(table, [130, 131], null, tuning));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(249)]
    [InlineData(250)]
    public void The_factors_take_part_once_the_table_knows_a_quarter_of_the_shelf(int covered)
    {
        // 101 has weights and a vector, the titles from 141 on only a vector.
        var table = Table(Model(400));
        long[] seeds = [.. new[] { 101L }.Concat(Enumerable.Range(141, 249).Select(i => (long)i)).Take(covered),
            .. Enumerable.Range(10_000, 1_000 - covered).Select(i => (long)i)];
        var shelf = new EaseShelf();

        using var scores = EaseScorer.ScorePaged(table, seeds, null, EaseTuning.Default, shelf: shelf);

        // Below the limit the page is the weights' own, and only the one seed that has some counts.
        var mixed = covered == 250;
        var known = mixed ? 0.25 : covered > 0 ? 0.001 : 0;
        using var weightsOnly = EaseScorer.ScorePaged(table, seeds, null, EaseTuning.Default with { FactorShare = 0 });
        Assert.Equal(mixed, shelf.UsesFactors);
        Assert.Equal(mixed, scores.TouchedCount > weightsOnly.TouchedCount);
        Assert.Equal(known, shelf.Covered, 1e-9);
        Assert.Equal(16 * known / 0.25, EaseTuning.Default.WeightFor(16, shelf.Covered), 1e-9);
        Assert.Equal(16, EaseTuning.Default.WeightFor(16, 0.9));
        Assert.Equal(EaseTuning.Default.Weight, EaseTuning.Default.WeightFor(0, shelf.Covered));
        Assert.Equal(0, (EaseTuning.Default with { Weight = 0 }).WeightFor(16, 1));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void The_factors_need_two_seeds_the_table_knows(int known, bool mixed)
    {
        // 141 and 142 have only a vector, which counts as known.
        long[] seeds = [.. new[] { 141L, 142L }.Take(known), .. Enumerable.Range(10_000, 4 - known).Select(i => (long)i)];
        var shelf = new EaseShelf();

        using var scores = EaseScorer.ScorePaged(Table(Model(400)), seeds, null, EaseTuning.Default, shelf: shelf);

        Assert.Equal(mixed, shelf.UsesFactors);
        Assert.Equal(mixed, scores.TouchedCount > 0);
    }

    [Fact]
    public void A_table_without_factors_says_so_and_counts_the_seeds_it_has_weights_for()
    {
        var shelf = new EaseShelf();
        using var scores = EaseScorer.ScorePaged(
            EaseTable.Build(Weights()), [101, 130], new Dictionary<long, double> { [101] = 1, [130] = 3 }, EaseTuning.Default, shelf: shelf);

        Assert.False(shelf.UsesFactors);
        Assert.Equal(0.25, shelf.Covered, 1e-9);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void A_narrow_filter_still_gets_finite_scores_with_the_best_at_one(int shown)
    {
        // The weights of 101 reach 110 to 112. The first case shows none of those.
        var table = Table(Model());
        Func<long, bool> eligible = shown == 1 ? id => id == 125 : id => id is 110 or 112 or 125 or 126;

        using var scores = EaseScorer.ScorePaged(table, [101, 102], null, EaseTuning.Default, eligible);

        var visible = Enumerable.Range(0, scores.TouchedCount).Select(scores.TouchedAt)
            .Where(i => eligible(table.ItemIdAt(i))).Select(i => scores.Get(i)).ToList();
        Assert.All(Enumerable.Range(0, scores.TouchedCount), i => Assert.InRange(scores.Get(scores.TouchedAt(i)), -1, 1));
        Assert.Equal(visible.Count > 0 && visible.Max() > 0 ? 1 : 0, visible.DefaultIfEmpty(0).Max(), 1e-9);
    }

    [Fact]
    public void A_table_scored_in_blocks_gives_every_title_the_score_of_one_pass()
    {
        var table = Table(Model(10_000));
        var factors = table.Factors!;
        long[] seeds = [101, 4_300, 9_000];
        bool Shown(long id) => id % 3 != 0;
        var vector = new float[Dims];
        Assert.True(factors.TryFold(
            seeds.Select(id => (table.TryGetItem(id, out var item) && factors.TryGetRow(item, out var row) ? row : -1, 1.0)), vector));
        var once = new float[factors.Count];
        factors.Score(vector, 0, once);
        var best = Enumerable.Range(0, once.Length)
            .Where(row => table.ItemIdAt(factors.ItemAt(row)) is var id && Shown(id) && !seeds.Contains(id)).Max(row => once[row]);

        using var scores = EaseScorer.ScorePaged(
            table, seeds, null, EaseTuning.Default with { FactorShare = 1, FactorFit = false }, Shown);

        for (var row = 0; row < once.Length; row++)
        {
            var item = factors.ItemAt(row);
            var expected = seeds.Contains(table.ItemIdAt(item)) ? 0 : Math.Clamp((double)once[row] / best, -1, 1);
            Assert.Equal(expected, scores.Get(item), 1e-9);
        }
    }

    [Fact]
    public void A_shelf_of_five_thousand_titles_scores_the_rest()
    {
        var table = Table(Model(6_000));
        var seeds = Enumerable.Range(101, 5_000).Select(i => (long)i).ToArray();
        var shelf = new EaseShelf();

        using var scores = EaseScorer.ScorePaged(table, seeds, null, EaseTuning.Default, shelf: shelf);

        Assert.True(shelf.UsesFactors);
        Assert.Equal(1, shelf.Covered, 1e-9);
        var rest = Enumerable.Range(5_101, 1_000).Select(id => table.TryGetItem(id, out var item) ? scores.Get(item) : double.NaN).ToList();
        Assert.Equal(1, rest.Max(), 1e-9);
        Assert.All(rest, value => Assert.InRange(value, -1, 1));
        Assert.All(seeds, id => Assert.Equal(0, table.TryGetItem(id, out var item) ? scores.Get(item) : 0));
    }

    [Fact]
    public void Nothing_shown_scores_nothing_and_a_cancelled_request_stops()
    {
        var table = Table(Model());
        var tuning = EaseTuning.Default with { FactorShare = 0.7 };

        using (var none = EaseScorer.ScorePaged(table, [101, 102], null, tuning, _ => false))
        {
            Assert.Equal(0, none.TouchedCount);
        }

        Assert.Throws<OperationCanceledException>(
            () => EaseScorer.ScorePaged(table, [101, 102], null, tuning, ct: new CancellationToken(true)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_way_the_factors_travel_gives_the_same_scores(bool wider)
    {
        // Wider: titles only the factors know, below and above every weight's id.
        var model = Model(wider ? 60 : 40);
        if (wider)
        {
            model.Insert(0, new Row(5, 1, model[3].Vector));
        }

        var tuning = EaseTuning.Default with { FactorShare = 0.6 };
        using var rows = Rows(model);
        var built = EaseTable.Build(Weights(), null, 0, true, rows);
        var expected = Ordered(EaseScorer.Score(built, [101, 102, 103], null, tuning));
        Assert.Equal(model.Count - 3, expected.Count);

        var path = WriteDb("ease-table.db", model);
        var cache = new EaseCache(new EaseOptions(path, _dir), NullLogger<EaseCache>.Instance);
        var streamed = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;
        Assert.True(streamed.IsMapped);
        Assert.Equal(expected, Ordered(EaseScorer.Score(streamed, [101, 102, 103], null, tuning)));

        var reloaded = (await new EaseCache(new EaseOptions(path, _dir), NullLogger<EaseCache>.Instance).GetAsync())!;
        Assert.Equal(expected, Ordered(EaseScorer.Score(reloaded, [101, 102, 103], null, tuning)));

        var again = Path.Combine(_dir, "again.weights");
        SnapshotFile.Save(again, EaseCache.SnapshotMagic, "k", built.WriteTo);
        var saved = SnapshotFile.Load(again, EaseCache.SnapshotMagic, "k", EaseTable.ReadFrom)!;
        Assert.Equal(expected, Ordered(EaseScorer.Score(saved, [101, 102, 103], null, tuning)));

        var wire = Path.Combine(_dir, "ease.mkbin");
        Assert.Equal(CompactGraphWire.EaseFactorWireVersion, CompactGraphWire.EncodeEaseFromSqlite(path, wire));
        var durable = Path.Combine(_dir, "ease.mkweights");
        CompactGraphWire.DecodeEaseToDurable(wire, durable, EaseCache.SnapshotMagic, 2, 1, 0);
        var decoded = SnapshotFile.Load(durable, EaseCache.SnapshotMagic, CompactGraphWire.DurableSnapshotKey, EaseTable.ReadFrom)!;
        Assert.Equal(expected, Ordered(EaseScorer.Score(decoded, [101, 102, 103], null, tuning)));
    }

    [Fact]
    public void A_table_without_factors_keeps_the_first_wire_version()
    {
        var path = WriteDb("plain.db", null);

        Assert.Equal(CompactGraphWire.CurrentWireVersion, CompactGraphWire.EncodeEaseFromSqlite(path, Path.Combine(_dir, "plain.mkbin")));
        Assert.Equal("none", CompactGraphWire.DescribeEaseFactors(path));
    }

    public static TheoryData<string, string> Damage => new()
    {
        { "UPDATE factor SET vec = substr(vec, 1, 10) WHERE item_id = 120", "10 bytes" },
        { "UPDATE factor SET vec = CAST(x'007E' || substr(vec, 3) AS BLOB) WHERE item_id = 120", "non-finite value" },
        { "UPDATE factor SET vec = 'text' WHERE item_id = 120", "0 bytes" },
        { "UPDATE factor SET gain = 9e999 WHERE item_id = 120", "gain" },
        { "UPDATE factor SET gain = 0 WHERE item_id = 120", "gain" },
        { "DELETE FROM factor WHERE item_id = 120", "trained on 40" },
        { "DELETE FROM meta WHERE key = 'factorRidge'", "settings" },
        { "UPDATE meta SET value = '0' WHERE key = 'factorDims'", "settings" },
        { "UPDATE meta SET value = NULL WHERE key = 'factorRidge'", "settings" },
        { "DROP TABLE meta", "no such table" },
        { "ALTER TABLE factor DROP COLUMN vec", "no such column" },
        { "ALTER TABLE factor DROP COLUMN gain", "no such column" },
    };

    [Theory]
    [MemberData(nameof(Damage))]
    public async Task A_damaged_factor_table_is_refused_and_costs_a_loaded_table_only_its_factors(string damage, string says)
    {
        var path = WriteDb("damaged.db", Model(), damage);
        using (var conn = new SqliteConnection($"Data Source={path};Mode=ReadOnly;Pooling=False"))
        {
            conn.Open();
            Assert.Contains(says, Assert.Throws<InvalidDataException>(() => EaseFactorRows.Read(conn)).Message);
        }

        // Without meta the packer already stops at the missing training fold.
        var refused = Assert.ThrowsAny<Exception>(() => CompactGraphWire.EncodeEaseFromSqlite(path, Path.Combine(_dir, "damaged.mkbin")));
        Assert.True(refused is InvalidDataException or InvalidOperationException, refused.ToString());

        var table = await new EaseCache(new EaseOptions(path, _dir), NullLogger<EaseCache>.Instance).GetAsync();
        Assert.NotNull(table);
        Assert.Null(table.Factors);
        Assert.Equal(Weights().Length, table.WeightCount);
    }

    public static TheoryData<string> SnapshotDamage => new()
    {
        "valid", "item-past-table", "items-not-ascending", "short-vectors", "short-scales", "nan-scale", "nan-gain", "nan-gram", "no-ridge",
    };

    [Theory]
    [MemberData(nameof(SnapshotDamage))]
    public void A_factor_section_that_does_not_check_out_reads_as_none(string damage)
    {
        var settings = new EaseFactorSettings(1, 0.1, damage == "no-ridge" ? 0 : 0.003, 2, 1);
        int[] items = damage switch
        {
            "item-past-table" => [0, 2],
            "items-not-ascending" => [1, 0],
            _ => [0, 1],
        };
        float[] gains = [1, damage == "nan-gain" ? float.NaN : 1];
        float[] scales = damage switch
        {
            "short-scales" => [1],
            "nan-scale" => [1, float.NaN],
            _ => [1, 1],
        };
        sbyte[] vectors = damage == "short-vectors" ? [1] : [1, 1];
        double[] gram = [damage == "nan-gram" ? double.NaN : 2];

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            EaseFactors.WriteSection(writer, settings, items, gains, scales, vectors, gram);
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream);
        Assert.Equal(damage == "valid", EaseFactors.ReadFrom(reader, 2) is not null);
    }

    private static List<KeyValuePair<long, double>> Ordered(Dictionary<long, double> scores) => [.. scores.OrderBy(kv => kv.Key)];

    private string WriteDb(string name, List<Row>? model, string? then = null)
    {
        var path = Path.Combine(_dir, name);
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        void Run(string sql, params (string Name, object Value)[] parameters)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (key, value) in parameters)
            {
                cmd.Parameters.AddWithValue(key, value);
            }

            cmd.ExecuteNonQuery();
        }

        Run("""
            CREATE TABLE weight (seed_id INTEGER NOT NULL, item_id INTEGER NOT NULL, weight REAL NOT NULL, PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            INSERT INTO meta VALUES ('schemaVersion', '1'), ('formatVersion', '2'), ('trainingFold', 'all'), ('statuses', 'COMPLETED');
            """);
        foreach (var (seed, target, weight) in Weights())
        {
            Run("INSERT INTO weight VALUES ($s, $t, $w)", ("$s", seed), ("$t", target), ("$w", (double)weight));
        }

        if (model is not null)
        {
            Run("CREATE TABLE factor (item_id INTEGER PRIMARY KEY, gain REAL NOT NULL, vec BLOB NOT NULL)");
            string Text(double value) => value.ToString(CultureInfo.InvariantCulture);
            foreach (var (key, value) in new[]
                     {
                         ("factorDims", Text(Dims)), ("factorUnobserved", Text(Settings.Unobserved)), ("factorRidge", Text(Settings.Ridge)),
                         ("factorTrainItems", Text(Settings.TrainItems)), ("factorSeedScale", Text(Settings.SeedScale)),
                     })
            {
                Run("INSERT INTO meta VALUES ($k, $v)", ("$k", key), ("$v", value));
            }

            foreach (var row in model)
            {
                var blob = new byte[row.Vector.Length * 2];
                for (var i = 0; i < row.Vector.Length; i++)
                {
                    BinaryPrimitives.WriteHalfLittleEndian(blob.AsSpan(i * 2), row.Vector[i]);
                }

                Run("INSERT INTO factor VALUES ($i, $g, $v)", ("$i", row.Id), ("$g", row.Gain), ("$v", blob));
            }
        }

        if (then is not null)
        {
            Run(then);
        }

        return path;
    }
}
