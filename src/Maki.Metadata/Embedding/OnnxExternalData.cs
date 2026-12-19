using System.Buffers;

namespace Maki.Metadata.Embedding;

internal static class OnnxExternalData
{
    public const int Alignment = 64 * 1024;
    public const int MinExternalBytes = 1024;
    private static readonly byte[] ZeroBlock = new byte[4096];
    private const int ModelGraph = 7;
    private const int GraphInitializer = 5;
    private const int TensorRawData = 9;
    private const int TensorExternalData = 13;
    private const int TensorDataLocation = 14;
    private const int DataLocationExternal = 1;
    private const int WireVarint = 0;
    private const int WireFixed64 = 1;
    private const int WireLengthDelimited = 2;
    private const int WireFixed32 = 5;

    public static int Rewrite(Stream source, Stream graph, Stream data, string dataLocation)
    {
        var moved = 0;
        foreach (var field in Scan(source, 0, source.Length))
        {
            if (field is { Number: ModelGraph, Wire: WireLengthDelimited })
            {
                var converted = RewriteGraph(source, field, data, dataLocation, ref moved);
                WriteTag(graph, ModelGraph, WireLengthDelimited);
                WriteVarint(graph, (ulong)converted.Length);
                graph.Write(converted);
            }
            else CopyRange(source, field.Start, field.End - field.Start, graph);
        }

        if (moved == 0) throw new InvalidDataException("The model has no inline initializers to move");
        return moved;
    }

    private static byte[] RewriteGraph(Stream source, Field graphField, Stream data, string dataLocation, ref int moved)
    {
        using var output = new MemoryStream();
        foreach (var field in Scan(source, graphField.PayloadStart, graphField.End))
        {
            if (field is { Number: GraphInitializer, Wire: WireLengthDelimited } &&
                RewriteTensor(source, field, data, dataLocation) is { } tensor)
            {
                WriteTag(output, GraphInitializer, WireLengthDelimited);
                WriteVarint(output, (ulong)tensor.Length);
                output.Write(tensor);
                moved++;
            }
            else CopyRange(source, field.Start, field.End - field.Start, output);
        }

        return output.ToArray();
    }

    private static byte[]? RewriteTensor(Stream source, Field tensorField, Stream data, string dataLocation)
    {
        var fields = Scan(source, tensorField.PayloadStart, tensorField.End);
        Field? raw = null;
        foreach (var field in fields)
        {
            if (field.Number is TensorExternalData or TensorDataLocation) return null;
            if (field is { Number: TensorRawData, Wire: WireLengthDelimited }) raw = field;
        }

        if (raw is not { } rawField || rawField.End - rawField.PayloadStart < MinExternalBytes) return null;
        var padding = (int)((Alignment - (data.Position % Alignment)) % Alignment);
        while (padding > 0)
        {
            var chunk = Math.Min(padding, ZeroBlock.Length);
            data.Write(ZeroBlock, 0, chunk);
            padding -= chunk;
        }

        var offset = data.Position;
        var length = rawField.End - rawField.PayloadStart;
        CopyRange(source, rawField.PayloadStart, length, data);

        using var output = new MemoryStream();
        foreach (var field in fields)
        {
            if (field.Number != TensorRawData) CopyRange(source, field.Start, field.End - field.Start, output);
        }

        WriteEntry(output, "location", dataLocation);
        WriteEntry(output, "offset", offset.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteEntry(output, "length", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        WriteTag(output, TensorDataLocation, WireVarint);
        WriteVarint(output, DataLocationExternal);
        return output.ToArray();
    }

    private static void WriteEntry(Stream output, string key, string value)
    {
        var keyLen = Encoding.UTF8.GetByteCount(key);
        var valueLen = Encoding.UTF8.GetByteCount(value);
        var entryLen = 1 + VarintSize((ulong)keyLen) + keyLen + 1 + VarintSize((ulong)valueLen) + valueLen;

        WriteTag(output, TensorExternalData, WireLengthDelimited);
        WriteVarint(output, (ulong)entryLen);
        WriteTag(output, 1, WireLengthDelimited);
        WriteVarint(output, (ulong)keyLen);
        WriteUtf8(output, key, keyLen);
        WriteTag(output, 2, WireLengthDelimited);
        WriteVarint(output, (ulong)valueLen);
        WriteUtf8(output, value, valueLen);
    }

    private static int VarintSize(ulong value)
    {
        var size = 1;
        while (value >= 0x80)
        {
            size++;
            value >>= 7;
        }

        return size;
    }

    private static void WriteUtf8(Stream output, string text, int byteCount)
    {
        if (byteCount <= 256)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text, buf);
            output.Write(buf);
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            var written = Encoding.UTF8.GetBytes(text, rented);
            output.Write(rented, 0, written);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    internal readonly record struct Field(int Number, int Wire, long Start, long PayloadStart, long End);

    internal static List<Field> Scan(Stream source, long start, long end)
    {
        var fields = new List<Field>();
        var position = start;
        while (position < end)
        {
            source.Position = position;
            var tag = ReadVarint(source);
            var number = (int)(tag >> 3);
            var wire = (int)(tag & 7);
            if (number <= 0)
            {
                throw new InvalidDataException($"Invalid field number at {position}");
            }

            long payloadStart, payloadEnd;
            switch (wire)
            {
                case WireVarint:
                    payloadStart = source.Position;
                    ReadVarint(source);
                    payloadEnd = source.Position;
                    break;
                case WireFixed64:
                    payloadStart = source.Position;
                    payloadEnd = payloadStart + 8;
                    break;
                case WireFixed32:
                    payloadStart = source.Position;
                    payloadEnd = payloadStart + 4;
                    break;
                case WireLengthDelimited:
                    var length = ReadVarint(source);
                    payloadStart = source.Position;
                    if (length > (ulong)(end - payloadStart))
                    {
                        throw new InvalidDataException($"Field {number} at {position} runs past its message");
                    }

                    payloadEnd = payloadStart + (long)length;
                    break;
                default:
                    throw new InvalidDataException($"Unsupported wire type {wire} at {position}");
            }

            if (payloadEnd > end)
            {
                throw new InvalidDataException($"Field {number} at {position} runs past its message");
            }

            fields.Add(new Field(number, wire, position, payloadStart, payloadEnd));
            position = payloadEnd;
        }

        return fields;
    }

    private static ulong ReadVarint(Stream source)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var b = source.ReadByte();
            if (b < 0) throw new InvalidDataException("Truncated varint");
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return value;
        }

        throw new InvalidDataException("Varint longer than ten bytes");
    }

    private static void WriteTag(Stream output, int number, int wire) =>
        WriteVarint(output, ((ulong)number << 3) | (uint)wire);

    private static void WriteVarint(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }

        output.WriteByte((byte)value);
    }

    private static void CopyRange(Stream source, long start, long length, Stream destination)
    {
        source.Position = start;
        // 64 KB stays on SOH so ArrayPool<byte>.Shared does not retain a 1 MiB LOH array after the rewrite.
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, 64 * 1024));
        try
        {
            while (length > 0)
            {
                var read = source.Read(buffer, 0, (int)Math.Min(length, buffer.Length));
                if (read <= 0) throw new InvalidDataException("The model ended early");
                destination.Write(buffer, 0, read);
                length -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
