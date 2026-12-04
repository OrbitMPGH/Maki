using Maki.Metadata.Catalogue;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Maki.Metadata.Ease;

/// <summary>
/// A directed, signed item-item weight table over MangaBaka ids: for each seed, the weights an
/// EASE^R fit gave its strongest neighbours (<c>distribution/build-ease-table.py</c>).
///
/// <para>
/// Not a <see cref="RecoGraph.PairGraphIndex"/>. That shape is undirected with one positive weight
/// per pair, while an EASE weight is directed (<c>B[a, b]</c> is not <c>B[b, a]</c>) and negative
/// on roughly half its rows, and the negatives carry a third of what the table is worth.
/// </para>
///
/// <para>
/// CSR over sorted seed ids, targets sorted within each seed. A target is stored as its index into
/// the sorted ids of every target, as a <see cref="ushort"/> while there are at most 65,536 of them
/// (the shipped table has 20,000) and an <see cref="int"/> past that, like
/// <see cref="RecoGraph.PairGraphIndex"/>; the weights stay <see cref="float"/>. Immutable once
/// built, so readers need no lock. The columns are either heap arrays or slices of a mapped
/// snapshot (<see cref="SnapshotFile"/>), the same as the co-read graph's.
/// </para>
/// </summary>
public sealed class EaseTable
{
    private const int NarrowLimit = ushort.MaxValue + 1;

    private readonly Column<long> _seeds;
    private readonly Column<int> _offsets;
    private readonly Column<long> _items;
    private readonly bool _isNarrow;
    private readonly Column<ushort> _narrow;
    private readonly Column<int> _wide;
    private readonly Column<float> _weights;
    private readonly DateTime? _generatedAt;

    private EaseTable(
        Column<long> seeds, Column<int> offsets, Column<long> items, bool isNarrow, Column<ushort> narrow,
        Column<int> wide, Column<float> weights, DateTime? generatedAt)
    {
        _seeds = seeds;
        _offsets = offsets;
        _items = items;
        _isNarrow = isNarrow;
        _narrow = narrow;
        _wide = wide;
        _weights = weights;
        _generatedAt = generatedAt;
    }

    /// <summary>Seeds that carry at least one weight.</summary>
    public int Count => _seeds.Length;

    /// <summary>Distinct targets referenced by the table.</summary>
    internal int ItemCount => _items.Length;

    /// <summary>Stored weights across every seed.</summary>
    public int WeightCount => _weights.Length;

    /// <summary>When the artifact was generated, if its meta table says.</summary>
    public DateTime? GeneratedAt => _generatedAt;

    internal bool IsMapped => _weights.IsMapped;

    /// <summary>True when target indices are stored as <see cref="ushort"/>.</summary>
    internal bool IsNarrow => _isNarrow;

    internal long ItemIdAt(int item) => _items[item];

    internal bool TryGetItem(long id, out int item)
    {
        item = _items.Span.BinarySearch(id);
        return item >= 0;
    }

    public bool TryGetSeed(long id, out int seed)
    {
        seed = _seeds.Span.BinarySearch(id);
        return seed >= 0;
    }

    public Targets TargetsAt(int seed)
    {
        var start = _offsets[seed];
        var length = _offsets[seed + 1] - start;
        return new Targets(
            _items.Span,
            _isNarrow ? _narrow.AsSpan(start, length) : default,
            _isNarrow ? default : _wide.AsSpan(start, length),
            length);
    }

    public ReadOnlySpan<float> WeightsAt(int seed) => _weights.AsSpan(_offsets[seed], _offsets[seed + 1] - _offsets[seed]);

    /// <summary>The weight from <paramref name="seed"/> to <paramref name="target"/>, or 0 when none is stored.</summary>
    public float WeightOf(int seed, long target)
    {
        var item = _items.Span.BinarySearch(target);
        if (item < 0)
        {
            return 0;
        }

        var start = _offsets[seed];
        var length = _offsets[seed + 1] - start;
        var at = _isNarrow
            ? _narrow.AsSpan(start, length).BinarySearch((ushort)item)
            : _wide.AsSpan(start, length).BinarySearch(item);
        return at >= 0 ? _weights[start + at] : 0;
    }

