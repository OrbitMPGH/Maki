namespace Maki.Core.Reading;

/// <summary>
/// What a pass over an archive's entries has read and not dropped from the file cache yet, as one range
/// of the file. Entries out of file order start a new range, because what was skipped is still to be read.
/// </summary>
internal sealed class ReadRange(long window)
{
    /// <summary>Most that may lie between two neighbouring entries' data: names, extra fields, a descriptor.</summary>
    internal const int EntryGapBytes = 128 * 1024;

    private long _from, _to, _length;
    private bool _started;

    /// <summary>
    /// Call before each entry. Returns the range to drop, or null when there is less than the window or
    /// <paramref name="mayDrop"/> says some of it is needed again; it then stays part of the range.
    /// </summary>
    /// <param name="position">Where the file stands. Ignored for the first entry, when it still stands at the directory.</param>
    /// <param name="length">The entry's compressed length.</param>
    public (long Offset, long Length)? Next(long position, long length, bool mayDrop)
    {
        (long, long)? done = null;
        if (!_started)
        {
            _started = true;
            position = 0;
        }
        else if (position < _to || position - _to > _length + EntryGapBytes)
        {
            _from = position;
        }
        else if (mayDrop && position - _from >= window)
        {
            done = (_from, position - _from);
            _from = position;
        }

        (_to, _length) = (position, length);
        return done;
    }
}
