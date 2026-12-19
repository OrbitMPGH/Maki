using System.Runtime.CompilerServices;

namespace Maki.Metadata;

[CollectionBuilder(typeof(Column), nameof(Column.Create))]
public readonly unsafe struct Column<T> where T : unmanaged
{
    private readonly T[]? _array;
    private readonly SnapshotMapping? _mapping;
    private readonly T* _pointer;
    private readonly int _length;

    public Column(T[] array)
    {
        _array = array;
        _length = array.Length;
    }

    internal Column(SnapshotMapping mapping, T* pointer, int length)
    {
        _mapping = mapping;
        _pointer = pointer;
        _length = length;
    }

    public int Length => _length;
    public bool IsMapped => _mapping is not null;
    public ReadOnlySpan<T> Span => _array is { } array ? array : new ReadOnlySpan<T>(_pointer, _length);

    public T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (_array is { } array) return array[index];
            if ((uint)index >= (uint)_length) throw new IndexOutOfRangeException();
            return _pointer[index];
        }
    }

    public ReadOnlySpan<T> AsSpan() => Span;
    public ReadOnlySpan<T> AsSpan(int start) => Span[start..];
    public ReadOnlySpan<T> AsSpan(int start, int length) => Span.Slice(start, length);
    public ReadOnlySpan<T> Slice(int start, int length) => Span.Slice(start, length);
    public ReadOnlySpan<T>.Enumerator GetEnumerator() => Span.GetEnumerator();
    public static implicit operator Column<T>(T[]? array) => array is null ? default : new(array);
}

public static class Column
{
    public static Column<T> Create<T>(ReadOnlySpan<T> values) where T : unmanaged => values.ToArray();
}