    /// <summary>One seed's target ids, in ascending order, whichever width their indices are stored at.</summary>
    public readonly ref struct Targets(ReadOnlySpan<long> items, ReadOnlySpan<ushort> narrow, ReadOnlySpan<int> wide, int length)
    {
        private readonly ReadOnlySpan<long> _items = items;
        private readonly ReadOnlySpan<ushort> _narrow = narrow;
        private readonly ReadOnlySpan<int> _wide = wide;

        public int Length { get; } = length;

        internal int ItemIndexAt(int i) => _wide.IsEmpty ? _narrow[i] : _wide[i];

        public long this[int i] => _items[_wide.IsEmpty ? _narrow[i] : _wide[i]];

        public long[] ToArray()
        {
            var ids = new long[Length];
            for (var i = 0; i < ids.Length; i++)
            {
                ids[i] = this[i];
            }

            return ids;
        }
    }

    /// <summary>
    /// Builds the table from (seed, target, weight) rows in any order. Self-weights and non-finite or
    /// zero weights are dropped. <paramref name="expectedRows"/> sizes the arrays up front; rows in
    /// (seed, target) order are stored as they arrive, anything else is sorted first.
    /// </summary>
    public static EaseTable Build(
        IEnumerable<(long Seed, long Target, float Weight)> rows, DateTime? generatedAt = null, int expectedRows = 0)
    {
        var builder = new Builder(expectedRows);
        using var rest = rows.GetEnumerator();
        while (rest.MoveNext())
        {
            var (seed, target, weight) = rest.Current;
            if (seed == target || !float.IsFinite(weight) || weight == 0)
            {
                continue;
            }

            if (!builder.TryAdd(seed, target, weight))
            {
                return Build(Sorted(builder.Rows().Append((seed, target, weight)), rest), generatedAt);
            }
        }

        return builder.ToTable(generatedAt);
    }

    /// <summary>
    /// Every valid row in (seed, target) order. The exporter writes a WITHOUT ROWID table keyed on
    /// (seed, target), so a plain scan never gets here; a duplicate pair keeps its first row.
    /// </summary>
    private static IEnumerable<(long Seed, long Target, float Weight)> Sorted(
        IEnumerable<(long Seed, long Target, float Weight)> read,
        IEnumerator<(long Seed, long Target, float Weight)> rest)
    {
        var seedCol = new List<long>();
        var targetCol = new List<long>();
        var weightCol = new List<float>();
        foreach (var (seed, target, weight) in read)
        {
            seedCol.Add(seed);
            targetCol.Add(target);
            weightCol.Add(weight);
        }

        while (rest.MoveNext())
        {
            var (seed, target, weight) = rest.Current;
            if (seed == target || !float.IsFinite(weight) || weight == 0)
            {
                continue;
            }

            seedCol.Add(seed);
            targetCol.Add(target);
            weightCol.Add(weight);
        }

        var order = Enumerable.Range(0, seedCol.Count).ToArray();
        Array.Sort(order, (a, b) => seedCol[a] != seedCol[b]
            ? seedCol[a].CompareTo(seedCol[b])
            : targetCol[a] != targetCol[b] ? targetCol[a].CompareTo(targetCol[b]) : a.CompareTo(b));
        var kept = 0;
        long lastSeed = 0, lastTarget = 0;
        foreach (var i in order)
        {
            if (kept > 0 && lastSeed == seedCol[i] && lastTarget == targetCol[i])
            {
                continue;
            }

            lastSeed = seedCol[i];
            lastTarget = targetCol[i];
            kept++;
            yield return (seedCol[i], targetCol[i], weightCol[i]);
        }
    }

    /// <summary>
    /// Stores rows that arrive in (seed, target) order. A target gets a provisional index in order of
    /// first sight, renumbered by id once every row is in, so each row costs its index and weight
    /// rather than a <see cref="long"/> id.
    /// </summary>
    private sealed class Builder(int expectedRows)
    {
        private readonly Dictionary<long, int> _slots = [];
        private readonly List<long> _items = [];
        private readonly List<long> _seeds = [];
        private readonly List<int> _offsets = [0];
        private ushort[]? _narrow = new ushort[Math.Max(16, expectedRows)];
        private int[]? _wide;
        private float[] _weights = new float[Math.Max(16, expectedRows)];
        private int _count;

