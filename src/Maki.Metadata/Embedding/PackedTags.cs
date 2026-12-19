using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace Maki.Metadata.Embedding;

/// <summary>
/// A zero-allocation view over one row's tags in a <see cref="PackedTags"/> column, backed by
/// either narrow <see cref="ushort"/> entries (<c>id * 5 + cls</c>) or wide 5-byte
/// (<c>int32 LE id + byte cls</c>) blobs. Preserves exact tag order, duplicates, and classes.
/// </summary>
public readonly ref struct TagSlice
{
    private readonly ReadOnlySpan<ushort> _narrow;
    private readonly ReadOnlySpan<byte> _wide;
    private readonly bool _isNarrow;

    internal TagSlice(ReadOnlySpan<ushort> narrow)
    {
        _narrow = narrow;
        _wide = default;
        _isNarrow = true;
    }

    public TagSlice(ReadOnlySpan<byte> wide)
    {
        _narrow = default;
        _wide = wide;
        _isNarrow = false;
    }

    public bool IsNarrow => _isNarrow;

    public bool IsEmpty => _isNarrow ? _narrow.IsEmpty : _wide.IsEmpty;

    public bool IsValid => _isNarrow || (_wide.Length % TagMath.EntrySize == 0);

    public int Count => _isNarrow
        ? _narrow.Length
        : (_wide.Length % TagMath.EntrySize == 0 ? _wide.Length / TagMath.EntrySize : 0);

    internal ReadOnlySpan<ushort> NarrowSpan => _narrow;

    internal ReadOnlySpan<byte> WideSpan => _wide;

    public (int Id, byte Class) this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if (_isNarrow)
            {
                var packed = _narrow[index];
                var id = packed / TagMath.ClassCount;
                return (id, (byte)(packed - (id * TagMath.ClassCount)));
            }

            var off = index * TagMath.EntrySize;
            return (BinaryPrimitives.ReadInt32LittleEndian(_wide[off..]), _wide[off + 4]);
        }
    }

    /// <summary>Materializes the canonical 5-byte-per-entry tag blob (or raw wide bytes).</summary>
    public byte[] ToWideBlob()
    {
        if (!_isNarrow)
        {
            return _wide.ToArray();
        }

        if (_narrow.IsEmpty)
        {
            return [];
        }

        var blob = new byte[_narrow.Length * TagMath.EntrySize];
        for (var i = 0; i < _narrow.Length; i++)
        {
            var packed = _narrow[i];
            var id = packed / TagMath.ClassCount;
            var cls = (byte)(packed - (id * TagMath.ClassCount));
            var off = i * TagMath.EntrySize;
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(off), id);
            blob[off + 4] = cls;
        }

        return blob;
    }

    public Enumerator GetEnumerator() => new(this);

    public static implicit operator TagSlice(ReadOnlySpan<byte> wideBlob) => new(wideBlob);

    public static implicit operator TagSlice(byte[]? wideBlob) => new(wideBlob ?? ReadOnlySpan<byte>.Empty);

    public ref struct Enumerator
    {
        private readonly ReadOnlySpan<ushort> _narrow;
        private readonly ReadOnlySpan<byte> _wide;
        private readonly bool _isNarrow;
        private readonly int _count;
        private int _index;

        internal Enumerator(TagSlice slice)
        {
            _narrow = slice._narrow;
            _wide = slice._wide;
            _isNarrow = slice._isNarrow;
            _count = slice.Count;
            _index = -1;
        }

        public readonly (int Id, byte Class) Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                if (_isNarrow)
                {
                    var packed = _narrow[_index];
                    var id = packed / TagMath.ClassCount;
                    return (id, (byte)(packed - (id * TagMath.ClassCount)));
                }

                var off = _index * TagMath.EntrySize;
                return (BinaryPrimitives.ReadInt32LittleEndian(_wide[off..]), _wide[off + 4]);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool MoveNext()
        {
            var next = _index + 1;
            if (next < _count)
            {
                _index = next;
                return true;
            }

            return false;
        }
    }
}

/// <summary>
/// Every row's packed tags (<see cref="TagMath"/>) in one flat array with an offset per row.
/// Uses 2-byte <see cref="ushort"/> entries (<c>id * 5 + cls</c>) whenever every tag id is in
/// <c>0..13106</c> and every class is in <c>0..4</c> (cutting payload size by 60% losslessly),
/// falling back to the 5-byte SQLite blob layout automatically otherwise.
/// </summary>
public sealed class PackedTags
{
    /// <summary>Largest tag id representable in <see cref="ushort"/> mixed-radix <c>id * 5 + cls</c>.</summary>
    internal const int MaxNarrowTagId = (ushort.MaxValue - (TagMath.ClassCount - 1)) / TagMath.ClassCount;

