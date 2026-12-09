using System.Runtime.CompilerServices;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Bounded min-heap keeping the <c>capacity</c> highest-scoring rows (ties broken on the lower row
/// index, scores ordered by <see cref="IComparable{T}.CompareTo"/> so NaN sorts lowest). Small enough
/// to stay on the small object heap even for multi-query scans, and rejects sub-threshold rows in a
/// single comparison against the root. <typeparamref name="T"/> is <see cref="float"/> for cosines
/// and <see cref="double"/> for tag scores; as a value type it gets its own compiled copy.
/// </summary>
internal sealed class TopRowHeap<T>(int capacity)
    where T : struct, IComparable<T>
{
    private readonly (T Score, int Row)[] _items = capacity > 0 ? new (T, int)[capacity] : [];
    private int _count;

    public int Count => _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Offer(T score, int row)
    {
        if (_items.Length == 0)
        {
            return;
        }

        if (_count < _items.Length)
        {
            _items[_count] = (score, row);
            SiftUp(_count++);
            return;
        }

        if (!IsStronger((score, row), _items[0]))
        {
            return;
        }

        _items[0] = (score, row);
        SiftDown(0);
    }

    /// <summary>Drains all kept rows in best-first order (highest score, then lowest row).</summary>
    public int[] DrainRowsDescending()
    {
        var result = new int[_count];
        for (var i = result.Length - 1; i >= 0; i--)
        {
            result[i] = _items[0].Row;
            _count--;
            if (_count > 0)
            {
                _items[0] = _items[_count];
                SiftDown(0);
            }
        }

        return result;
    }

    /// <summary>Drains all kept (row, score) pairs in best-first order.</summary>
    public List<(int Row, T Score)> DrainPairsDescending()
    {
        var pairs = new (int Row, T Score)[_count];
        for (var i = pairs.Length - 1; i >= 0; i--)
        {
            var top = _items[0];
            pairs[i] = (top.Row, top.Score);
            _count--;
            if (_count > 0)
            {
                _items[0] = _items[_count];
                SiftDown(0);
            }
        }

        return [.. pairs];
    }

    /// <summary>Drains all kept rows in best-first order with their 0-based rank.</summary>
    public List<(int Row, int Rank)> DrainRankedDescending()
    {
        var rows = DrainRowsDescending();
        var result = new List<(int Row, int Rank)>(rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            result.Add((rows[i], i));
        }

        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStronger((T Score, int Row) a, (T Score, int Row) b)
    {
        var cmp = a.Score.CompareTo(b.Score);
        return cmp != 0 ? cmp > 0 : a.Row < b.Row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWeaker((T Score, int Row) a, (T Score, int Row) b)
    {
        var cmp = a.Score.CompareTo(b.Score);
        return cmp != 0 ? cmp < 0 : a.Row > b.Row;
    }

    private void SiftUp(int index)
    {
        var item = _items[index];
        while (index > 0)
        {
            var parent = (index - 1) >> 1;
            if (!IsWeaker(item, _items[parent]))
            {
                break;
            }

            _items[index] = _items[parent];
            index = parent;
        }

        _items[index] = item;
    }

    private void SiftDown(int index)
    {
        var item = _items[index];
        var half = _count >> 1;
        while (index < half)
        {
            var child = (index << 1) + 1;
            var right = child + 1;
            if (right < _count && IsWeaker(_items[right], _items[child]))
            {
                child = right;
            }

            if (!IsWeaker(_items[child], item))
            {
                break;
            }

            _items[index] = _items[child];
            index = child;
        }

        _items[index] = item;
    }
}
