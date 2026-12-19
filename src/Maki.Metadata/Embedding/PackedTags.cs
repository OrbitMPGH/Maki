namespace Maki.Metadata.Embedding;

public sealed class PackedTags
{
    private readonly Column<byte> _data;
    private readonly Column<int> _offsets;

    public PackedTags(Column<byte> data, Column<int> offsets)
    {
        _data = data;
        _offsets = offsets;
    }

    public int Count => _offsets.Length - 1;
    internal Column<byte> Data => _data;
    internal Column<int> Offsets => _offsets;
    public ReadOnlySpan<byte> this[int row] => _data.AsSpan(_offsets[row], _offsets[row + 1] - _offsets[row]);

    public static PackedTags From(IReadOnlyList<byte[]?> blobs)
    {
        var offsets = new int[blobs.Count + 1];
        for (var i = 0; i < blobs.Count; i++)
        {
            offsets[i + 1] = offsets[i] + (blobs[i]?.Length ?? 0);
        }

        var data = new byte[offsets[^1]];
        for (var i = 0; i < blobs.Count; i++)
        {
            blobs[i]?.CopyTo(data, offsets[i]);
        }

        return new PackedTags(data, offsets);
    }
}
