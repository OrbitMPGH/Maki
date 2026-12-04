using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Maki.Metadata.Catalogue;

/// <summary>
/// Growable native buffer of unmanaged values for cold catalogue index builds, keeping large
/// transient sort/text scratch arrays off the managed Large Object Heap and freeing them
/// deterministically once written to the snapshot.
/// </summary>
internal sealed unsafe class NativeList<T> : IDisposable where T : unmanaged
{
    private T* _ptr;
    private int _count;
    private int _capacity;

    public NativeList(int initialCapacity = 0)
    {
        if (initialCapacity > 0)
        {
            Allocate(initialCapacity);
        }
    }

    public int Count => _count;

    public T* Pointer => _ptr;

    public Span<T> AsSpan() => _count == 0 ? [] : new Span<T>(_ptr, _count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        if (_count == _capacity)
        {
            Grow(_count + 1);
        }

        _ptr[_count++] = item;
    }

    public void AddRange(ReadOnlySpan<T> items)
    {
        if (items.IsEmpty)
        {
            return;
        }

        var needed = checked(_count + items.Length);
        if (needed > _capacity)
        {
            Grow(needed);
        }

        items.CopyTo(new Span<T>(_ptr + _count, items.Length));
        _count = needed;
    }

    public void Clear() => _count = 0;

    private void Allocate(int capacity)
    {
        var bytes = checked((nuint)capacity * (nuint)Unsafe.SizeOf<T>());
        _ptr = (T*)NativeMemory.Alloc(bytes);
        _capacity = capacity;
    }

    private void Grow(int minCapacity)
    {
        var next = _capacity == 0 ? 1024 : _capacity * 2;
        if ((uint)next > (uint)Array.MaxLength)
        {
            next = Array.MaxLength;
        }

        if (next < minCapacity)
        {
            if (minCapacity > Array.MaxLength)
            {
                throw new OutOfMemoryException("NativeList capacity overflow");
            }

            next = minCapacity;
        }

        var bytes = checked((nuint)next * (nuint)Unsafe.SizeOf<T>());
        _ptr = _ptr is null
            ? (T*)NativeMemory.Alloc(bytes)
            : (T*)NativeMemory.Realloc(_ptr, bytes);
        _capacity = next;
    }

    public void Dispose()
    {
        if (_ptr is not null)
        {
            NativeMemory.Free(_ptr);
            _ptr = null;
            _count = 0;
            _capacity = 0;
        }
    }
}

/// <summary>
/// Fixed-size native buffer of unmanaged values freed deterministically via <see cref="Dispose"/>.
/// </summary>
internal sealed unsafe class NativeBuffer : IDisposable
{
    private void* _ptr;
    private long _byteLength;

    private NativeBuffer(void* ptr, long byteLength)
    {
        _ptr = ptr;
        _byteLength = byteLength;
    }

    public static NativeBuffer Alloc(long byteCount) =>
        byteCount <= 0 ? new(null, 0) : new(NativeMemory.Alloc(checked((nuint)byteCount)), byteCount);

    public Span<T> AsSpan<T>(int count) where T : unmanaged
    {
        if (count < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        if (count == 0)
        {
            return [];
        }

        var required = checked((long)count * Unsafe.SizeOf<T>());
        if (_ptr is null || required > _byteLength)
        {
            throw new ArgumentOutOfRangeException(nameof(count));
        }

        return new Span<T>(_ptr, count);
    }

    public void Dispose()
    {
        if (_ptr is not null)
        {
            NativeMemory.Free(_ptr);
            _ptr = null;
            _byteLength = 0;
        }
    }
}

/// <summary>
/// Append-only buffer of unmanaged values stored in 64 KB small-object-heap chunks, avoiding
/// LOH allocations and doubling copies while streaming snapshot sections.
/// </summary>
internal sealed class PagedBuffer<T> where T : unmanaged
{
    private static readonly int ChunkLength = Math.Max(1, (64 * 1024) / Unsafe.SizeOf<T>());
    private readonly List<T[]> _chunks = [];
    private T[]? _current;
    private int _offset;

    public int Count { get; private set; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T value)
    {
        if (_current is null || _offset == _current.Length)
        {
            _current = new T[ChunkLength];
            _chunks.Add(_current);
            _offset = 0;
        }

        _current[_offset++] = value;
        Count++;
    }

    public void AddRange(ReadOnlySpan<T> values)
    {
        while (values.Length > 0)
        {
            if (_current is null || _offset == _current.Length)
            {
                _current = new T[ChunkLength];
                _chunks.Add(_current);
                _offset = 0;
            }

            var take = Math.Min(values.Length, _current.Length - _offset);
            values[..take].CopyTo(_current.AsSpan(_offset, take));
            _offset += take;
            Count += take;
            values = values[take..];
        }
    }

