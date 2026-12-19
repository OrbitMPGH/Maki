namespace Maki.Sources.MangaPlus;

// Minimal read-only protobuf wire-format decoder (varint + length-delimited; skips fixed32/64).
internal sealed class PbMessage
{
    private readonly Dictionary<int, List<PbValue>> _fields = [];

    private PbMessage() { }

    public static PbMessage Parse(ReadOnlyMemory<byte> data)
    {
        var message = new PbMessage();
        var span = data.Span;
        var offset = 0;

        while (offset < span.Length)
        {
            var tag = ReadVarint(span, ref offset);
            var field = (int)(tag >> 3);
            var wireType = (int)(tag & 7);
            if (field == 0) throw new InvalidDataException("Protobuf field number 0 is not valid");

            switch (wireType)
            {
                case 0:
                    message.Add(field, new(ReadVarint(span, ref offset), default, false));
                    break;
                case 2:
                    var length = ReadVarint(span, ref offset);
                    if (length > (ulong)(span.Length - offset))
                        throw new InvalidDataException("Protobuf length-delimited field runs past the end of the message");
                    message.Add(field, new(0, data.Slice(offset, (int)length), true));
                    offset += (int)length;
                    break;
                case 1:
                case 5:
                    var width = wireType == 1 ? 8 : 4;
                    if (span.Length - offset < width)
                        throw new InvalidDataException("Protobuf fixed-width field runs past the end of the message");
                    offset += width;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported protobuf wire type {wireType}");
            }
        }
        return message;
    }

    public ulong? Number(int field) => Last(field) is { IsBytes: false } v ? v.Number : null;
    public string? String(int field) => Last(field) is { IsBytes: true } v ? Encoding.UTF8.GetString(v.Bytes.Span) : null;
    public PbMessage? Message(int field) => Last(field) is { IsBytes: true } v ? Parse(v.Bytes) : null;

    public IEnumerable<PbMessage> Messages(int field) =>
        _fields.TryGetValue(field, out var values)
            ? values.Where(v => v.IsBytes).Select(v => Parse(v.Bytes))
            : [];

    private void Add(int field, PbValue value)
    {
        if (!_fields.TryGetValue(field, out var values)) _fields[field] = values = [];
        values.Add(value);
    }

    private PbValue? Last(int field) =>
        _fields.TryGetValue(field, out var values) && values.Count > 0 ? values[^1] : null;

    private static ulong ReadVarint(ReadOnlySpan<byte> span, ref int offset)
    {
        ulong result = 0;
        for (var shift = 0; ; shift += 7)
        {
            if (offset >= span.Length) throw new InvalidDataException("Protobuf varint runs past the end of the message");
            if (shift > 63) throw new InvalidDataException("Protobuf varint is longer than 64 bits");
            var b = span[offset++];
            result |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return result;
        }
    }

    private readonly record struct PbValue(ulong Number, ReadOnlyMemory<byte> Bytes, bool IsBytes);
}