        public bool TryAdd(long seed, long target, float weight)
        {
            if (_count > 0)
            {
                var lastSeed = _seeds[^1];
                if (seed < lastSeed || (seed == lastSeed && target <= _items[SlotAt(_count - 1)]))
                {
                    return false;
                }
            }

            if (_seeds.Count == 0 || _seeds[^1] != seed)
            {
                if (_seeds.Count > 0)
                {
                    _offsets.Add(_count);
                }

                _seeds.Add(seed);
            }

            if (!_slots.TryGetValue(target, out var slot))
            {
                slot = _items.Count;
                _slots[target] = slot;
                _items.Add(target);
            }

            if (_count == _weights.Length)
            {
                var grown = _weights.Length * 2;
                Array.Resize(ref _weights, grown);
                if (_narrow is not null)
                {
                    Array.Resize(ref _narrow, grown);
                }
                else
                {
                    Array.Resize(ref _wide, grown);
                }
            }

            if (_narrow is not null && slot >= NarrowLimit)
            {
                _wide = new int[_weights.Length];
                for (var i = 0; i < _count; i++)
                {
                    _wide[i] = _narrow[i];
                }

                _narrow = null;
            }

            if (_narrow is not null)
            {
                _narrow[_count] = (ushort)slot;
            }
            else
            {
                _wide![_count] = slot;
            }

            _weights[_count++] = weight;
            return true;
        }

        private int SlotAt(int row) => _narrow is not null ? _narrow[row] : _wide![row];

        /// <summary>What was stored so far, as rows again, for a build that has to sort after all.</summary>
        public IEnumerable<(long Seed, long Target, float Weight)> Rows()
        {
            for (var seed = 0; seed < _seeds.Count; seed++)
            {
                var end = seed + 1 < _offsets.Count ? _offsets[seed + 1] : _count;
                for (var row = _offsets[seed]; row < end; row++)
                {
                    yield return (_seeds[seed], _items[SlotAt(row)], _weights[row]);
                }
            }
        }

        public EaseTable ToTable(DateTime? generatedAt)
        {
            if (_seeds.Count > 0)
            {
                _offsets.Add(_count);
            }

            var items = _items.ToArray();
            var bySlot = Enumerable.Range(0, items.Length).ToArray();
            Array.Sort(items, bySlot);
            var rank = new int[items.Length];
            for (var i = 0; i < bySlot.Length; i++)
            {
                rank[bySlot[i]] = i;
            }

            if (_weights.Length != _count)
            {
                Array.Resize(ref _weights, _count);
            }

            if (_narrow is not null)
            {
                if (_narrow.Length != _count)
                {
                    Array.Resize(ref _narrow, _count);
                }

                for (var i = 0; i < _narrow.Length; i++)
                {
                    _narrow[i] = (ushort)rank[_narrow[i]];
                }

                return new EaseTable([.. _seeds], [.. _offsets], items, true, _narrow, default, _weights, generatedAt);
            }

            if (_wide!.Length != _count)
            {
                Array.Resize(ref _wide, _count);
            }

            for (var i = 0; i < _wide.Length; i++)
            {
                _wide[i] = rank[_wide[i]];
            }

            return new EaseTable([.. _seeds], [.. _offsets], items, false, default, _wide, _weights, generatedAt);
        }
    }

    internal enum StreamSnapshotResult
    {
        Written,
        Empty,
        Unsorted,
    }