    public void WriteTo(BinaryWriter writer)
    {
        SnapshotFile.WriteArrayHeader(writer, Count);
        var stream = writer.BaseStream;
        for (var i = 0; i < _chunks.Count; i++)
        {
            var len = i == _chunks.Count - 1 ? _offset : _chunks[i].Length;
            if (len > 0)
            {
                stream.Write(MemoryMarshal.AsBytes(_chunks[i].AsSpan(0, len)));
            }
        }
    }

    public void Clear()
    {
        _chunks.Clear();
        _current = null;
        _offset = 0;
        Count = 0;
    }
}

/// <summary>
/// Chunked list of references stored in 32 KB SOH arrays (4,096 entries per chunk) so large
/// transient string lists stay off the Large Object Heap and drop cleanly on <see cref="Clear"/>.
/// </summary>
internal sealed class PagedList<T> : IReadOnlyList<T>
{
    private const int Shift = 12;
    private const int ChunkSize = 1 << Shift;
    private const int Mask = ChunkSize - 1;

    private readonly List<T[]> _chunks = [];
    private int _count;

    public int Count => _count;

    public T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            return _chunks[index >> Shift][index & Mask];
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            if ((uint)index >= (uint)_count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            _chunks[index >> Shift][index & Mask] = value;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(T item)
    {
        var chunkIndex = _count >> Shift;
        if (chunkIndex == _chunks.Count)
        {
            _chunks.Add(new T[ChunkSize]);
        }

        _chunks[chunkIndex][_count & Mask] = item;
        _count++;
    }

    public void Clear()
    {
        _chunks.Clear();
        _count = 0;
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (var i = 0; i < _count; i++)
        {
            yield return _chunks[i >> Shift][i & Mask];
        }
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Ordinal string dictionary split across 256 small shards so its hash buckets and entry arrays
/// stay well under the 85 KB LOH threshold even at ~200k distinct keys.
/// </summary>
internal sealed class ShardedStringMap<TValue>(int initialShardCapacity = 0)
{
    private const int ShardCount = 256;
    private const int ShardMask = ShardCount - 1;

    private readonly Dictionary<string, TValue>?[] _shards = new Dictionary<string, TValue>?[ShardCount];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Dictionary<string, TValue> GetOrCreateShard(string key)
    {
        var index = (uint)key.GetHashCode(StringComparison.Ordinal) & ShardMask;
        return _shards[index] ??= new Dictionary<string, TValue>(initialShardCapacity, StringComparer.Ordinal);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TValue? GetValueRefOrAddDefault(string key, out bool exists) =>
        ref CollectionsMarshal.GetValueRefOrAddDefault(GetOrCreateShard(key), key, out exists);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(string key, out TValue value)
    {
        var shard = _shards[(uint)key.GetHashCode(StringComparison.Ordinal) & ShardMask];
        if (shard is null)
        {
            value = default!;
            return false;
        }

        return shard.TryGetValue(key, out value!);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(string key, TValue value) => GetOrCreateShard(key)[key] = value;
}

/// <summary>
/// <see cref="long"/>-keyed dictionary split across 64 small shards so its hash buckets and entry
/// arrays stay under the 85 KB LOH threshold during cold graph/table snapshot builds (up to ~120k
/// distinct keys across the 64 shards; EASE, co-read, vote-graph and cohort artifacts hold ~40-65k).
/// </summary>
internal sealed class ShardedLongMap<TValue>
{
    private const int ShardCount = 64;
    private const int ShardMask = ShardCount - 1;

    private readonly Dictionary<long, TValue>?[] _shards = new Dictionary<long, TValue>?[ShardCount];
    private int _count;

    public int Count => _count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ShardIndex(long key)
    {
        var u = (ulong)key;
        u ^= u >> 33;
        u *= 0xff51afd7ed558ccdUL;
        u ^= u >> 33;
        return (int)(u & ShardMask);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Dictionary<long, TValue> GetOrCreateShard(long key) =>
        _shards[ShardIndex(key)] ??= new Dictionary<long, TValue>();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetValue(long key, out TValue value)
    {
        var shard = _shards[ShardIndex(key)];
        if (shard is null)
        {
            value = default!;
            return false;
        }

        return shard.TryGetValue(key, out value!);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(long key, TValue value)
    {
        var shard = GetOrCreateShard(key);
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(shard, key, out var exists);
        slot = value;
        if (!exists)
        {
            _count++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAdd(long key, TValue value)
    {
        var shard = GetOrCreateShard(key);
        if (shard.TryAdd(key, value))
        {
            _count++;
            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ref TValue? GetValueRefOrAddDefault(long key, out bool exists)
    {
        var shard = GetOrCreateShard(key);
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(shard, key, out exists);
        if (!exists)
        {
            _count++;
        }

        return ref slot;
    }

    public void CopyKeysTo(Span<long> dest)
    {
        var offset = 0;
        for (var i = 0; i < _shards.Length; i++)
        {
            if (_shards[i] is { } shard)
            {
                foreach (var key in shard.Keys)
                {
                    dest[offset++] = key;
                }
            }
        }
    }

    public void Clear()
    {
        Array.Clear(_shards);
        _count = 0;
    }
}
