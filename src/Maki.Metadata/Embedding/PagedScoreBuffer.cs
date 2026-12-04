using System.Buffers;
using System.Runtime.CompilerServices;

namespace Maki.Metadata.Embedding;

/// <summary>Bounded pools for small-object-heap scan chunks (strictly under the 85 KB LOH threshold).</summary>
internal static class SohPools
{
    private static ArrayPool<float> _floats = CreateFloats();
    private static ArrayPool<double> _doubles = CreateDoubles();
    private static ArrayPool<int> _ints = CreateInts();
    private static ArrayPool<short> _shorts = CreateShorts();

    public static ArrayPool<float> Floats => Volatile.Read(ref _floats);

    public static ArrayPool<double> Doubles => Volatile.Read(ref _doubles);

    public static ArrayPool<int> Ints => Volatile.Read(ref _ints);

    public static ArrayPool<short> Shorts => Volatile.Read(ref _shorts);

    public static void Reset()
    {
        Volatile.Write(ref _floats, CreateFloats());
        Volatile.Write(ref _doubles, CreateDoubles());
        Volatile.Write(ref _ints, CreateInts());
        Volatile.Write(ref _shorts, CreateShorts());
    }

    private static ArrayPool<float> CreateFloats() => ArrayPool<float>.Create(maxArrayLength: 8192, maxArraysPerBucket: 16);

    private static ArrayPool<double> CreateDoubles() => ArrayPool<double>.Create(maxArrayLength: 4096, maxArraysPerBucket: 16);

    private static ArrayPool<int> CreateInts() => ArrayPool<int>.Create(maxArrayLength: 4096, maxArraysPerBucket: 16);

    // 32,768 shorts = 64 KB (< 85 KB LOH threshold), bounded to 4 buffers per bucket.
    private static ArrayPool<short> CreateShorts() => ArrayPool<short>.Create(maxArrayLength: 32768, maxArraysPerBucket: 4);
}

/// <summary>
/// Lazy SOH-paged double accumulator over a dense node/item index space, renting 32 KB pages on
/// first touch so sparse requests allocate nothing for untouched pages.
/// </summary>
internal sealed class PagedScoreBuffer : IDisposable
{
    public static readonly PagedScoreBuffer Empty = new(0);

    private const int DoublePageShift = 12; // 4,096 doubles = 32 KB (< 85 KB LOH)
    private const int DoublePageSize = 1 << DoublePageShift;
    private const int DoublePageMask = DoublePageSize - 1;

    private const int IntPageShift = 12; // 4,096 ints = 16 KB (< 85 KB LOH)
    private const int IntPageSize = 1 << IntPageShift;

    private double[]?[]? _pages;
    private ulong[]? _touchedBits;
    private List<int[]>? _touchedPages;
    private int _touchedCount;
    private int _touchedOffset;
    private bool _disposed;

    private PagedScoreBuffer(int capacity) => Capacity = capacity;

    public int Capacity { get; }

    public int TouchedCount => _touchedCount;

    public static PagedScoreBuffer Rent(int capacity) =>
        capacity <= 0 ? Empty : new PagedScoreBuffer(capacity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int index, double delta)
    {
        _touchedBits ??= new ulong[(Capacity + 63) >> 6];
        var wordIdx = index >> 6;
        var bit = 1UL << (index & 63);
        if ((_touchedBits[wordIdx] & bit) == 0)
        {
            _touchedBits[wordIdx] |= bit;
            RecordTouched(index);
        }

        EnsurePage(index >> DoublePageShift)[index & DoublePageMask] += delta;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public double Get(int index)
    {
        var pages = _pages;
        if (pages is null)
        {
            return 0d;
        }

        var page = pages[index >> DoublePageShift];
        return page is null ? 0d : page[index & DoublePageMask];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int index, double value) =>
        EnsurePage(index >> DoublePageShift)[index & DoublePageMask] = value;

    public int TouchedAt(int ordinal) =>
        _touchedPages![ordinal >> IntPageShift][ordinal & (IntPageSize - 1)];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double[] EnsurePage(int pageIndex)
    {
        _pages ??= new double[(Capacity + DoublePageMask) >> DoublePageShift][];
        var page = _pages[pageIndex];
        if (page is null)
        {
            page = SohPools.Doubles.Rent(DoublePageSize);
            var len = Math.Min(DoublePageSize, Capacity - (pageIndex << DoublePageShift));
            Array.Clear(page, 0, len);
            _pages[pageIndex] = page;
        }

        return page;
    }

    private void RecordTouched(int index)
    {
        _touchedPages ??= [];
        if (_touchedPages.Count == 0 || _touchedOffset == IntPageSize)
        {
            _touchedPages.Add(SohPools.Ints.Rent(IntPageSize));
            _touchedOffset = 0;
        }

        _touchedPages[^1][_touchedOffset++] = index;
        _touchedCount++;
    }

    public void Dispose()
    {
        if (_disposed || Capacity == 0)
        {
            return;
        }

        _disposed = true;
        if (_pages is not null)
        {
            for (var i = 0; i < _pages.Length; i++)
            {
                if (_pages[i] is { } page)
                {
                    _pages[i] = null;
                    SohPools.Doubles.Return(page);
                }
            }
        }

        if (_touchedPages is not null)
        {
            foreach (var page in _touchedPages)
            {
                SohPools.Ints.Return(page);
            }

            _touchedPages.Clear();
        }
    }
}
