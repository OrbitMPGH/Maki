namespace Maki.Core.Images;

// Maps pre-split page indices to piece counts (stored as "12:3,40:2") for carrying progress/bookmarks across splits.
public sealed class PageSplitMap
{
    private readonly SortedDictionary<int, int> _pieces = [];

    public PageSplitMap(IEnumerable<KeyValuePair<int, int>> pieces)
    {
        foreach (var (page, count) in pieces)
        {
            if (page < 0 || count < 1) throw new ArgumentOutOfRangeException(nameof(pieces), $"{page}:{count}");
            if (count > 1) _pieces[page] = count;
        }
    }

    public IReadOnlyDictionary<int, int> Pieces => _pieces;
    public bool IsEmpty => _pieces.Count == 0;
    public int PiecesOf(int oldIndex) => _pieces.GetValueOrDefault(oldIndex, 1);

    public int NewStart(int oldIndex)
    {
        var start = oldIndex;
        foreach (var (page, count) in _pieces)
        {
            if (page >= oldIndex) break;
            start += count - 1;
        }
        return start;
    }

    public int OldIndex(int newIndex)
    {
        var shift = 0;
        foreach (var (page, count) in _pieces)
        {
            if (page + shift > newIndex) break;
            if (newIndex < page + shift + count) return page;
            shift += count - 1;
        }
        return newIndex - shift;
    }

    public (int Page, double Offset) Forward(int oldIndex, double offset)
    {
        var count = PiecesOf(oldIndex);
        var start = NewStart(oldIndex);
        if (count == 1) return (start, offset);
        var scaled = Math.Clamp(offset, 0, 1) * count;
        var piece = Math.Min((int)Math.Floor(scaled), count - 1);
        return (start + piece, Math.Clamp(scaled - piece, 0, 1));
    }

    public (int Page, double Offset) Backward(int newIndex, double offset)
    {
        var old = OldIndex(newIndex);
        var count = PiecesOf(old);
        if (count == 1) return (old, offset);
        var piece = newIndex - NewStart(old);
        return (old, Math.Clamp((piece + Math.Clamp(offset, 0, 1)) / count, 0, 1));
    }

    public PageSplitMap Then(PageSplitMap later)
    {
        if (later.IsEmpty) return this;
        if (IsEmpty) return later;

        var oldPages = new HashSet<int>(_pieces.Keys);
        foreach (var page in later.Pieces.Keys) oldPages.Add(OldIndex(page));

        var composed = new Dictionary<int, int>();
        foreach (var old in oldPages)
        {
            var start = NewStart(old);
            var total = 0;
            for (var i = 0; i < PiecesOf(old); i++) total += later.PiecesOf(start + i);
            composed[old] = total;
        }
        return new PageSplitMap(composed);
    }

    public override string ToString() =>
        string.Join(',', _pieces.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p.Key}:{p.Value}")));

    public static PageSplitMap? Parse(string? value)
    {
        if (value is null) return null;
        var pieces = new Dictionary<int, int>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = part.Split(':');
            if (pair.Length != 2 ||
                !int.TryParse(pair[0], NumberStyles.None, CultureInfo.InvariantCulture, out var page) ||
                !int.TryParse(pair[1], NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
                count < 1 || !pieces.TryAdd(page, count))
                return null;
        }
        return new PageSplitMap(pieces);
    }
}
