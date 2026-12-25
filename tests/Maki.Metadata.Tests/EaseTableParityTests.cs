using System.Collections.Concurrent;
using Maki.Metadata.Ease;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Maki.Metadata.Tests;

/// <summary>
/// The table stores targets as narrow or wide indices into an id vocabulary. It must answer every
/// question exactly as the table that stored the ids did, which is kept here as
/// <see cref="LegacyTable"/> with the scorer that read it.
/// </summary>
public class EaseTableParityTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "maki-easep-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A few thousand items: narrow.</summary>
    private static List<(long Seed, long Target, float Weight)> NarrowRows()
    {
        var rows = new List<(long, long, float)>();
        for (long seed = 1; seed <= 400; seed++)
        {
            var targets = new SortedSet<long>();
            for (var k = 0; k < 60; k++)
            {
                targets.Add(1_000_000 + (seed * 7919 + k * 104_729) % 5_000);
            }

            var k2 = 0;
            foreach (var target in targets)
            {
                rows.Add((seed * 13, target, Weight(seed, k2++)));
            }
        }

        rows.Add((5 * 13, 5 * 13, 0.5f));
        return rows;
    }

    /// <summary>More than 65,536 distinct targets: wide.</summary>
    private static List<(long Seed, long Target, float Weight)> WideRows()
    {
        var rows = new List<(long, long, float)>();
        for (long seed = 1; seed <= 800; seed++)
        {
            for (var k = 0; k < 100; k++)
            {
                var target = k < 5 ? 9_000_000 + k : 10_000_000 + seed * 1_000 + k * 3;
                rows.Add((seed * 2, target, Weight(seed, k)));
            }
        }

        return rows;
    }

    private static float Weight(long seed, int k)
    {
        var raw = ((seed * 31 + k * 17) % 201 - 100) / 997f;
        return k % 41 == 0 ? 0f : raw;
    }

    /// <summary>The same rows shuffled, with later duplicates and dropped rows, for the sorting path.</summary>
    private static List<(long Seed, long Target, float Weight)> Shuffled(List<(long Seed, long Target, float Weight)> rows)
    {
        var shuffled = new List<(long Seed, long Target, float Weight)>(rows);
        var rng = new Random(20261202);
        for (var i = shuffled.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
        }

        for (var i = 0; i < 50; i++)
        {
            var (seed, target, weight) = shuffled[i * 7];
            shuffled.Add((seed, target, weight + 1));
        }

        shuffled.Add((1, 2, float.NaN));
        shuffled.Add((1, 3, float.PositiveInfinity));
        return shuffled;
    }

    public static TheoryData<string, bool> Cases => new()
    {
        { "narrow", true },
        { "narrow-shuffled", true },
        { "wide", false },
        { "wide-shuffled", false },
    };

    private static List<(long Seed, long Target, float Weight)> RowsFor(string name) => name switch
    {
        "narrow" => NarrowRows(),
        "narrow-shuffled" => Shuffled(NarrowRows()),
        "wide" => WideRows(),
        _ => Shuffled(WideRows()),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_table_answers_as_the_id_table_did(string name, bool narrow)
    {
        var rows = RowsFor(name);
        var legacy = LegacyTable.Build(rows);
        var table = EaseTable.Build(rows, expectedRows: name.EndsWith("shuffled", StringComparison.Ordinal) ? 0 : rows.Count);

        Assert.Equal(narrow, table.IsNarrow);
        AssertSame(legacy, table);
        AssertScoresMatch(legacy, table, rows);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_snapshot_round_trip_keeps_every_answer(string name, bool narrow)
    {
        var rows = RowsFor(name);
        var legacy = LegacyTable.Build(rows);
        var built = EaseTable.Build(rows, new DateTime(2026, 11, 16, 17, 57, 56, DateTimeKind.Utc));
        var path = Path.Combine(_dir, name + ".weights");
        SnapshotFile.Save(path, 0x3245534145434B4D, "k", built.WriteTo);

        var mapped = SnapshotFile.Load(path, 0x3245534145434B4D, "k", EaseTable.ReadFrom)!;

        Assert.True(mapped.IsMapped);
        Assert.Equal(narrow, mapped.IsNarrow);
        Assert.Equal(built.GeneratedAt, mapped.GeneratedAt);
        AssertSame(legacy, mapped);
        AssertScoresMatch(legacy, mapped, rows);
    }

    [Fact]
    public void An_empty_build_round_trips()
    {
        var built = EaseTable.Build([(1, 1, 0.5f), (2, 3, 0f)]);
        var path = Path.Combine(_dir, "empty.weights");
        SnapshotFile.Save(path, 0x3245534145434B4D, "k", built.WriteTo);

        var read = SnapshotFile.Load(path, 0x3245534145434B4D, "k", EaseTable.ReadFrom)!;

        Assert.Equal(0, built.Count);
        Assert.Equal(0, read.Count);
        Assert.Equal(0, read.WeightCount);
    }

    [Fact]
    public async Task A_snapshot_in_the_old_layout_is_rebuilt_rather_than_read()
    {
        var path = Path.Combine(_dir, "ease-table.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE weight (seed_id INTEGER, item_id INTEGER, weight REAL, PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO weight VALUES (1, 10, 0.4), (1, 11, -0.2), (2, 10, 0.1);
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var file = new FileInfo(path);
        var key = $"{SnapshotFile.BuildIdentity}|{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        var snapshot = Path.ChangeExtension(path, ".weights");
        SnapshotFile.Save(snapshot, 0x3145534145434B4D, key, writer =>
        {
            SnapshotFile.WriteArray<long>(writer, [1, 2]);
            SnapshotFile.WriteArray<int>(writer, [0, 2, 3]);
            SnapshotFile.WriteArray<long>(writer, [10, 11, 10]);
            SnapshotFile.WriteArray<float>(writer, [0.4f, -0.2f, 0.1f]);
            writer.Write(0L);
            writer.Write(false);
        });

        var logger = new RecordingLogger();
        var cache = new EaseCache(new EaseOptions(path), logger);
        var table = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.Equal(0.4f, table.WeightOf(0, 10));
        Assert.Equal(-0.2f, table.WeightOf(0, 11));

        var again = new RecordingLogger();
        var reloaded = (await new EaseCache(new EaseOptions(path), again).GetAsync())!;
        Assert.Contains(again.Messages, m => m.Contains("from its snapshot"));
        Assert.True(reloaded.IsMapped);
        Assert.Equal(0.1f, reloaded.WeightOf(1, 10));
    }

    /// <summary>A snapshot in the current layout with every column given, valid or not.</summary>
    private static void SaveColumns(string path, string key, long[] seeds, int[] offsets, long[] items,
        ushort[]? narrow, int[]? wide, float[] weights) =>
        SnapshotFile.Save(path, 0x3445534145434B4D, key, writer =>
        {
            SnapshotFile.WriteArray<long>(writer, seeds);
            SnapshotFile.WriteArray<int>(writer, offsets);
            SnapshotFile.WriteArray<long>(writer, items);
            writer.Write(narrow is not null);
            if (narrow is not null)
            {
                SnapshotFile.WriteArray<ushort>(writer, narrow);
            }
            else
            {
                SnapshotFile.WriteArray<int>(writer, wide!);
            }

            SnapshotFile.WriteArray<float>(writer, weights);
            writer.Write(0L);
            writer.Write(false);
            writer.Write(true);
            writer.Write(false);
        });

    public static TheoryData<string> Corruptions => new()
    {
        "valid", "valid-wide", "target-past-items", "wide-target-past-items", "wide-target-negative",
        "items-not-ascending", "seeds-not-ascending", "targets-not-ascending", "offsets-go-back", "first-offset-not-zero"
    };

    [Theory]
    [MemberData(nameof(Corruptions))]
    public void A_snapshot_whose_indices_do_not_check_out_reads_as_none(string corruption)
    {
        long[] seeds = corruption == "seeds-not-ascending" ? [2, 1] : [1, 2];
        int[] offsets = corruption switch
        {
            "offsets-go-back" => [0, 4, 3],
            "first-offset-not-zero" => [1, 2, 3],
            _ => [0, 2, 3],
        };
        long[] items = corruption == "items-not-ascending" ? [11, 10] : [10, 11];
        ushort[] narrow = corruption switch
        {
            "target-past-items" => [0, 2, 0],
            "targets-not-ascending" => [1, 0, 0],
            _ => [0, 1, 0],
        };
        int[]? wide = corruption switch
        {
            "valid-wide" => [0, 1, 0],
            "wide-target-past-items" => [0, 2, 0],
            "wide-target-negative" => [0, -1, 0],
            _ => null,
        };
        var path = Path.Combine(_dir, corruption + ".weights");
        SaveColumns(path, "k", seeds, offsets, items, wide is null ? narrow : null, wide, [0.4f, -0.2f, 0.1f]);

        var read = SnapshotFile.Load(path, 0x3445534145434B4D, "k", EaseTable.ReadFrom);

        if (corruption.StartsWith("valid", StringComparison.Ordinal))
        {
            Assert.NotNull(read);
            Assert.Equal(-0.2f, read.WeightOf(0, 11));
        }
        else
        {
            Assert.Null(read);
        }
    }

    [Fact]
    public async Task A_corrupt_snapshot_under_the_right_key_is_rebuilt_from_the_database()
    {
        var path = Path.Combine(_dir, "ease-table.db");
        using (var conn = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE weight (seed_id INTEGER, item_id INTEGER, weight REAL, PRIMARY KEY (seed_id, item_id)) WITHOUT ROWID;
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                INSERT INTO weight VALUES (1, 10, 0.4), (1, 11, -0.2), (2, 10, 0.1);
                """;
            cmd.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        var file = new FileInfo(path);
        var key = $"{SnapshotFile.BuildIdentity}|{file.LastWriteTimeUtc.Ticks}:{file.Length}";
        SaveColumns(Path.ChangeExtension(path, ".weights"), key, [1, 2], [0, 2, 3], [10, 11], [0, 9, 0], null,
            [0.4f, -0.2f, 0.1f]);

        var logger = new RecordingLogger();
        var cache = new EaseCache(new EaseOptions(path), logger);
        var table = (await cache.GetAsync())!;
        await cache.SnapshotSavedForTest;

        Assert.DoesNotContain(logger.Messages, m => m.Contains("from its snapshot"));
        Assert.Equal(-0.2f, table.WeightOf(0, 11));
        Assert.Equal(0.1f, table.WeightOf(1, 10));
    }

    private static void AssertSame(LegacyTable legacy, EaseTable table)
    {
        Assert.Equal(legacy.Count, table.Count);
        Assert.Equal(legacy.WeightCount, table.WeightCount);
        foreach (var seedId in legacy.SeedIds)
        {
            Assert.True(legacy.TryGetSeed(seedId, out var old));
            Assert.True(table.TryGetSeed(seedId, out var seed));
            Assert.Equal(old, seed);
            var targets = legacy.TargetsAt(old).ToArray();
            Assert.Equal(targets, table.TargetsAt(seed).ToArray());
            Assert.Equal(legacy.WeightsAt(old).ToArray(), table.WeightsAt(seed).ToArray());
            foreach (var target in targets.Concat([-1L, 0L, targets[0] + 1, targets[^1] + 1, long.MaxValue]))
            {
                Assert.Equal(legacy.WeightOf(old, target), table.WeightOf(seed, target));
            }
        }

        Assert.False(table.TryGetSeed(-5, out _));
    }

    private static void AssertScoresMatch(LegacyTable legacy, EaseTable table, List<(long Seed, long Target, float Weight)> rows)
    {
        var seedIds = rows.Select(r => r.Seed).Distinct().Order().ToArray();
        var tunings = new[] { EaseTuning.Default, EaseTuning.Default with { KeepNegative = false } };
        for (var set = 0; set < 12; set++)
        {
            var seeds = seedIds.Where((_, i) => (i * 7 + set) % (set + 3) == 0).Take(40).Append(-7L).ToArray();
            var weights = set % 2 == 0 ? null : seeds.ToDictionary(s => s, s => (s % 5) * 0.4);
            foreach (var tuning in tunings)
            {
                var expected = LegacyTable.Score(legacy, seeds, weights, tuning).ToList();
                var actual = EaseScorer.Score(table, seeds, weights, tuning).ToList();
                Assert.Equal(expected, actual);
            }
        }
    }

    /// <summary>The table and scorer as they were before targets became indices.</summary>
    private sealed class LegacyTable
    {
        private readonly long[] _seeds;
        private readonly int[] _offsets;
        private readonly long[] _targets;
        private readonly float[] _weights;

        private LegacyTable(long[] seeds, int[] offsets, long[] targets, float[] weights)
        {
            _seeds = seeds;
            _offsets = offsets;
            _targets = targets;
            _weights = weights;
        }

        public int Count => _seeds.Length;

        public int WeightCount => _weights.Length;

        public IEnumerable<long> SeedIds => _seeds;

        public bool TryGetSeed(long id, out int seed)
        {
            seed = Array.BinarySearch(_seeds, id);
            return seed >= 0;
        }

        public ReadOnlySpan<long> TargetsAt(int seed) => _targets.AsSpan(_offsets[seed], _offsets[seed + 1] - _offsets[seed]);

        public ReadOnlySpan<float> WeightsAt(int seed) => _weights.AsSpan(_offsets[seed], _offsets[seed + 1] - _offsets[seed]);

        public float WeightOf(int seed, long target)
        {
            var at = TargetsAt(seed).BinarySearch(target);
            return at >= 0 ? WeightsAt(seed)[at] : 0;
        }

        public static LegacyTable Build(IEnumerable<(long Seed, long Target, float Weight)> rows)
        {
            var seedCol = new List<long>();
            var targetCol = new List<long>();
            var weightCol = new List<float>();
            var sorted = true;
            foreach (var (seed, target, weight) in rows)
            {
                if (seed == target || !float.IsFinite(weight) || weight == 0)
                {
                    continue;
                }

                if (seedCol.Count > 0
                    && (seed < seedCol[^1] || (seed == seedCol[^1] && target <= targetCol[^1])))
                {
                    sorted = false;
                }

                seedCol.Add(seed);
                targetCol.Add(target);
                weightCol.Add(weight);
            }

            var count = seedCol.Count;
            var seedArr = seedCol.ToArray();
            var targets = targetCol.ToArray();
            var weights = weightCol.ToArray();
            if (!sorted)
            {
                var order = Enumerable.Range(0, count).ToArray();
                Array.Sort(order, (a, b) => seedArr[a] != seedArr[b]
                    ? seedArr[a].CompareTo(seedArr[b])
                    : targets[a] != targets[b] ? targets[a].CompareTo(targets[b]) : a.CompareTo(b));
                var s = new long[count];
                var t = new long[count];
                var w = new float[count];
                var kept = 0;
                foreach (var i in order)
                {
                    if (kept > 0 && s[kept - 1] == seedArr[i] && t[kept - 1] == targets[i])
                    {
                        continue;
                    }

                    s[kept] = seedArr[i];
                    t[kept] = targets[i];
                    w[kept] = weights[i];
                    kept++;
                }

                seedArr = s[..kept];
                targets = t[..kept];
                weights = w[..kept];
                count = kept;
            }

            var seeds = new List<long>();
            var offsets = new List<int> { 0 };
            for (var i = 0; i < count; i++)
            {
                if (seeds.Count == 0 || seeds[^1] != seedArr[i])
                {
                    if (seeds.Count > 0)
                    {
                        offsets.Add(i);
                    }

                    seeds.Add(seedArr[i]);
                }
            }

            if (seeds.Count > 0)
            {
                offsets.Add(count);
            }

            return new LegacyTable([.. seeds], [.. offsets], targets, weights);
        }

        public static Dictionary<long, double> Score(
            LegacyTable table,
            IReadOnlyCollection<long> seedIds,
            IReadOnlyDictionary<long, double>? seedWeights,
            EaseTuning tuning)
        {
            var scores = new Dictionary<long, double>();
            var seeds = new HashSet<long>(seedIds);
            foreach (var seedId in seeds)
            {
                if (!table.TryGetSeed(seedId, out var seed))
                {
                    continue;
                }

                var seedWeight = seedWeights is not null && seedWeights.TryGetValue(seedId, out var w) ? w : 1.0;
                if (seedWeight <= 0)
                {
                    continue;
                }

                var targets = table.TargetsAt(seed);
                var weights = table.WeightsAt(seed);
                for (var i = 0; i < targets.Length; i++)
                {
                    if (weights[i] < 0 && !tuning.KeepNegative)
                    {
                        continue;
                    }

                    if (seeds.Contains(targets[i]))
                    {
                        continue;
                    }

                    scores[targets[i]] = scores.GetValueOrDefault(targets[i]) + (seedWeight * weights[i]);
                }
            }

            var max = 0.0;
            foreach (var value in scores.Values)
            {
                max = Math.Max(max, value);
            }

            if (max <= 0)
            {
                return [];
            }

            foreach (var id in scores.Keys.ToArray())
            {
                scores[id] = Math.Max(-1, scores[id] / max);
            }

            return scores;
        }
    }

    private sealed class RecordingLogger : ILogger<EaseCache>
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception));
    }
}