    /// <summary>
    /// Single-pass direct SQLite reader for <see cref="EaseCache"/>: reads <c>weight</c> via
    /// <see cref="raw.sqlite3_step"/> into native buffers using <see cref="NativeLongIntMap"/>
    /// (zero managed LOH, zero <c>SqliteDataReader</c> / iterator overhead) and writes exact
    /// <see cref="WriteTo"/> layout straight into <paramref name="writer"/>.
    /// </summary>
    internal static StreamSnapshotResult TryWriteStreamedSnapshotFromSqlite(
        BinaryWriter writer,
        SqliteConnection conn,
        DateTime? generatedAt,
        int expectedRows,
        int expectedItems)
    {
        var initialCapacity = Math.Max(16, expectedRows > 0 ? expectedRows : 16_384);
        var itemCapacity = Math.Max(1024, expectedItems);
        using var slots = new NativeLongIntMap(itemCapacity);
        using var items = new NativeList<long>(itemCapacity);
        using var seeds = new NativeList<long>(itemCapacity);
        using var offsets = new NativeList<int>(itemCapacity + 1);
        offsets.Add(0);
        NativeList<ushort>? narrow = null;
        NativeList<int>? wide = null;
        using var weights = new NativeList<float>(initialCapacity);
        try
        {
            narrow = new NativeList<ushort>(initialCapacity);
            long lastSeed = 0;
            long lastTarget = 0;
            var count = 0;

            var rc = raw.sqlite3_prepare_v2(conn.Handle, "SELECT seed_id, item_id, weight FROM weight", out var stmt);
            if (rc != raw.SQLITE_OK)
            {
                SqliteException.ThrowExceptionForRC(rc, conn.Handle);
            }

            using (stmt)
            {
                while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    var seed = raw.sqlite3_column_int64(stmt, 0);
                    var target = raw.sqlite3_column_int64(stmt, 1);
                    if (seed == target || raw.sqlite3_column_type(stmt, 2) == raw.SQLITE_NULL)
                    {
                        continue;
                    }

                    var weight = (float)raw.sqlite3_column_double(stmt, 2);
                    if (!float.IsFinite(weight) || weight == 0)
                    {
                        continue;
                    }

                    if (count > 0)
                    {
                        if (seed == lastSeed && target == lastTarget)
                        {
                            continue;
                        }

                        if (seed < lastSeed || (seed == lastSeed && target < lastTarget))
                        {
                            return StreamSnapshotResult.Unsorted;
                        }
                    }

                    if (seeds.Count == 0 || lastSeed != seed)
                    {
                        if (seeds.Count > 0)
                        {
                            offsets.Add(count);
                        }

                        seeds.Add(seed);
                    }

                    lastSeed = seed;
                    lastTarget = target;

                    var slot = slots.GetOrAddDense(target, out var added);
                    if (added)
                    {
                        items.Add(target);
                    }

                    if (narrow is not null && slot >= NarrowLimit)
                    {
                        wide = new NativeList<int>(Math.Max(initialCapacity, count + 1));
                        var narrowSpan = narrow.AsSpan();
                        for (var i = 0; i < narrowSpan.Length; i++)
                        {
                            wide.Add(narrowSpan[i]);
                        }

                        narrow.Dispose();
                        narrow = null;
                    }

                    if (narrow is not null)
                    {
                        narrow.Add((ushort)slot);
                    }
                    else
                    {
                        wide!.Add(slot);
                    }

                    weights.Add(weight);
                    count++;
                }

                if (rc != raw.SQLITE_DONE)
                {
                    SqliteException.ThrowExceptionForRC(rc, conn.Handle);
                }
            }

            if (seeds.Count == 0)
            {
                return StreamSnapshotResult.Empty;
            }

            offsets.Add(count);
            slots.Dispose();
            WriteStreamedBuffers(writer, seeds, offsets, items, narrow, wide, weights, generatedAt);
            return StreamSnapshotResult.Written;
        }
        finally
        {
            narrow?.Dispose();
            wide?.Dispose();
        }
    }

    private static void WriteStreamedBuffers(
        BinaryWriter writer,
        NativeList<long> seeds,
        NativeList<int> offsets,
        NativeList<long> items,
        NativeList<ushort>? narrow,
        NativeList<int>? wide,
        NativeList<float> weights,
        DateTime? generatedAt)
    {
        var itemCount = items.Count;
        using var bySlotBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        using var rankBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
        var itemsSpan = items.AsSpan();
        var bySlot = bySlotBuf.AsSpan<int>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            bySlot[i] = i;
        }

        itemsSpan.Sort(bySlot);
        var rank = rankBuf.AsSpan<int>(itemCount);
        for (var i = 0; i < itemCount; i++)
        {
            rank[bySlot[i]] = i;
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)seeds.AsSpan());
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets.AsSpan());
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)itemsSpan);
        var isNarrow = narrow is not null;
        writer.Write(isNarrow);
        if (isNarrow)
        {
            var narrowSpan = narrow!.AsSpan();
            for (var i = 0; i < narrowSpan.Length; i++)
            {
                narrowSpan[i] = (ushort)rank[narrowSpan[i]];
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<ushort>)narrowSpan);
        }
        else
        {
            var wideSpan = wide!.AsSpan();
            for (var i = 0; i < wideSpan.Length; i++)
            {
                wideSpan[i] = rank[wideSpan[i]];
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)wideSpan);
        }

        SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)weights.AsSpan());
        writer.Write(generatedAt?.ToBinary() ?? 0L);
        writer.Write(generatedAt.HasValue);
    }

    /// <summary>
    /// Streams already-ordered <c>(seed, target, weight)</c> rows into <see cref="WriteTo"/> layout
    /// using native buffers and a sharded target map so cold snapshot builds allocate no Large Object
    /// Heap arrays. Returns false when the input is empty or arrives out of <c>(seed, target)</c>
    /// order, letting the caller fall back cleanly to <see cref="Build"/>.
    /// </summary>
    internal static bool TryWriteStreamedSnapshot(
        BinaryWriter writer,
        IEnumerable<(long Seed, long Target, float Weight)> rows,
        DateTime? generatedAt,
        int expectedRows)
    {
        var initialCapacity = Math.Max(16, expectedRows);
        var slots = new ShardedLongMap<int>();
        using var items = new NativeList<long>(1024);
        using var seeds = new NativeList<long>(1024);
        using var offsets = new NativeList<int>(1024);
        offsets.Add(0);
        NativeList<ushort>? narrow = null;
        NativeList<int>? wide = null;
        using var weights = new NativeList<float>(initialCapacity);
        try
        {
            narrow = new NativeList<ushort>(initialCapacity);
            long lastSeed = 0;
            long lastTarget = 0;
            var count = 0;
            foreach (var (seed, target, weight) in rows)
            {
                if (seed == target || !float.IsFinite(weight) || weight == 0)
                {
                    continue;
                }

                if (count > 0)
                {
                    if (seed == lastSeed && target == lastTarget)
                    {
                        continue;
                    }

                    if (seed < lastSeed || (seed == lastSeed && target < lastTarget))
                    {
                        return false;
                    }
                }

                if (seeds.Count == 0 || lastSeed != seed)
                {
                    if (seeds.Count > 0)
                    {
                        offsets.Add(count);
                    }

                    seeds.Add(seed);
                }

                lastSeed = seed;
                lastTarget = target;

                ref var slotRef = ref slots.GetValueRefOrAddDefault(target, out var exists);
                int slot;
                if (exists)
                {
                    slot = slotRef;
                }
                else
                {
                    slot = items.Count;
                    slotRef = slot;
                    items.Add(target);
                }

                if (narrow is not null && slot >= NarrowLimit)
                {
                    wide = new NativeList<int>(Math.Max(initialCapacity, count + 1));
                    var narrowSpan = narrow.AsSpan();
                    for (var i = 0; i < narrowSpan.Length; i++)
                    {
                        wide.Add(narrowSpan[i]);
                    }

                    narrow.Dispose();
                    narrow = null;
                }

                if (narrow is not null)
                {
                    narrow.Add((ushort)slot);
                }
                else
                {
                    wide!.Add(slot);
                }

                weights.Add(weight);
                count++;
            }

            if (seeds.Count == 0)
            {
                return false;
            }

            offsets.Add(count);
            slots.Clear();

            var itemCount = items.Count;
            using var bySlotBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
            using var rankBuf = NativeBuffer.Alloc((long)itemCount * sizeof(int));
            var itemsSpan = items.AsSpan();
            var bySlot = bySlotBuf.AsSpan<int>(itemCount);
            for (var i = 0; i < itemCount; i++)
            {
                bySlot[i] = i;
            }

            itemsSpan.Sort(bySlot);
            var rank = rankBuf.AsSpan<int>(itemCount);
            for (var i = 0; i < itemCount; i++)
            {
                rank[bySlot[i]] = i;
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)seeds.AsSpan());
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)offsets.AsSpan());
            SnapshotFile.WriteArray(writer, (ReadOnlySpan<long>)itemsSpan);
            var isNarrow = narrow is not null;
            writer.Write(isNarrow);
            if (isNarrow)
            {
                var narrowSpan = narrow!.AsSpan();
                for (var i = 0; i < narrowSpan.Length; i++)
                {
                    narrowSpan[i] = (ushort)rank[narrowSpan[i]];
                }

                SnapshotFile.WriteArray(writer, (ReadOnlySpan<ushort>)narrowSpan);
            }
            else
            {
                var wideSpan = wide!.AsSpan();
                for (var i = 0; i < wideSpan.Length; i++)
                {
                    wideSpan[i] = rank[wideSpan[i]];
                }

                SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)wideSpan);
            }

            SnapshotFile.WriteArray(writer, (ReadOnlySpan<float>)weights.AsSpan());
            writer.Write(generatedAt?.ToBinary() ?? 0L);
            writer.Write(generatedAt.HasValue);
            return true;
        }
        finally
        {
            narrow?.Dispose();
            wide?.Dispose();
        }
    }

    internal void WriteTo(BinaryWriter writer)
    {
        SnapshotFile.WriteArray(writer, _seeds.AsSpan());
        SnapshotFile.WriteArray(writer, _offsets.AsSpan());
        SnapshotFile.WriteArray(writer, _items.AsSpan());
        writer.Write(_isNarrow);
        if (_isNarrow)
        {
            SnapshotFile.WriteArray(writer, _narrow.AsSpan());
        }
        else
        {
            SnapshotFile.WriteArray(writer, _wide.AsSpan());
        }

        SnapshotFile.WriteArray(writer, _weights.AsSpan());
        writer.Write(_generatedAt?.ToBinary() ?? 0L);
        writer.Write(_generatedAt.HasValue);
    }

    internal static EaseTable? ReadFrom(BinaryReader reader)
    {
        var seeds = SnapshotFile.ReadArray<long>(reader);
        var offsets = SnapshotFile.ReadArray<int>(reader);
        var items = SnapshotFile.ReadArray<long>(reader);
        var isNarrow = reader.ReadBoolean();
        var narrow = isNarrow ? SnapshotFile.ReadArray<ushort>(reader) : default;
        var wide = isNarrow ? default : SnapshotFile.ReadArray<int>(reader);
        var weights = SnapshotFile.ReadArray<float>(reader);
        var generatedAt = reader.ReadInt64();
        var hasGeneratedAt = reader.ReadBoolean();
        var targets = isNarrow ? narrow.Length : wide.Length;
        var consistent = targets == weights.Length
            && (!isNarrow || items.Length <= NarrowLimit)
            && (seeds.Length == 0
                ? offsets.Length <= 1 && weights.Length == 0
                : offsets.Length == seeds.Length + 1 && offsets[^1] == weights.Length)
            && Ascending(seeds.Span) && Ascending(items.Span)
            && (seeds.Length == 0 || (isNarrow
                ? SlicesInRange(offsets.Span, narrow.Span, items.Length)
                : SlicesInRange(offsets.Span, wide.Span, items.Length)));
        return consistent
            ? new EaseTable(
                seeds, offsets, items, isNarrow, narrow, wide, weights,
                hasGeneratedAt ? DateTime.FromBinary(generatedAt) : null)
            : null;
    }

    private static bool Ascending(ReadOnlySpan<long> ids)
    {
        for (var i = 1; i < ids.Length; i++)
        {
            if (ids[i] <= ids[i - 1])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Offsets start at 0 and never go back, and every seed's target indices point into the items in
    /// strictly ascending order, which is what <see cref="TargetsAt"/> and <see cref="WeightOf"/>
    /// index and search by.
    /// </summary>
    private static bool SlicesInRange<T>(ReadOnlySpan<int> offsets, ReadOnlySpan<T> targets, int items)
        where T : unmanaged, System.Numerics.IBinaryInteger<T>
    {
        if (offsets[0] != 0)
        {
            return false;
        }

        for (var seed = 1; seed < offsets.Length; seed++)
        {
            var start = offsets[seed - 1];
            var end = offsets[seed];
            if (end < start)
            {
                return false;
            }

            var previous = -1;
            for (var i = start; i < end; i++)
            {
                var target = int.CreateTruncating(targets[i]);
                if (target <= previous || target >= items)
                {
                    return false;
                }

                previous = target;
            }
        }

        return true;
    }
}
