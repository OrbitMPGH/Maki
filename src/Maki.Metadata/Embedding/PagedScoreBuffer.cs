using System.Runtime.CompilerServices;

namespace Maki.Metadata.Embedding;

/// <summary>
/// SOH-paged double array over a dense index space, in 32 KB pages from <see cref="SohPools.Doubles"/>.
/// <see cref="Rent"/> rents each page on first touch so sparse requests allocate nothing for untouched
/// pages; <see cref="RentDense"/> rents every page up front so threads can write distinct indexes at once.
/// </summary>
internal sealed class PagedScoreBuffer : IReadOnlyList<double>, IDisposable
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

    public int Count => Capacity;

    public double this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Get(index);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set => Set(index, value);
    }

    public static PagedScoreBuffer Rent(int capacity) =>
        capacity <= 0 ? Empty : new PagedScoreBuffer(capacity);

    public static PagedScoreBuffer RentDense(int capacity)
    {
        var buffer = Rent(capacity);
        try
        {
            for (var page = 0; page << DoublePageShift < capacity; page++)
            {
                buffer.EnsurePage(page);
            }

            return buffer;
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }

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

    public IEnumerator<double> GetEnumerator()
    {
        for (var i = 0; i < Capacity; i++)
        {
            yield return Get(i);
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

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
