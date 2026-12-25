using System.Runtime.CompilerServices;

namespace Maki.Metadata.Embedding;

/// <summary>
/// A zero-allocation view over one row's genre ids in a <see cref="PackedGenres"/> column, backed
/// by either a narrow <see cref="byte"/> slice (when the catalogue has at most 256 genres) or a
/// wide <see cref="int"/> slice. Preserves exact per-row order and duplicates.
/// </summary>
public readonly ref struct GenreSlice
{
    private readonly ReadOnlySpan<byte> _narrow;
    private readonly ReadOnlySpan<int> _wide;
    private readonly bool _isNarrow;

    internal GenreSlice(ReadOnlySpan<byte> narrow)
    {
        _narrow = narrow;
        _wide = default;
        _isNarrow = true;
    }

    internal GenreSlice(ReadOnlySpan<int> wide)
    {
        _narrow = default;
        _wide = wide;
        _isNarrow = false;
    }

    public int Length => _isNarrow ? _narrow.Length : _wide.Length;

    public bool IsEmpty => Length == 0;

    public int this[int index] => _isNarrow ? _narrow[index] : _wide[index];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int IndexOf(int genreId)
    {
        if (_isNarrow)
        {
            return (uint)genreId <= byte.MaxValue ? _narrow.IndexOf((byte)genreId) : -1;
        }

        return _wide.IndexOf(genreId);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Contains(int genreId) => IndexOf(genreId) >= 0;

    public int[] ToArray()
    {
        if (!_isNarrow)
        {
            return _wide.ToArray();
        }

        if (_narrow.IsEmpty)
        {
            return [];
        }

        var result = new int[_narrow.Length];
        for (var i = 0; i < _narrow.Length; i++)
        {
            result[i] = _narrow[i];
        }

        return result;
    }

    public Enumerator GetEnumerator() => new(this);

    public ref struct Enumerator
    {
        private readonly ReadOnlySpan<byte> _narrow;
        private readonly ReadOnlySpan<int> _wide;
        private readonly bool _isNarrow;
        private int _index;

        internal Enumerator(GenreSlice slice)
        {
            _narrow = slice._narrow;
            _wide = slice._wide;
            _isNarrow = slice._isNarrow;
            _index = -1;
        }

        public readonly int Current => _isNarrow ? _narrow[_index] : _wide[_index];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            var next = _index + 1;
            if (next < (_isNarrow ? _narrow.Length : _wide.Length))
            {
                _index = next;
                return true;
            }

            return false;
        }
    }
}

/// <summary>
/// Per-row genre ids held as one flat payload plus row offsets. Stores <see cref="byte"/> values
/// whenever every id fits in <c>0..255</c> (MangaBaka has ~40 genres), saving 75% of the value
/// payload while preserving exact per-row order and duplicates, and falls back to <see cref="int"/>
/// automatically if a catalogue ever exceeds 256 genres.
/// </summary>
public sealed class PackedGenres
{
    private readonly Column<byte> _narrow;
    private readonly Column<int> _wide;
    private readonly Column<int> _offsets;
    private readonly bool _isNarrow;

    private PackedGenres(Column<byte> narrow, Column<int> offsets)
    {
        _narrow = narrow;
        _wide = default;
        _offsets = offsets;
        _isNarrow = true;
    }

    private PackedGenres(Column<int> wide, Column<int> offsets)
    {
        _narrow = default;
        _wide = wide;
        _offsets = offsets;
        _isNarrow = false;
    }

    public static PackedGenres Empty { get; } = new(Array.Empty<byte>(), new[] { 0 });

    public int Count => _offsets.Length - 1;

    public bool IsNarrow => _isNarrow;

    internal Column<byte> NarrowValues => _narrow;

    internal Column<int> WideValues => _wide;

    internal Column<int> Offsets => _offsets;

    public GenreSlice this[int row]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var start = _offsets[row];
            var len = _offsets[row + 1] - start;
            return _isNarrow
                ? new GenreSlice(_narrow.AsSpan(start, len))
                : new GenreSlice(_wide.AsSpan(start, len));
        }
    }

    internal bool IsValid
    {
        get
        {
            var offsets = _offsets.Span;
            if (offsets.Length == 0 || offsets[0] != 0)
            {
                return false;
            }

            var valueLength = _isNarrow ? _narrow.Length : _wide.Length;
            var prev = 0;
            for (var i = 1; i < offsets.Length; i++)
            {
                var cur = offsets[i];
                if (cur < prev || cur > valueLength)
                {
                    return false;
                }

                prev = cur;
            }

            return prev == valueLength;
        }
    }

    internal static PackedGenres FromNarrowParts(Column<byte> values, Column<int> offsets) => new(values, offsets);

    internal static PackedGenres FromWideParts(Column<int> values, Column<int> offsets) => new(values, offsets);

    internal static PackedGenres FromParts(Column<int> values, Column<int> offsets)
    {
        var span = values.Span;
        var canNarrow = true;
        for (var i = 0; i < span.Length; i++)
        {
            if ((uint)span[i] > byte.MaxValue)
            {
                canNarrow = false;
                break;
            }
        }

        if (!canNarrow)
        {
            return new PackedGenres(values, offsets);
        }

        var narrow = new byte[span.Length];
        for (var i = 0; i < span.Length; i++)
        {
            narrow[i] = (byte)span[i];
        }

        return new PackedGenres(narrow, offsets);
    }

    public static PackedGenres From(IReadOnlyList<int[]?> rows)
    {
        var jagged = JaggedInts.From(rows);
        return FromParts(jagged.Values, jagged.Offsets);
    }

    public static implicit operator PackedGenres(JaggedInts jagged) => FromParts(jagged.Values, jagged.Offsets);
}
