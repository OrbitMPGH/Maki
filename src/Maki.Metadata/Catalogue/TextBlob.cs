using System.Runtime.InteropServices;

namespace Maki.Metadata.Catalogue;

/// <summary>
/// A list of strings stored as one character array plus offsets. A hundred thousand short names
/// as separate strings cost a 22-byte object header each on top of their text, and a reference to
/// each from the array holding them; here they cost four bytes of offset.
/// </summary>
internal sealed class TextBlob
{
    private const int ChunkChars = 32 * 1024; // 64 KB on SOH
    private const int ChunkInts = 16 * 1024;  // 64 KB on SOH

    public static readonly TextBlob Empty = new([]);

    private readonly Column<char> _chars;
    private readonly Column<int> _offsets;

    public TextBlob(IReadOnlyList<string> items)
    {
        var offsets = new int[items.Count + 1];
        for (var i = 0; i < items.Count; i++)
        {
            offsets[i + 1] = offsets[i] + items[i].Length;
        }

        var chars = new char[offsets[^1]];
        for (var i = 0; i < items.Count; i++)
        {
            items[i].CopyTo(chars.AsSpan(offsets[i]));
        }

        _chars = chars;
        _offsets = offsets;
    }

    private TextBlob(Column<char> chars, Column<int> offsets)
    {
        _chars = chars;
        _offsets = offsets;
    }

    public int Count => _offsets.Length - 1;

    internal void WriteTo(BinaryWriter writer)
    {
        SnapshotFile.WriteArray(writer, _chars.AsSpan());
        SnapshotFile.WriteArray(writer, _offsets.AsSpan());
    }

    /// <summary>
    /// Streams <paramref name="items"/> in exact <see cref="WriteTo"/> layout using small SOH chunk
    /// buffers instead of materializing a contiguous LOH <c>char[]</c> and <c>int[]</c>.
    /// </summary>
    internal static void WriteFromStrings(BinaryWriter writer, IReadOnlyList<string> items)
    {
        var totalChars = 0;
        for (var i = 0; i < items.Count; i++)
        {
            totalChars = checked(totalChars + items[i].Length);
        }

        SnapshotFile.WriteArrayHeader(writer, totalChars);
        var stream = writer.BaseStream;
        var charBuf = new char[ChunkChars];
        var pos = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var s = items[i].AsSpan();
            while (s.Length > 0)
            {
                var take = Math.Min(s.Length, charBuf.Length - pos);
                s[..take].CopyTo(charBuf.AsSpan(pos, take));
                pos += take;
                s = s[take..];
                if (pos == charBuf.Length)
                {
                    stream.Write(MemoryMarshal.AsBytes(charBuf.AsSpan(0, pos)));
                    pos = 0;
                }
            }
        }

        if (pos > 0)
        {
            stream.Write(MemoryMarshal.AsBytes(charBuf.AsSpan(0, pos)));
        }

        SnapshotFile.WriteArrayHeader(writer, items.Count + 1);
        var intBuf = new int[ChunkInts];
        var intPos = 0;
        var offset = 0;
        intBuf[intPos++] = 0;
        for (var i = 0; i < items.Count; i++)
        {
            offset += items[i].Length;
            intBuf[intPos++] = offset;
            if (intPos == intBuf.Length)
            {
                stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, intPos)));
                intPos = 0;
            }
        }

        if (intPos > 0)
        {
            stream.Write(MemoryMarshal.AsBytes(intBuf.AsSpan(0, intPos)));
        }
    }

    /// <summary>
    /// Normalizes each string in <paramref name="items"/> and streams the resulting blob in exact
    /// <see cref="WriteTo"/> layout without holding a <c>string[]</c> or LOH arrays.
    /// </summary>
    internal static void WriteNormalizedFromStrings(BinaryWriter writer, IReadOnlyList<string> items)
    {
        var chars = new PagedBuffer<char>();
        var offsets = new PagedBuffer<int>();
        offsets.Add(0);
        for (var i = 0; i < items.Count; i++)
        {
            var normalized = CatalogueText.Normalize(items[i]);
            chars.AddRange(normalized.AsSpan());
            offsets.Add(chars.Count);
        }

        chars.WriteTo(writer);
        offsets.WriteTo(writer);
        chars.Clear();
        offsets.Clear();
    }

    internal static TextBlob ReadFrom(BinaryReader reader)
    {
        var chars = SnapshotFile.ReadArray<char>(reader);
        var offsets = SnapshotFile.ReadArray<int>(reader);
        var span = offsets.AsSpan();
        if (span.Length == 0 || span[0] != 0 || span[^1] != chars.Length)
        {
            throw new InvalidDataException("A text blob in a snapshot does not add up");
        }

        for (var i = 1; i < span.Length; i++)
        {
            if (span[i] < span[i - 1])
            {
                throw new InvalidDataException("A text blob in a snapshot has non-monotonic offsets");
            }
        }

        return new TextBlob(chars, offsets);
    }

    public ReadOnlySpan<char> this[int index] => _chars.AsSpan(_offsets[index], _offsets[index + 1] - _offsets[index]);

    public int LengthAt(int index) => _offsets[index + 1] - _offsets[index];
}
