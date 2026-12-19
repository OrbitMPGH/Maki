namespace Maki.Metadata.Embedding;

public sealed class JaggedInts
{
    private readonly Column<int> _values;
    private readonly Column<int> _offsets;

    private JaggedInts(Column<int> values, Column<int> offsets)
    {
        _values = values;
        _offsets = offsets;
    }

    internal static JaggedInts FromParts(Column<int> values, Column<int> offsets) => new(values, offsets);
    internal Column<int> Values => _values;
    internal Column<int> Offsets => _offsets;
    public static JaggedInts Empty { get; } = new([], [0]);
    public int Count => _offsets.Length - 1;

    public ReadOnlySpan<int> this[int row] =>
        _values.AsSpan(_offsets[row], _offsets[row + 1] - _offsets[row]);

    public static JaggedInts From(IReadOnlyList<int[]?> rows)
    {
        var offsets = new int[rows.Count + 1];
        var total = 0;
        for (var row = 0; row < rows.Count; row++)
        {
            offsets[row] = total;
            total += rows[row]?.Length ?? 0;
        }

        offsets[rows.Count] = total;

        var values = new int[total];
        for (var row = 0; row < rows.Count; row++)
        {
            rows[row]?.CopyTo(values, offsets[row]);
        }

        return new JaggedInts(values, offsets);
    }
}