    private readonly Column<ushort> _narrow;
    private readonly Column<byte> _wide;
    private readonly Column<int> _offsets;
    private readonly bool _isNarrow;

    public PackedTags(Column<byte> data, Column<int> offsets)
    {
        _narrow = default;
        _wide = data;
        _offsets = offsets;
        _isNarrow = false;
    }

    private PackedTags(Column<ushort> narrow, Column<int> offsets)
    {
        _narrow = narrow;
        _wide = default;
        _offsets = offsets;
        _isNarrow = true;
    }

    public int Count => _offsets.Length - 1;

    public bool IsNarrow => _isNarrow;

    internal Column<ushort> NarrowData => _narrow;

    internal Column<byte> WideData => _wide;

    internal Column<int> Offsets => _offsets;

    internal bool IsValid
    {
        get
        {
            var offsets = _offsets.Span;
            if (offsets.Length == 0 || offsets[0] != 0)
            {
                return false;
            }

            var dataLength = _isNarrow ? _narrow.Length : _wide.Length;
            var prev = 0;
            for (var i = 1; i < offsets.Length; i++)
            {
                var cur = offsets[i];
                if (cur < prev || cur > dataLength)
                {
                    return false;
                }

                prev = cur;
            }

            return prev == dataLength;
        }
    }

    public TagSlice this[int row]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            var start = _offsets[row];
            var len = _offsets[row + 1] - start;
            return _isNarrow
                ? new TagSlice(_narrow.AsSpan(start, len))
                : new TagSlice(_wide.AsSpan(start, len));
        }
    }

    internal static PackedTags FromNarrow(Column<ushort> data, Column<int> offsets) => new(data, offsets);

    internal static PackedTags FromWide(Column<byte> data, Column<int> offsets) => new(data, offsets);

    /// <summary>True when every entry in a 5-byte tag blob fits in narrow <see cref="ushort"/> encoding.</summary>
    public static bool CanEncodeNarrow(ReadOnlySpan<byte> wideBlob)
    {
        if (wideBlob.Length % TagMath.EntrySize != 0)
        {
            return false;
        }

        for (var i = 0; i < wideBlob.Length; i += TagMath.EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(wideBlob[i..]);
            var cls = wideBlob[i + 4];
            if ((uint)id > MaxNarrowTagId || cls >= TagMath.ClassCount)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Encodes one validated 5-byte tag blob into <paramref name="destination"/>.</summary>
    internal static void EncodeNarrow(ReadOnlySpan<byte> wideBlob, Span<ushort> destination)
    {
        var dst = 0;
        for (var i = 0; i < wideBlob.Length; i += TagMath.EntrySize)
        {
            var id = BinaryPrimitives.ReadInt32LittleEndian(wideBlob[i..]);
            destination[dst++] = (ushort)((id * TagMath.ClassCount) + wideBlob[i + 4]);
        }
    }

    /// <summary>Packs one 5-byte blob per row, a null blob meaning no tags.</summary>
    public static PackedTags From(IReadOnlyList<byte[]?> blobs)
    {
        var canNarrow = true;
        var totalEntries = 0;
        var totalBytes = 0;
        for (var i = 0; i < blobs.Count; i++)
        {
            var blob = blobs[i];
            if (blob is null || blob.Length == 0)
            {
                continue;
            }

            totalBytes += blob.Length;
            if (canNarrow)
            {
                if (CanEncodeNarrow(blob))
                {
                    totalEntries += blob.Length / TagMath.EntrySize;
                }
                else
                {
                    canNarrow = false;
                }
            }
        }

        if (canNarrow)
        {
            var offsets = new int[blobs.Count + 1];
            var narrow = new ushort[totalEntries];
            var pos = 0;
            for (var i = 0; i < blobs.Count; i++)
            {
                offsets[i] = pos;
                var blob = blobs[i];
                if (blob is { Length: > 0 })
                {
                    var count = blob.Length / TagMath.EntrySize;
                    EncodeNarrow(blob, narrow.AsSpan(pos, count));
                    pos += count;
                }
            }

            offsets[blobs.Count] = pos;
            return new PackedTags(narrow, offsets);
        }

        var wideOffsets = new int[blobs.Count + 1];
        for (var i = 0; i < blobs.Count; i++)
        {
            wideOffsets[i + 1] = wideOffsets[i] + (blobs[i]?.Length ?? 0);
        }

        var data = new byte[totalBytes];
        for (var i = 0; i < blobs.Count; i++)
        {
            blobs[i]?.CopyTo(data, wideOffsets[i]);
        }

        return new PackedTags(data, wideOffsets);
    }
}
