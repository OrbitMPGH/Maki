using System.Runtime.CompilerServices;

namespace Maki.Metadata.Embedding;

/// <summary>
/// Bounded min-heap keeping the <c>capacity</c> highest-scoring rows (ties broken on the lower row
/// index). Small enough to stay on the small object heap even for multi-query scans, and rejects
/// sub-threshold rows in a single comparison against the root.
/// </summary>
internal sealed class TopRowHeap(int capacity)
{
    private readonly (float Score, int Row)[] _items = capacity > 0 ? new (float, int)[capacity] : [];
    private int _count;

    public int Count => _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Offer(float score, int row)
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
    public List<(int Row, float Cosine)> DrainPairsDescending()
    {
        var pairs = new (int Row, float Cosine)[_count];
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsStronger((float Score, int Row) a, (float Score, int Row) b)
    {
        var cmp = a.Score.CompareTo(b.Score);
        return cmp != 0 ? cmp > 0 : a.Row < b.Row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWeaker((float Score, int Row) a, (float Score, int Row) b)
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

/// <summary>Double-precision counterpart of <see cref="TopRowHeap"/> for tag-channel ranking.</summary>
internal sealed class TopDoubleRowHeap(int capacity)
{
    private readonly (double Score, int Row)[] _items = capacity > 0 ? new (double, int)[capacity] : [];
    private int _count;

    public int Count => _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Offer(double score, int row)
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

    public int[] DrainRowsDescending()
    {
        var rows = new int[_count];
        for (var i = rows.Length - 1; i >= 0; i--)
        {
            rows[i] = _items[0].Row;
            _count--;
            if (_count > 0)
            {
                _items[0] = _items[_count];
                SiftDown(0);
            }
        }

        return rows;
    }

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
    private static bool IsStronger((double Score, int Row) a, (double Score, int Row) b)
    {
        var cmp = a.Score.CompareTo(b.Score);
        return cmp != 0 ? cmp > 0 : a.Row < b.Row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWeaker((double Score, int Row) a, (double Score, int Row) b)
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
