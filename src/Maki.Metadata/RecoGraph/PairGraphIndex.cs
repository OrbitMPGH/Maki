namespace Maki.Metadata.RecoGraph;

public sealed class PairGraphIndex
{
    private readonly Column<long> _ids;
    private readonly Column<int> _offsets;
    private readonly bool _isNarrow;
    private readonly Column<ushort> _narrow;
    private readonly Column<int> _wide;
    private readonly Column<Half> _weights;
    private readonly DateTime? _generatedAt;

    internal PairGraphIndex(
        Column<long> ids, Column<int> offsets, ushort[]? narrow, int[]? wide, Column<Half> weights, DateTime? generatedAt)
        : this(ids, offsets, narrow is not null, narrow, wide, weights, generatedAt)
    {
    }

    private PairGraphIndex(
        Column<long> ids, Column<int> offsets, bool isNarrow, Column<ushort> narrow, Column<int> wide,
        Column<Half> weights, DateTime? generatedAt)
    {
        _ids = ids;
        _offsets = offsets;
        _isNarrow = isNarrow;
        _narrow = narrow;
        _wide = wide;
        _weights = weights;
        _generatedAt = generatedAt;
    }

    internal bool IsMapped => _weights.IsMapped;

    internal void WriteTo(BinaryWriter writer)
    {
        SnapshotFile.WriteArray(writer, _ids.AsSpan());
        SnapshotFile.WriteArray(writer, _offsets.AsSpan());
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

    internal static PairGraphIndex? ReadFrom(BinaryReader reader)
    {
        var ids = SnapshotFile.ReadArray<long>(reader);
        var offsets = SnapshotFile.ReadArray<int>(reader);
        var isNarrow = reader.ReadBoolean();
        var narrow = isNarrow ? SnapshotFile.ReadArray<ushort>(reader) : default;
        var wide = isNarrow ? default : SnapshotFile.ReadArray<int>(reader);
        var weights = SnapshotFile.ReadArray<Half>(reader);
        var generatedAt = reader.ReadInt64();
        var hasGeneratedAt = reader.ReadBoolean();
        var targets = isNarrow ? narrow.Length : wide.Length;
        return offsets.Length == ids.Length + 1 && targets == weights.Length && offsets[^1] == weights.Length
            ? new PairGraphIndex(
                ids, offsets, isNarrow, narrow, wide, weights, hasGeneratedAt ? DateTime.FromBinary(generatedAt) : null)
            : null;
    }

    public int Count => _ids.Length;
    public int EdgeCount => _weights.Length;
    public DateTime? GeneratedAt => _generatedAt;
    public long IdAt(int node) => _ids[node];

    public bool TryGetNode(long id, out int node)
    {
        node = _ids.Span.BinarySearch(id);
        return node >= 0;
    }

    public int DegreeAt(int node) => _offsets[node + 1] - _offsets[node];

    public Edges EdgesAt(int node)
    {
        var start = _offsets[node];
        var length = _offsets[node + 1] - start;
        return new Edges(
            _isNarrow ? _narrow.AsSpan(start, length) : default,
            _isNarrow ? default : _wide.AsSpan(start, length),
            _weights.AsSpan(start, length));
    }

    public readonly ref struct Edges(ReadOnlySpan<ushort> narrow, ReadOnlySpan<int> wide, ReadOnlySpan<Half> weights)
    {
        private readonly ReadOnlySpan<ushort> _narrow = narrow;
        private readonly ReadOnlySpan<int> _wide = wide;
        private readonly ReadOnlySpan<Half> _weights = weights;
        public int Length => _weights.Length;
        public int Neighbour(int i) => _wide.IsEmpty ? _narrow[i] : _wide[i];
        public float Weight(int i) => (float)_weights[i];
    }
}
