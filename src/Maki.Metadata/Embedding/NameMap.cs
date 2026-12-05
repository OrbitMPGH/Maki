using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Maki.Metadata.Catalogue;

namespace Maki.Metadata.Embedding;

/// <summary>
/// A case-insensitive name to id map over names numbered 0 to n-1, stored as one character blob
/// and an order sorted by <see cref="StringComparison.OrdinalIgnoreCase"/>. For the vector index's
/// 76k author names, where a dictionary of separate strings cost about three times as much. A
/// lookup is a binary search; enumerating materializes strings and is not meant for a hot path.
/// Both the character blob and the sorted order can be memory-mapped from a snapshot so reloads
/// allocate no strings or Large Object Heap arrays.
/// </summary>
internal sealed class NameMap : IReadOnlyDictionary<string, int>
{
    private readonly TextBlob _names;
    private readonly Column<int> _order;

    /// <param name="namesById">Each name at the index of its id.</param>
    public NameMap(IReadOnlyList<string> namesById)
    {
        _names = new TextBlob(namesById);
        var order = new int[namesById.Count];
        for (var i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        var names = _names;
        Array.Sort(order, (a, b) =>
        {
            var cmp = names[a].CompareTo(names[b], StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });
        _order = order;
    }

    private NameMap(TextBlob names, Column<int> order)
    {
        _names = names;
        _order = order;
    }

    internal bool IsMapped => _order.IsMapped;

    internal void WriteTo(BinaryWriter writer)
    {
        _names.WriteTo(writer);
        SnapshotFile.WriteArray(writer, _order.AsSpan());
    }

    /// <summary>
    /// Streams <paramref name="namesById"/> and its sorted lookup order directly to
    /// <paramref name="writer"/> using SOH/native buffers so a cold snapshot build stays off LOH.
    /// </summary>
    internal static void WriteFromStrings(BinaryWriter writer, IReadOnlyList<string> namesById)
    {
        TextBlob.WriteFromStrings(writer, namesById);
        var count = namesById.Count;
        if (count == 0)
        {
            SnapshotFile.WriteArray<int>(writer, []);
            return;
        }

        using var orderBuf = NativeBuffer.Alloc((long)count * sizeof(int));
        var order = orderBuf.AsSpan<int>(count);
        for (var i = 0; i < count; i++)
        {
            order[i] = i;
        }

        if (namesById is string[] arr)
        {
            order.Sort((a, b) =>
            {
                var cmp = string.Compare(arr[a], arr[b], StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }
        else if (namesById is PagedList<string> paged)
        {
            order.Sort((a, b) =>
            {
                var cmp = string.Compare(paged[a], paged[b], StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }
        else
        {
            order.Sort((a, b) =>
            {
                var cmp = namesById[a].AsSpan().CompareTo(namesById[b].AsSpan(), StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
        }
        SnapshotFile.WriteArray(writer, (ReadOnlySpan<int>)order);
    }

    internal static NameMap? ReadFrom(BinaryReader reader)
    {
        var names = TextBlob.ReadFrom(reader);
        var order = SnapshotFile.ReadArray<int>(reader);
        if (order.Length != names.Count)
        {
            return null;
        }

        var span = order.AsSpan();
        for (var i = 0; i < span.Length; i++)
        {
            if ((uint)span[i] >= (uint)names.Count)
            {
                return null;
            }

            if (i > 0)
            {
                var prev = span[i - 1];
                var curr = span[i];
                var cmp = names[prev].CompareTo(names[curr], StringComparison.OrdinalIgnoreCase);
                if (cmp > 0 || (cmp == 0 && prev >= curr))
                {
                    return null;
                }
            }
        }

        return new NameMap(names, order);
    }

    /// <summary>Builds the map from an interning dictionary whose values run 0 to n-1.</summary>
    public static NameMap From(IReadOnlyDictionary<string, int> interned)
    {
        var byId = new string[interned.Count];
        foreach (var (name, id) in interned)
        {
            byId[id] = name;
        }

        return new NameMap(byId);
    }

    public int Count => _order.Length;

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out int value)
    {
        var low = 0;
        var high = _order.Length - 1;
        while (low <= high)
        {
            var mid = low + ((high - low) >> 1);
            var order = _names[_order[mid]].CompareTo(key, StringComparison.OrdinalIgnoreCase);
            if (order == 0)
            {
                value = _order[mid];
                return true;
            }

            if (order < 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        value = -1;
        return false;
    }

    public bool ContainsKey(string key) => TryGetValue(key, out _);

    public int this[string key] => TryGetValue(key, out var value) ? value : throw new KeyNotFoundException(key);

    public IEnumerable<string> Keys => Enumerable.Range(0, Count).Select(i => new string(_names[i]));

    public IEnumerable<int> Values => Enumerable.Range(0, Count);

    public IEnumerator<KeyValuePair<string, int>> GetEnumerator()
    {
        for (var i = 0; i < Count; i++)
        {
            yield return new KeyValuePair<string, int>(new string(_names[i]), i);
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
